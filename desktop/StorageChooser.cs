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

    private string? ConnectionReason(long id) =>
        _removing.Contains(id) ? RemoveTitle :
        _spaces.ContainsKey(id) || _pendingSpaces.ContainsKey(id) ? "Режим облака" :
        _syncRules.TryGetValue(id,out var sync) ? sync.OnChange ? "Синхронизация" : "По расписанию" :
        _folders.ContainsKey(id) ? "Синхронизация" : null;
    private bool Connected(long id)=>ConnectionReason(id)!=null;

    private ComboBoxItem StorageChoice(Target target,string? reason)
    {
        var title=ChatIdentity(target);
        var status=reason!=null?T(reason):target.WholeForum?T(ChooseTopic):null;
        var body=new StackPanel{Spacing=2};
        var name=Note(title);
        name.MaxLines=1;
        name.TextTrimming=TextTrimming.CharacterEllipsis;
        body.Children.Add(name);
        if(status!=null) body.Children.Add(SecondaryText(status));
        var row=new ComboBoxItem{Content=body,Tag=target,IsEnabled=reason==null,
            HorizontalContentAlignment=HorizontalAlignment.Stretch};
        var label=status==null?title:title+"\n"+status;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row,label);
        ToolTipService.SetToolTip(row,label);
        return row;
    }

    // Explorer has no selected chat of its own. Offer destinations in the
    // confirmation instead of silently relying on the last open conversation.
    private ContentDialog UploadConfirmation(IReadOnlyList<string> paths,Target proposed,
        IReadOnlyList<Target>? choices,ComboBox picker)
    {
        var box=new StackPanel{Spacing=12};
        var title=paths.Count==1 ? "Отправить файл?" : T("Отправить файлы ({0})?",paths.Count);
        var dialog=FolderDialog(title,box,"Отправить");
        if(paths.Count==1) box.Children.Add(PathText(DriveClient.Display(paths[0],500)));
        if(choices!=null)
        {
            picker.Header=T("Чат");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(picker,T("Чат"));
            picker.PlaceholderText=T("Выберите чат");
            picker.HorizontalAlignment=HorizontalAlignment.Stretch;
            foreach(var target in choices.Where(t=>t.Allowed).DistinctBy(t=>t.Id))
            {
                var row=StorageChoice(target,target.Closed?"Закрыта":null);
                picker.Items.Add(row);
                if(row.IsEnabled && proposed.SameDestination(target)) picker.SelectedItem=row;
            }
            void Update()
            {
                var selected=(picker.SelectedItem as ComboBoxItem)?.Tag as Target;
                dialog.IsPrimaryButtonEnabled=selected is {Closed:false};
                dialog.PrimaryButtonText=T(selected?.WholeForum==true?ChooseTopic:"Отправить");
            }
            picker.SelectionChanged+=(_,_)=>Update();
            Update();
            box.Children.Add(picker);
            if(_session!=null) box.Children.Add(Note((Test ? Network+"\n" : "")+T("Аккаунт")+$" ID {_session.Account}"));
        }
        else box.Children.Add(Note(Destination(proposed)));
        box.Children.Add(Note(T("Имена и файлы будут доступны Telegram и участникам чата.")));
        if(paths.Count>1) box.Children.Add(new ListView { MaxHeight=170,SelectionMode=ListViewSelectionMode.None,
            ItemsSource=paths.Select(p=>DriveClient.Display(p,500)).ToArray() });
        return dialog;
    }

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
            if(!target.Allowed) continue;
            string? reason=target.Closed?"Закрыта":backup || target.WholeForum?null:ConnectionReason(target.Id);
            var item=StorageChoice(target,reason);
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
                "removed"=>"Эту папку уже удаляли из Telegram. При подключении NoTFS заново проверит файлы и отправит их в чат.",
                "existing"=>"В чате найдена одноимённая папка. Если продолжить её историю, файлы с одинаковыми путями получат общие версии.",
                "shared"=>"В чате уже есть другие папки. В Telegram все файлы будут в одной ленте. В NoTFS у каждой папки своя история.",
                _ when picker.SelectedIndex==0=>"В группе будете только вы. Автоудаление выключено. Файлы отправятся после отдельного подтверждения.",
                _ when picker.SelectedIndex==1=>"Канал создаётся без подписчиков и автоудаления. Для проверки авторства публикации будут подписаны вашим профилем.",
                _ when selected?.WholeForum==true=>T(ChooseTopic),
                _ when selected!=null=>ChatIdentity(selected),
                _ when backup=>"Выберите чат или создайте новый",
                _=>"Для смены папки откройте занятый чат и отключите синхронизацию или режим облака."
            });
            link.Visibility=VisibleIf(warning is "existing" or "removed");
            link.Content=Note(T(warning=="removed"?"Снова отправить эту папку в Telegram.":"Это та же папка. Продолжить её историю."));
            dialog.PrimaryButtonText=T(create?"Создать чат":selected?.WholeForum==true?ChooseTopic:"Далее");
            dialog.IsPrimaryButtonEnabled=create ? Target.ValidTitle(title.Text.Trim()) :
                selected!=null && !selected.Closed && (selected.WholeForum || backup || !Connected(selected.Id)) &&
                warning!="conflict" && (warning is not ("existing" or "removed") || link.IsChecked==true);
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
        List<Target> targets=path==null ? [] : await Client.TargetsAsync(refresh:true);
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
            if(selected.WholeForum)
            {
                if(await PickTopic(selected,folder:!backup) is not {} topic) continue;
                selected=topic;
                targets=[..targets.Where(t=>t.Id!=selected.Id),selected];
            }
            else if(selected.TopicId>0) selected=await Client.VerifyTopic(selected,writing:true);
            if(!selected.CanWrite || chat!=_destination.Id) return null;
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
