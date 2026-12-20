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
    private async void ProxyClick(object sender,RoutedEventArgs args)=>await ManageConnection();

    private Task ManageConnection()=>Run("Прокси",async ()=>
    {
        Progress.Visibility=Visibility.Collapsed;
        var store=new ConnectionStore(PreferencesDirectory,Test);
        bool preview=App.Smoke || App.Preview;
        var selected=ProxyProfile.Direct;
        string warning="";
        if(!preview)
        {
            try { selected=await store.Load(); }
            catch(InvalidDataException) { warning=ProxyProfile.InvalidStore; }
        }
        using var editor=new ProxyEditor(selected,warning);
        var dialog=FolderDialog("Прокси Telegram",editor.Panel,"Применить");
        void Validate()=>dialog.IsPrimaryButtonEnabled=editor.CanApply;
        editor.Changed=Validate;
        Validate();
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary || preview) return;
        if(_transfers.Active) throw new InvalidOperationException("Дождитесь окончания операции.");
        var route=await store.Apply(editor.Choice(),_client,_connectedProxy);
        if(_client!=null) _connectedProxy=route;
        Notify("Настройки подключения Telegram сохранены.");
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

        internal ProxyEditor(ProxyProfile initial,string warning="")
        {
            Method.ItemsSource=new[]{T("Без прокси"),T("Прокси Windows"),"SOCKS5","HTTP CONNECT","MTProto"};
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

        private static ProxyProfile? Resolve(ProxyProfile profile)=>
            (App.Preview || App.Smoke) && profile==ProxyProfile.SystemProxy ?
                new("http","127.0.0.1",8080) : profile.Resolve();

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
                "direct"=>"NoTFS подключится к Telegram напрямую.",
                "system"=>"NoTFS читает ручные настройки Windows при каждом подключении.",
                "mtproto"=>"Используйте секрет от владельца прокси. Windows защищает сохранённые данные.",
                _=>"Имя и пароль нужны только для прокси с авторизацией. Windows защищает сохранённые данные."
            });
            try
            {
                var route=Resolve(Choice());
                if(Mode=="system" && route!=null)
                {
                    var host=route.Server.Contains(':')?"["+route.Server+"]":route.Server;
                    _endpoint.Text=(route.Mode=="http"?"HTTP CONNECT":"SOCKS5")+"   "+host+":"+route.Port.ToString(CultureInfo.InvariantCulture);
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
            Check.IsEnabled=Ready && Mode!="direct";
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

        internal async Task Probe(Func<ProxyProfile,CancellationToken,Task<long>> test)
        {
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
                var elapsed=await test(Resolve(Choice())!,check.Token);
                if(!check.IsCancellationRequested) StatusText.Text=T("Telegram ответил за {0} мс",elapsed);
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
