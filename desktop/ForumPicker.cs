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
        var picker=new ListView{MaxHeight=237,SelectionMode=ListViewSelectionMode.Single};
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
        var search=new TextBox{PlaceholderText=T("Поиск тем")};
        AutomationProperties.SetName(search,search.PlaceholderText);
        AutomationProperties.SetName(picker,T(ChooseTopic));
        var empty=Note(T("Темы не найдены"));
        var body=new StackPanel{Spacing=10};
        var header=DialogRow("\uE716",TargetOption.Caption(group));
        ToolTipService.SetToolTip(header,ChatIdentity(group));
        body.Children.Add(header);
        body.Children.Add(search);
        body.Children.Add(picker);
        body.Children.Add(empty);
        var dialog=QuestionDialog("Выберите тему",body,browse?"Открыть":"Выбрать",348);
        dialog.DefaultButton=ContentDialogButton.None;
        var rows=topics.Select(topic=>(Topic:topic,Name:DriveClient.Display(topic.TopicFor(group),128))).ToArray();
        // Filtering a list must never remove the distinguishing number.
        var duplicates=rows.GroupBy(p=>p.Name.Trim(),StringComparer.OrdinalIgnoreCase)
            .Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        void FilterTopics()
        {
            picker.SelectedIndex=-1;
            picker.Items.Clear();
            dialog.IsPrimaryButtonEnabled=false;
            string query=search.Text.Trim();
            if(browse && query=="") picker.Items.Add(new ListViewItem{Content=T(AllTopics),Tag=group});
            foreach(var (topic,name) in rows)
            {
                string number=topic.TopicId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                bool byNumber=(query.StartsWith('#') || query.StartsWith('№')) && int.TryParse(query.AsSpan(1),out _);
                if(byNumber ? number!=query[1..].Trim() :
                    !name.Contains(query,StringComparison.OrdinalIgnoreCase) && number!=query) continue;
                string? reason=topic.Closed ? "Закрыта" : folder ? ConnectionReason(topic.Id) : null;
                var row=new Grid {ColumnSpacing=10,MinHeight=36};
                row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
                row.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
                row.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
                var title=Note(name);
                title.VerticalAlignment=VerticalAlignment.Center;
                row.Children.Add(title);
                var state=new StackPanel{Spacing=2,MaxWidth=134,VerticalAlignment=VerticalAlignment.Center};
                var id=T("№ {0}",number);
                if(duplicates.Contains(name.Trim())) state.Children.Add(SecondaryText(id));
                if(reason!=null) state.Children.Add(SecondaryText(T(reason)));
                Grid.SetColumn(state,1);
                row.Children.Add(state);
                var check=new FontIcon{Glyph="\uE73E",FontSize=14,Opacity=0};
                Grid.SetColumn(check,2);
                row.Children.Add(check);
                var item=new ListViewItem{Tag=topic,Content=row,HorizontalContentAlignment=HorizontalAlignment.Stretch,
                    IsEnabled=reason==null || browse || readOnly};
                item.RegisterPropertyChangedCallback(ListViewItem.IsSelectedProperty,(_,_)=>check.Opacity=item.IsSelected?1:0);
                AutomationProperties.SetName(item,string.Join(", ",reason==null ? new[]{name,id} : new[]{name,id,T(reason)}));
                ToolTipService.SetToolTip(item,ChatIdentity(topic));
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
