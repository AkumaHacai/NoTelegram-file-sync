using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private ProxyProfile? _connectedProxy;
    private bool _automatic;
    private static string ConnectionName(ProxyProfile? route)=>route?.Mode switch
    {
        null=>T("Без прокси"),"mtproto"=>"TG WS Proxy",_=>T("Прокси Windows")
    };
    private static string ConnectionText(ProxyProfile? route)=>T("Текущее подключение — {0}",ConnectionName(route));
    private async void ProxyClick(object sender,RoutedEventArgs args)=>await ManageConnection();

    private Task ManageConnection()=>Run("Прокси",async ()=>
    {
        Progress.Visibility=Visibility.Collapsed;
        bool preview=App.Smoke || App.Preview;
        var store=preview?new ConnectionStore(PreferencesDirectory,Test):ConnectionStore.ForDesktop(PreferencesDirectory,Test);
        var selected=ProxyProfile.Direct;
        string warning="";
        if(!preview)
        {
            try { selected=await store.Load(); }
            catch(InvalidDataException) { warning=ProxyProfile.InvalidStore; }
        }
        using var editor=new ProxyEditor(selected,warning,_automatic && _client!=null?ConnectionText(_connectedProxy):"");
        var dialog=FolderDialog("Прокси Telegram",editor.Panel,"Применить");
        void Validate()=>dialog.IsPrimaryButtonEnabled=editor.CanApply;
        editor.Changed=Validate;
        Validate();
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary || preview) return;
        if(_transfers.Active) throw new InvalidOperationException("Дождитесь окончания операции.");
        var choice=editor.Choice();
        if(choice==ProxyProfile.Auto && _client!=null)
        {
            TaskLabel.Text=T("Подбираем подключение к Telegram…");
            Progress.Visibility=Visibility.Visible;
        }
        var route=await store.Apply(choice,_client,_connectedProxy,_updateLifetime.Token);
        if(_client!=null)
        {
            _connectedProxy=route;
            _automatic=choice==ProxyProfile.Auto;
        }
        Notify(_automatic && _client!=null?ConnectionText(route):"Настройки подключения Telegram сохранены.");
    });

    private sealed class ProxyEditor : IDisposable
    {
        internal readonly StackPanel Panel=new(){Spacing=12,Width=428};
        internal readonly ComboBox Method=new(){Header=T("Способ подключения"),
            HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch};
        internal readonly TextBox Server=Field("Сервер",255);
        internal readonly TextBox Port=Field("Порт",5);
        internal readonly TextBox User=Field("Имя пользователя",255);
        internal readonly PasswordBox Password=Hidden("Пароль",255);
        internal readonly PasswordBox Secret=Hidden("Секрет MTProto",398);
        internal readonly Button Check=new(){Content=T("Проверить")};
        internal readonly TextBlock StatusText=Note("");
        internal bool Ready { get; private set; }
        internal bool CanApply=>Ready && _checking==null && _paste.IsEnabled;
        internal Action? Changed;
        private readonly TextBlock _hint=Note("");
        private readonly TextBlock _endpoint=PathText("");
        private readonly string _current;
        private readonly Button _paste=new(){Content=T("Вставить ссылку"),VerticalAlignment=VerticalAlignment.Bottom};
        private readonly Grid _address;
        private readonly Grid _credentials;
        private readonly Grid _test;
        private readonly ProgressRing _ring=new(){Width=18,Height=18,IsActive=false,Visibility=Visibility.Collapsed};
        private bool _updating,_closed;
        private int _revision;
        private (int Method,string Server,string Port) _previous;
        private CancellationTokenSource? _checking;
        private string Mode=>ProxyProfile.Modes[Method.SelectedIndex];

        private static TextBox Field(string header,int limit)=>new(){Header=T(header),MaxLength=limit,
            FlowDirection=FlowDirection.LeftToRight,IsSpellCheckEnabled=false,IsTextPredictionEnabled=false};
        private static PasswordBox Hidden(string header,int limit)=>new(){Header=T(header),MaxLength=limit,
            FlowDirection=FlowDirection.LeftToRight,PasswordRevealMode=PasswordRevealMode.Hidden};

        private static Grid Row(FrameworkElement left,FrameworkElement right,GridLength? rightWidth=null,bool fitLeft=false)
        {
            var grid=new Grid{ColumnSpacing=10};
            grid.ColumnDefinitions.Add(new ColumnDefinition{Width=fitLeft?GridLength.Auto:new GridLength(1,GridUnitType.Star)});
            grid.ColumnDefinitions.Add(new ColumnDefinition{Width=rightWidth??GridLength.Auto});
            Grid.SetColumn(right,1);
            grid.Children.Add(left);
            grid.Children.Add(right);
            return grid;
        }

        internal ProxyEditor(ProxyProfile initial,string warning="",string current="")
        {
            _current=current;
            Method.ItemsSource=new[]{T("Автоматически"),T("Без прокси"),T("Прокси Windows"),"TG WS Proxy","SOCKS5","HTTP CONNECT","MTProto"};
            Server.PlaceholderText="proxy.example";
            _address=Row(Server,Port,new GridLength(96));
            _credentials=Row(User,Password,new GridLength(1,GridUnitType.Star));
            var fill=new GridLength(1,GridUnitType.Star);
            _test=Row(Check,Row(_ring,StatusText,fill,true),fill,true);
            _hint.FontSize=StatusText.FontSize=13;
            StatusText.VerticalAlignment=VerticalAlignment.Center;
            AutomationProperties.SetLiveSetting(StatusText,AutomationLiveSetting.Polite);
            AutomationProperties.SetLiveSetting(_hint,AutomationLiveSetting.Polite);
            ToolTipService.SetToolTip(_paste,T("Вставить ссылку Telegram из буфера обмена"));
            AutomationProperties.SetName(_paste,T("Вставить ссылку Telegram из буфера обмена"));
            if(warning!="") Panel.Children.Add(Note(T(warning),true));
            Panel.Children.Add(Row(Method,_paste));
            Panel.Children.Add(_address);
            Panel.Children.Add(_credentials);
            Panel.Children.Add(Secret);
            Panel.Children.Add(_endpoint);
            Panel.Children.Add(_hint);
            Panel.Children.Add(_test);
            Method.SelectionChanged+=(_,_)=>Edit(true);
            Server.TextChanging+=(_,_)=>Edit(true);
            Port.TextChanging+=(_,_)=>Edit(true);
            User.TextChanging+=(_,_)=>Edit(false);
            Password.PasswordChanged+=(_,_)=>Edit(false);
            Secret.PasswordChanged+=(_,_)=>Edit(false);
            _paste.Click+=Paste;
            Check.Click+=TestRoute;
            Fill(initial);
        }

        internal void Fill(ProxyProfile value)
        {
            _updating=true;
            Method.SelectedIndex=Array.IndexOf(ProxyProfile.Modes,value.Mode);
            Server.Text=value.Server;
            Port.Text=value.Port==0?"":value.Port.ToString(CultureInfo.InvariantCulture);
            User.Text=value.Username;
            Password.Password=value.Password;
            Secret.Password=value.Secret;
            _updating=false;
            Refresh();
        }

        internal ProxyProfile Choice()
        {
            if(Mode=="auto") return ProxyProfile.Auto;
            if(Mode=="tgws") return ProxyProfile.TgWs;
            if(Mode=="direct") return ProxyProfile.Direct;
            if(Mode=="system") return ProxyProfile.SystemProxy;
            if(!int.TryParse(Port.Text,NumberStyles.None,CultureInfo.InvariantCulture,out int port))
                throw new InvalidDataException(ProxyProfile.Invalid);
            return new ProxyProfile(Mode,Server.Text.Trim(),port,User.Text,Password.Password,Secret.Password.Trim()).Validate();
        }

        private void Edit(bool endpointChanged)
        {
            if(_updating || _closed || Method.SelectedIndex<0) return;
            if(endpointChanged && _previous!=(Method.SelectedIndex,Server.Text,Port.Text))
            {
                _updating=true;
                User.Text=Password.Password=Secret.Password="";
                _updating=false;
            }
            Refresh();
        }

        private void CancelTest()
        {
            _checking?.Cancel();
            _checking=null;
            _ring.IsActive=false;
            _ring.Visibility=Visibility.Collapsed;
            StatusText.Text="";
        }

        private static ProxyProfile? Resolve(ProxyProfile profile)
        {
            if(App.Preview || App.Smoke)
            {
                if(profile==ProxyProfile.SystemProxy) return new("http","127.0.0.1",8080);
                if(profile==ProxyProfile.TgWs) return new("mtproto","127.0.0.1",1443,Secret:new string('A',32));
            }
            return profile.Resolve();
        }

        private void Refresh()
        {
            _revision++;
            CancelTest();
            _previous=(Method.SelectedIndex,Server.Text,Port.Text);
            bool manual=Mode is "socks5" or "http" or "mtproto";
            _address.Visibility=VisibleIf(manual);
            _credentials.Visibility=VisibleIf(Mode is "socks5" or "http");
            Secret.Visibility=VisibleIf(Mode=="mtproto");
            Port.PlaceholderText=Mode switch { "mtproto"=>"443","socks5"=>"1080",_=>"8080" };
            _test.Visibility=VisibleIf(Mode!="direct");
            _endpoint.Visibility=Visibility.Collapsed;
            _hint.Text=T(Mode switch
            {
                "auto"=>"Сначала NoTFS проверит telegram.org напрямую. Если сайт недоступен, попробует прокси Windows и TG WS Proxy.",
                "tgws"=>"NoTFS читает локальный профиль TG WS Proxy от Flowseal при подключении. Оставьте прокси запущенным.",
                "direct"=>"NoTFS подключится к Telegram напрямую.",
                "system"=>"NoTFS читает ручные настройки Windows при каждом подключении.",
                "mtproto"=>"Используйте секрет от владельца прокси. Windows защищает сохранённые данные.",
                _=>"Имя и пароль нужны только для прокси с авторизацией. Windows защищает сохранённые данные."
            });
            try
            {
                var route=Mode=="auto"?null:Resolve(Choice());
                if(Mode=="auto" && _current!="")
                {
                    _endpoint.Text=_current;
                    _endpoint.Visibility=Visibility.Visible;
                }
                if(Mode is "system" or "tgws" && route!=null)
                {
                    var host=route.Server.Contains(':')?"["+route.Server+"]":route.Server;
                    var method=route.Mode switch {"http"=>"HTTP CONNECT","mtproto"=>"MTProto",_=>"SOCKS5"};
                    _endpoint.Text=method+"   "+host+":"+route.Port.ToString(CultureInfo.InvariantCulture);
                    _endpoint.Visibility=Visibility.Visible;
                }
                Ready=true;
            }
            catch(InvalidDataException ex)
            {
                Ready=false;
                if(!manual || Server.Text.Length>0 && Port.Text.Length>0 && (Mode!="mtproto" || Secret.Password.Length>0))
                    _hint.Text=T(ex.Message);
            }
            Check.IsEnabled=(Ready && Mode!="direct") || Mode is "tgws" or "system";
            Changed?.Invoke();
        }

        private async void Paste(object sender,RoutedEventArgs args)
        {
            if(App.Preview || App.Smoke) return;
            int revision=_revision;
            _paste.IsEnabled=false;
            Changed?.Invoke();
            try
            {
                var data=Clipboard.GetContent();
                if(!data.Contains(StandardDataFormats.Text)) throw new InvalidDataException();
                var text=await data.GetTextAsync();
                if(!_closed && revision==_revision) Fill(ProxyProfile.FromLink(text));
            }
            catch
            {
                if(!_closed && revision==_revision) _hint.Text=T(ProxyProfile.BadLink);
            }
            finally
            {
                if(!_closed)
                {
                    _paste.IsEnabled=true;
                    Changed?.Invoke();
                }
            }
        }

        private async void TestRoute(object sender,RoutedEventArgs args)
        {
            if(!App.Preview && !App.Smoke) await Probe(DriveClient.CheckProxyAsync);
        }

        internal async Task Probe(Func<ProxyProfile,CancellationToken,Task<long>> test,ConnectionFinder? finder=null)
        {
            if(!_closed && _checking==null && (Mode is "tgws" or "system")) Refresh();
            if(!CanApply || Mode=="direct" || _closed) return;
            using var check=new CancellationTokenSource();
            _checking=check;
            Check.IsEnabled=false;
            Changed?.Invoke();
            StatusText.Text=T("Проверяем связь с Telegram…");
            _ring.Visibility=Visibility.Visible;
            _ring.IsActive=true;
            try
            {
                if(Mode=="auto")
                {
                    var result=await (finder??ConnectionFinder.Local).Find(check.Token);
                    if(!check.IsCancellationRequested)
                        StatusText.Text=result.Route==null?T("Напрямую до telegram.org за {0} мс",result.Milliseconds):
                            T("Telegram через {0} за {1} мс",ConnectionName(result.Route),result.Milliseconds);
                }
                else
                {
                    var elapsed=await test(Resolve(Choice())!,check.Token);
                    if(!check.IsCancellationRequested) StatusText.Text=T("Telegram ответил за {0} мс",elapsed);
                }
            }
            catch(Exception ex)
            {
                if(!check.IsCancellationRequested) StatusText.Text=T(ErrorMessage(ex));
            }
            finally
            {
                if(_checking==check)
                {
                    _checking=null;
                    _ring.IsActive=false;
                    _ring.Visibility=Visibility.Collapsed;
                    Check.IsEnabled=Ready;
                    Changed?.Invoke();
                }
            }
        }

        public void Dispose()
        {
            _closed=true;
            CancelTest();
            User.Text=Password.Password=Secret.Password="";
            Changed=null;
        }
    }
}
