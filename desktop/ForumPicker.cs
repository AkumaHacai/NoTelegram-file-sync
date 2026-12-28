using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Text;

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
        var picker=new StackPanel{Spacing=2};
        var dialog=TopicDialog(group,topics,picker,browse,readOnly,folder);
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary ||
            ChosenTopic(picker) is not {} selected ||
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

    private static IEnumerable<RadioButton> TopicChoices(StackPanel picker)=>
        picker.Children.OfType<Border>().Where(b=>b.Visibility==Visibility.Visible).Select(b=>(RadioButton)b.Child);

    private static Target? ChosenTopic(StackPanel picker)=>
        TopicChoices(picker).FirstOrDefault(button=>button.IsEnabled && button.IsChecked==true)?.Tag as Target;

    private ContentDialog TopicDialog(Target group,Target[] topics,StackPanel picker,bool browse,bool readOnly,bool folder)
    {
        var search=new TextBox{PlaceholderText=T("Поиск тем"),Padding=new Thickness(34,5,12,5)};
        AutomationProperties.SetAutomationId(search,"TopicSearch");
        AutomationProperties.SetName(search,search.PlaceholderText);
        var field=new Grid();
        field.Children.Add(search);
        field.Children.Add(new FontIcon
        {
            Glyph="\uE721",FontSize=14,HorizontalAlignment=HorizontalAlignment.Left,
            Margin=new Thickness(11,0,0,0),VerticalAlignment=VerticalAlignment.Center,IsHitTestVisible=false,Opacity=.75
        });
        var empty=SecondaryText(T("Темы не найдены"));
        empty.HorizontalAlignment=HorizontalAlignment.Center;
        var scroll=new ScrollViewer
        {
            Content=picker,MaxHeight=262,HorizontalContentAlignment=HorizontalAlignment.Stretch,
            HorizontalScrollMode=ScrollMode.Disabled,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled
        };
        AutomationProperties.SetName(scroll,T(ChooseTopic));
        var list=new Grid{Children={scroll,empty}};
        var body=new StackPanel{Spacing=12,Children={field,list}};
        string title=T("Темы группы «{0}»",TargetOption.Caption(group));
        var dialog=QuestionDialog(title,body,browse?"Открыть":"Выбрать",368);
        // Keep the search field and confirmation in place as results narrow.
        double height=Math.Clamp((topics.Length+(browse?1:0))*44-2,174,262);
        var host=(ScrollViewer)dialog.Content;
        host.Width+=16;
        host.Margin=new Thickness(-8,0,-8,0);
        field.Margin=new Thickness(8,0,8,0);
        list.Height=scroll.MaxHeight=Math.Min(height,host.MaxHeight-44);
        var heading=Note(title,true);
        heading.FontSize=20;
        heading.MaxLines=2;
        heading.TextTrimming=TextTrimming.CharacterEllipsis;
        ToolTipService.SetToolTip(heading,ChatIdentity(group));
        dialog.Title=heading;
        AutomationProperties.SetName(dialog,title);
        dialog.DefaultButton=ContentDialogButton.None;
        dialog.PrimaryButtonStyle=(Style)Application.Current.Resources["AccentButtonStyle"];
        dialog.IsPrimaryButtonEnabled=false;
        var rows=topics.Select(topic=>(Topic:topic,Name:DriveClient.Display(topic.TopicFor(group),128))).ToArray();
        // Keep the number next to a duplicate even when only one match is visible.
        var duplicates=rows.GroupBy(p=>p.Name.Trim(),StringComparer.OrdinalIgnoreCase)
            .Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var groupName=Guid.NewGuid().ToString("N");
        var choices=new List<(Border Frame,string Name,string Number)>();
        void Choice(Target topic,string name,string? reason)
        {
            string number=topic.TopicId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string id=T("№ {0}",number);
            var row=new Grid{ColumnSpacing=8,MinHeight=32,VerticalAlignment=VerticalAlignment.Center};
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
            var label=Note(name);
            label.TextWrapping=TextWrapping.NoWrap;
            label.TextTrimming=TextTrimming.CharacterEllipsis;
            label.VerticalAlignment=VerticalAlignment.Center;
            var caption=new Grid{HorizontalAlignment=HorizontalAlignment.Left,ColumnSpacing=9};
            caption.ColumnDefinitions.Add(new ColumnDefinition());
            caption.Children.Add(label);
            if(!topic.WholeForum && duplicates.Contains(name.Trim()))
            {
                caption.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
                var numberLabel=SecondaryText(id);
                Grid.SetColumn(numberLabel,1);
                caption.Children.Add(numberLabel);
            }
            row.Children.Add(caption);
            if(reason!=null)
            {
                var state=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6,VerticalAlignment=VerticalAlignment.Center};
                if(topic.Closed) state.Children.Add(new FontIcon{Glyph="\uE72E",FontSize=13,Style=(Style)Application.Current.Resources["MutedSymbol"]});
                var hint=SecondaryText(T(reason));
                hint.MaxWidth=124;
                state.Children.Add(hint);
                Grid.SetColumn(state,1);
                row.Children.Add(state);
            }
            var radio=new RadioButton
            {
                Tag=topic,Content=row,GroupName=groupName,IsEnabled=reason==null || browse || readOnly,
                HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch,
                VerticalAlignment=VerticalAlignment.Center,MinHeight=32,Padding=new Thickness(10,0,4,0)
            };
            if(!radio.IsEnabled)
            {
                label.Style=(Style)Application.Current.Resources["Detail"];
                label.FontSize=14;
            }
            var frame=new Border{Child=radio,MinHeight=42,Padding=new Thickness(8,0,6,0),CornerRadius=new CornerRadius(4)};
            AutomationProperties.SetName(radio,topic.WholeForum ? name :
                string.Join(", ",reason==null ? new[]{name,id} : new[]{name,id,T(reason)}));
            ToolTipService.SetToolTip(radio,ChatIdentity(topic));
            radio.Checked+=(_,_)=>{
                frame.Style=(Style)Application.Current.Resources["SelectedTopic"];
                label.FontWeight=FontWeights.SemiBold;
                dialog.IsPrimaryButtonEnabled=radio.IsEnabled && frame.Visibility==Visibility.Visible;
            };
            radio.Unchecked+=(_,_)=>{
                frame.Style=null;
                label.FontWeight=FontWeights.Normal;
                dialog.IsPrimaryButtonEnabled=ChosenTopic(picker)!=null;
            };
            choices.Add((frame,name,number));
            picker.Children.Add(frame);
        }
        if(browse) Choice(group,T("Все темы"),null);
        foreach(var (topic,name) in rows)
            Choice(topic,name,topic.Closed ? "Закрыта" : folder ? ConnectionReason(topic.Id) : null);

        void FilterTopics()
        {
            string query=search.Text.Trim();
            bool byNumber=(query.StartsWith('#') || query.StartsWith('№')) && int.TryParse(query.AsSpan(1),out _);
            foreach(var (frame,name,number) in choices)
            {
                var radio=(RadioButton)frame.Child;
                radio.IsChecked=false;
                bool match=radio.Tag is Target {WholeForum:true} ? query.Length==0 :
                    byNumber ? number==query[1..].Trim() :
                    name.Contains(query,StringComparison.OrdinalIgnoreCase) || number==query;
                frame.Visibility=VisibleIf(match);
            }
            dialog.IsPrimaryButtonEnabled=false;
            bool found=TopicChoices(picker).Any();
            empty.Visibility=VisibleIf(!found);
            scroll.Visibility=VisibleIf(found);
            scroll.ChangeView(null,0,null,true);
        }
        search.RegisterPropertyChangedCallback(TextBox.TextProperty,(_,_)=>FilterTopics());
        FilterTopics();
        return dialog;
    }
}
