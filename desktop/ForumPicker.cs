using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    // Keep recovery labels separate from the write directory.
    private readonly Dictionary<long,Target> _readTopics=[];
    private string CurrentChatLabel(long chat)
    {
        if((_targets.Find(t=>t.Id==chat) ?? _readTopics.GetValueOrDefault(chat)) is {} target)
            return ChatIdentity(target);
        return Target.IsTopicKey(chat) ? T(TreeTitle) : FormattableString.Invariant($"ID {chat}");
    }

    private const string ChooseTopic="Выбрать тему";
    private const string AllTopics="Все темы (просмотр)";
    private const string ClosedTopic="Тема закрыта или скрыта. Файлы не отправлены.";
    private const string TopicRequired="Для этой группы выберите тему. Автоматический переход в General отключён.";

    private async void TopicClicked(object sender,RoutedEventArgs args)=>await BrowseTopics(_destination);

    private Task BrowseTopics(Target target)=>Run(ChooseTopic,async ()=>
    {
        if(_session==null || App.Preview || App.Smoke) return;
        var group=_targets.Find(t=>t.Id==target.PhysicalId && t.WholeForum) ?? throw new InvalidOperationException(AccessChanged);
        if(await PickTopic(group,browse:true) is {} selected) UseStorage(selected);
    });

    private async Task<Target?> PickTopic(Target group,bool browse=false,bool readOnly=false,bool folder=false)
    {
        var owner=Client;
        var topics=await owner.ForumTopicsAsync(group,readOnly);
        if(owner!=_client || _session==null || _stopping) return null;
        if(!browse && topics.Length==0) throw new InvalidOperationException("Доступных тем нет. Обновите список чатов.");
        Progress.Visibility=Visibility.Collapsed;
        var picker=new ListView{Height=196,SelectionMode=ListViewSelectionMode.Single};
        var dialog=TopicDialog(group,topics,picker,browse,readOnly,folder);
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary ||
            picker.SelectedItem is not ListViewItem {IsEnabled:true,Tag:Target selected} ||
            owner!=_client || _session==null || _stopping) return null;
        Progress.Visibility=Visibility.Visible;
        if(selected.WholeForum) return browse ? group : null;
        // A recovery-only group must never become the active write destination.
        if(readOnly)
        {
            _readTopics[selected.Id]=selected;
            return selected;
        }
        return await owner.VerifyTopic(selected,writing:!browse);
    }

    private ContentDialog TopicDialog(Target group,Target[] topics,ListView picker,bool browse,bool readOnly,bool folder)
    {
        var search=new TextBox{PlaceholderText=T("Поиск по темам")};
        AutomationProperties.SetName(search,search.PlaceholderText);
        AutomationProperties.SetName(picker,T(ChooseTopic));
        var empty=Note(T("Темы не найдены"));
        var body=new StackPanel{Spacing=10};
        body.Children.Add(Note(ChatIdentity(group),true));
        body.Children.Add(search);
        body.Children.Add(picker);
        body.Children.Add(empty);
        var dialog=FolderDialog(ChooseTopic,body,browse?"Открыть":"Далее");
        void FilterTopics()
        {
            picker.SelectedIndex=-1;
            picker.Items.Clear();
            dialog.IsPrimaryButtonEnabled=false;
            string query=search.Text.Trim();
            if(browse && query=="") picker.Items.Add(new ListViewItem{Content=T(AllTopics),Tag=group});
            foreach(var topic in topics)
            {
                string name=topic.Title.StartsWith(group.Title+" › ",StringComparison.Ordinal)
                    ? topic.Title[(group.Title.Length+3)..] : topic.Title;
                string label=$"{DriveClient.Display(name,128)}  (#{topic.TopicId})";
                if(!label.Contains(query,StringComparison.OrdinalIgnoreCase)) continue;
                string? reason=topic.Closed ? "Закрыта" : folder ? ConnectionReason(topic.Id) : null;
                if(reason!=null) label+=" — "+T(reason);
                var item=new ListViewItem{Tag=topic,Content=Note(label),IsEnabled=reason==null || browse || readOnly};
                AutomationProperties.SetName(item,label);
                picker.Items.Add(item);
            }
            empty.Visibility=VisibleIf(picker.Items.Count==0);
            picker.Visibility=VisibleIf(picker.Items.Count>0);
        }
        search.RegisterPropertyChangedCallback(TextBox.TextProperty,(_,_)=>FilterTopics());
        picker.SelectionChanged+=(_,_)=>dialog.IsPrimaryButtonEnabled=picker.SelectedItem is ListViewItem{IsEnabled:true};
        FilterTopics();
        return dialog;
    }
}
