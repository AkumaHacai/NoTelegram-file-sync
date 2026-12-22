using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private async void CreateChatClicked(object sender,RoutedEventArgs args)
    {
        TargetPopup.Hide();
        await Run("Создать приватный чат",async ()=>
        {
            if(await ChooseStorage(null) is {} target) UseStorage(target);
        });
    }

    private bool Connected(long id)=>_folders.ContainsKey(id) || _syncRules.ContainsKey(id) ||
        _spaces.ContainsKey(id) || _pendingSpaces.ContainsKey(id);

    private ContentDialog StorageDialog(string? path,IEnumerable<Target> targets,ComboBox picker,TextBox title,CheckBox link,
        bool backup=false,Target? reviewed=null,string state="")
    {
        var body=new StackPanel{Spacing=10};
        if(path!=null) body.Children.Add(PathText(path));
        picker.HorizontalAlignment=HorizontalAlignment.Stretch;
        picker.Header=T("Чат");
        picker.PlaceholderText=T("Выберите чат или создайте новый");
        picker.Items.Add(T("Новая приватная группа"));
        picker.Items.Add(T("Новый приватный канал"));
        if(path==null) picker.SelectedIndex=0;
        foreach(var target in targets)
        {
            if(!target.Allowed || !backup && Connected(target.Id)) continue;
            var label=ChatIdentity(target);
            var item=new ComboBoxItem{Content=label,Tag=target};
            ToolTipService.SetToolTip(item,label);
            picker.Items.Add(item);
            if(target.Id==reviewed?.Id || reviewed==null && backup && target.Id==_destination.Id)
                picker.SelectedItem=item;
        }
        body.Children.Add(picker);
        title.Header=T("Название чата");
        title.MaxLength=128;
        title.IsSpellCheckEnabled=false;
        var leaf=path==null ? "" : Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        title.Text=leaf.Length is >0 and <=120 ? $"{leaf} (NoTFS)" : "";
        body.Children.Add(title);
        var hint=Note("");
        body.Children.Add(hint);
        link.Content=Note(T("Это та же папка. Продолжить её историю."));
        body.Children.Add(link);
        var dialog=FolderDialog(path==null?"Создать приватный чат":"Где хранить папку?",body,"Далее");
        void Update()
        {
            bool create=picker.SelectedIndex is 0 or 1;
            var selected=(picker.SelectedItem as ComboBoxItem)?.Tag as Target;
            string warning=selected!=null && selected.Id==reviewed?.Id ? state : "";
            title.Visibility=VisibleIf(create);
            hint.Text=T(warning switch
            {
                "conflict"=>"В этом чате уже есть другая папка с таким именем. Выберите другой чат или переименуйте папку.",
                "existing"=>"В чате найдена одноимённая папка. Если продолжить её историю, файлы с одинаковыми путями получат общие версии.",
                "shared"=>"В чате уже есть другие папки. В Telegram все файлы будут в одной ленте. В NoTFS у каждой папки своя история.",
                _ when picker.SelectedIndex==0=>"В группе будете только вы. Автоудаление выключено. Файлы отправятся после отдельного подтверждения.",
                _ when picker.SelectedIndex==1=>"Канал создаётся без подписчиков и автоудаления. Для проверки авторства публикации будут подписаны вашим профилем.",
                _ when selected!=null=>ChatIdentity(selected),
                _ when backup=>"Выберите чат или создайте новый",
                _=>"Доступны «Избранное» и чаты, где вы администратор или владелец. Чаты с подключённой папкой скрыты."
            });
            link.Visibility=VisibleIf(warning=="existing");
            dialog.PrimaryButtonText=T(create?"Создать чат":"Далее");
            dialog.IsPrimaryButtonEnabled=create ? Target.ValidTitle(title.Text.Trim()) :
                selected!=null && warning!="conflict" && (warning!="existing" || link.IsChecked==true);
        }
        picker.SelectionChanged+=(_,_)=>{ link.IsChecked=false; Update(); };
        title.RegisterPropertyChangedCallback(TextBox.TextProperty,(_,_)=>Update());
        link.Checked+=(_,_)=>Update();
        link.Unchecked+=(_,_)=>Update();
        Update();
        return dialog;
    }

    private async Task<Target?> ChooseStorage(string? path,bool backup=false,Action<string>? approved=null,
        Func<Target,Task<bool>>? beforeRead=null)
    {
        if(_session==null || App.Preview || App.Smoke) return null;
        if(path!=null && !backup && (CloudRoots().Any(root=>Overlap(root,path)) || _folders.Values.Any(root=>Overlap(root,path)) ||
            _syncRules.Values.Any(r=>Overlap(r.Source,path))))
            throw new InvalidOperationException("Эта папка или её часть уже подключена.");
        var chat=_destination.Id;
        // Only the write directory belongs here. Recovery can include ordinary members.
        List<Target> targets=path==null ? [] : await Client.TargetsAsync(refresh:false);
        Target? reviewed=null;
        string state="";
        while(true)
        {
            Progress.Visibility=Visibility.Collapsed;
            var picker=new ComboBox();
            var title=new TextBox();
            var dialog=StorageDialog(path,targets,picker,title,new CheckBox(),backup,reviewed,state);
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary || chat!=_destination.Id) return null;
            Progress.Visibility=Visibility.Visible;
            if(picker.SelectedIndex is 0 or 1)
            {
                var created=await Client.CreateChatAsync(title.Text,picker.SelectedIndex==1);
                UpdateTarget(created); // The chat exists even if the user later cancels sync.
                if(beforeRead!=null && !await beforeRead(created)) return null;
                approved?.Invoke("new");
                return created;
            }
            if(path==null || picker.SelectedItem is not ComboBoxItem {Tag:Target selected}) return null;
            if(reviewed?.Id!=selected.Id && beforeRead!=null && !await beforeRead(selected)) return null;
            if(backup) return selected;
            if(Connected(selected.Id)) throw new InvalidOperationException("К этому чату уже подключена папка.");
            if(reviewed?.Id==selected.Id)
            {
                if(state=="conflict") return null;
                approved?.Invoke(state);
                return selected;
            }
            state=await Client.FolderStatusAsync(path,selected.Id);
            if(chat!=_destination.Id) return null;
            if(state is "known" or "new") { approved?.Invoke(state); return selected; }
            reviewed=selected;
        }
    }

    private void UseStorage(Target target)
    {
        UpdateTarget(target);
        if(target.Id!=_destination.Id) BrowseChat(target);
        else { _destination=target; UpdateTargetButton(); }
        RememberTarget();
    }
}
