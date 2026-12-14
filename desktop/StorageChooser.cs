using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private async void CreateChatClicked(object sender,RoutedEventArgs args)
    {
        TargetPopup.Hide();
        await Run("Создать приватный чат",()=>ChooseStorage(null));
    }

    private ContentDialog StorageDialog(string? path,string state,ComboBox picker,TextBox title,CheckBox link)
    {
        var body=new StackPanel{Spacing=10};
        if(path!=null) body.Children.Add(PathText(path));
        if(state is "busy" or "conflict" or "existing" or "shared")
        {
            body.Children.Add(Note(TargetLabel(_destination),true));
            body.Children.Add(Note(T(state switch
            {
                "busy"=>"К этому чату уже подключена папка. Для второй папки создайте отдельный чат.",
                "conflict"=>"В этом чате уже есть другая папка с таким именем. Создайте отдельный чат или переименуйте папку.",
                "existing"=>"В чате найдена одноимённая папка. Если продолжить её историю, файлы с одинаковыми путями получат общие версии.",
                _=>"В чате уже есть другие папки. В Telegram все файлы будут в одной ленте. В NoTFS у каждой папки своя история."
            })));
        }
        bool current=path!=null && state is not ("busy" or "conflict");
        picker.HorizontalAlignment=HorizontalAlignment.Stretch;
        picker.Header=T("Чат");
        picker.Items.Add(T("Приватная группа"));
        picker.Items.Add(T("Приватный канал"));
        if(current) picker.Items.Add(TargetLabel(_destination)+(_destination.Id==0?"":$" (ID {_destination.Id})"));
        picker.SelectedIndex=current && state is not ("existing" or "shared") ? 2 : 0;
        body.Children.Add(picker);
        title.Header=T("Название чата");
        title.MaxLength=128;
        title.IsSpellCheckEnabled=false;
        var leaf=path==null ? "" : Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        title.Text=leaf.Length is >0 and <=120 ? $"{leaf} (NoTFS)" : "";
        body.Children.Add(title);
        link.Content=Note(T("Это та же папка. Продолжить её историю."));
        body.Children.Add(link);
        var hint=Note("");
        body.Children.Add(hint);
        var dialog=FolderDialog(path==null?"Создать приватный чат":"Где хранить папку?",body,"Далее");
        dialog.DefaultButton=ContentDialogButton.None;
        void Update()
        {
            bool create=picker.SelectedIndex is 0 or 1;
            title.Visibility=VisibleIf(create);
            hint.Visibility=VisibleIf(create || state is "new" or "unchecked");
            hint.Text=T(picker.SelectedIndex switch
            {
                0=>"В группе будете только вы. Автоудаление выключено. Файлы отправятся после отдельного подтверждения.",
                1=>"Канал создаётся без подписчиков и автоудаления. Для проверки авторства публикации будут подписаны вашим профилем.",
                _=>"Чтобы хранить файлы отдельно, выберите в списке приватную группу или канал."
            });
            link.Visibility=VisibleIf(!create && state=="existing");
            dialog.PrimaryButtonText=T(create?"Создать чат":"Далее");
            dialog.IsPrimaryButtonEnabled=create ? Target.ValidTitle(title.Text.Trim()) :
                current && picker.SelectedIndex==2 && (state!="existing" || link.IsChecked==true);
        }
        picker.SelectionChanged+=(_,_)=>Update();
        title.RegisterPropertyChangedCallback(TextBox.TextProperty,(_,_)=>Update());
        link.Checked+=(_,_)=>Update();
        link.Unchecked+=(_,_)=>Update();
        Update();
        return dialog;
    }

    private async Task<bool> ChooseStorage(string? path,bool backup=false)
    {
        if(_session==null || App.Preview || App.Smoke) return false;
        string state="new";
        var chat=_destination.Id;
        if(path!=null && !backup)
        {
            if(CloudRoots().Any(root=>Overlap(root,path)) || _folders.Values.Any(root=>Overlap(root,path)))
                throw new InvalidOperationException("Эта папка или её часть уже подключена.");
            state=_folder!=null || _space!=null || _resumePending ? "busy" : "unchecked";
        }
        while(true)
        {
            Progress.Visibility=Visibility.Collapsed;
            var picker=new ComboBox();
            var title=new TextBox();
            var dialog=StorageDialog(path,state,picker,title,new CheckBox());
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary || chat!=_destination.Id) return false;
            Progress.Visibility=Visibility.Visible;
            if(picker.SelectedIndex==2)
            {
                if(state!="unchecked" || path==null) return true;
                state=await Client.FolderStatusAsync(path,chat);
                if(chat!=_destination.Id) return false;
                if(state is "known" or "new") return true;
                continue;
            }
            if(picker.SelectedIndex is not (0 or 1)) return false;
            var target=await Client.CreateChatAsync(title.Text,picker.SelectedIndex==1);
            _targets.RemoveAll(t=>t.Id==target.Id);
            _targets.Add(target);
            BrowseChat(target);
            RememberTarget();
            return true;
        }
    }
}
