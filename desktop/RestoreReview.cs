using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Ellipse = Microsoft.UI.Xaml.Shapes.Ellipse;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private sealed partial class RestoreDialog
    {
        private static readonly GridLength Star=new(1,GridUnitType.Star);

        private static Grid Columns(double gap,params GridLength[] widths)
        {
            var row=new Grid { ColumnSpacing=gap };
            foreach(var width in widths) row.ColumnDefinitions.Add(new ColumnDefinition { Width=width });
            return row;
        }

        private static void Add(Grid row,FrameworkElement item,int col,int line=0)
        {
            Grid.SetColumn(item,col);
            Grid.SetRow(item,line);
            row.Children.Add(item);
        }

        private static TextBlock Muted(string value) =>
            new() { Text=value,TextWrapping=TextWrapping.Wrap,FontSize=13,Opacity=.75 };

        private static TextBlock SingleLine(TextBlock label)
        {
            label.TextWrapping=TextWrapping.NoWrap;
            label.TextTrimming=TextTrimming.CharacterEllipsis;
            label.VerticalAlignment=VerticalAlignment.Center;
            ToolTipService.SetToolTip(label,label.Text);
            return label;
        }

        private TextBlock FolderLabel(bool muted=false)
        {
            string full=folder.Text;
            var label=SingleLine(muted ? Muted(full) : Note(full));
            label.FlowDirection=FlowDirection.LeftToRight;
            label.TextReadingOrder=TextReadingOrder.UseFlowDirection;
            AutomationProperties.SetName(label,full);
            // Keep the drive and the final folder distinguishable even when
            // two destinations share a long prefix. The tooltip keeps the path.
            label.IsTextTrimmedChanged+=(_,_) =>
            {
                if (!label.IsTextTrimmed || label.Text!=full) return;
                string compact=Path.Combine(Path.GetPathRoot(full)!,"…",Path.GetFileName(full));
                if (compact.Length<full.Length) label.Text=compact;
            };
            return label;
        }

        private static Grid Pair(TextBlock first,TextBlock second,double maxFirst,double gap)
        {
            var row=Columns(gap,GridLength.Auto,GridLength.Auto,Star);
            row.ColumnDefinitions[0].MaxWidth=maxFirst;
            row.Children.Add(first);
            var divider=new Ellipse { Width=2,Height=2,Style=(Style)Application.Current.Resources["RestoreDivider"] };
            AutomationProperties.SetAccessibilityView(divider,AccessibilityView.Raw);
            Add(row,divider,1);
            Add(row,second,2);
            return row;
        }

        private static FrameworkElement Caption(DriveFile file)
        {
            string label=file.DisplayName;
            if (label.EndsWith(".tfsbackup",StringComparison.OrdinalIgnoreCase) && label.Length>10)
                label=label[..^10];
            var name=SingleLine(Note(label,true));
            if (file.Date is <=0 or >253402300799) return name;
            var date=DateTimeOffset.FromUnixTimeSeconds(file.Date).LocalDateTime;
            string stamp=date.ToString(date.Year==DateTime.Now.Year ? "M" : "d");
            return Pair(name,Note(stamp,true),245,4);
        }

        private static Grid MeasureRow(string label,long bytes)
        {
            var row=Columns(12,Star,GridLength.Auto);
            row.Children.Add(Note(T(label)));
            Add(row,Note(DriveFile.Bytes(bytes),true),1);
            return row;
        }

        private static string Availability(RestorePreview plan)
        {
            if (plan.Parts==0) return T("Копия доступна");
            if (plan.Parts==1) return T(plan.Retained.Parts>0 ? "Проверена 1 часть" : "Доступна 1 часть");
            bool resume=plan.Retained.Parts>0;
            return T(resume ? "Уже проверено {0} из {1} частей" : "Доступно {0} из {1} частей",
                resume ? plan.Retained.Parts : plan.Parts,plan.Parts);
        }

        private void Review(RestorePreview plan)
        {
            bool resume=plan.Retained.Parts>0;
            Dialog.Title=T("Восстановление из копии");
            Dialog.PrimaryButtonText=T(resume ? "Продолжить" : "Восстановить");
            Dialog.SecondaryButtonText=T("Назад");
            var body=new StackPanel { Width=392,Spacing=14 };
            var cap=new StackPanel { Spacing=3 };
            cap.Children.Add(Caption(file));
            cap.Children.Add(FolderLabel(muted:true));
            body.Children.Add(cap);
            var status=Columns(8,GridLength.Auto,Star);
            status.Children.Add(new FontIcon { Style=(Style)Application.Current.Resources["RestoreAvailable"] });
            var available=Note(Availability(plan),true);
            AutomationProperties.SetAutomationId(available,"RestoreAvailability");
            AutomationProperties.SetLiveSetting(available,AutomationLiveSetting.Polite);
            Add(status,available,1);
            body.Children.Add(status);
            var totals=new StackPanel { Spacing=8 };
            totals.Children.Add(MeasureRow(resume ? "Осталось скачать" : "Скачать из Telegram",plan.TransferBytes));
            totals.Children.Add(MeasureRow("Размер папки",plan.Bytes));
            body.Children.Add(totals);
            body.Children.Add(DiskDetails(plan));
            host.Content=body;
        }

        private static Expander DiskDetails(RestorePreview plan)
        {
            var disks=Columns(12,Star,GridLength.Auto,GridLength.Auto);
            disks.RowSpacing=6;
            void Row(string title,string need,string free)
            {
                int i=disks.RowDefinitions.Count;
                disks.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
                if (i>0) Add(disks,Note(title),0,i);
                var required=i==0?Muted(need):Note(need,true);
                var available=i==0?Muted(free):Note(free);
                required.HorizontalAlignment=available.HorizontalAlignment=HorizontalAlignment.Right;
                Add(disks,required,1,i);
                Add(disks,available,2,i);
            }
            Row("",T("Нужно"),T("Свободно"));
            foreach(var disk in plan.Space.Disks)
            {
                string role=T(disk.Role switch { "cache"=>"Кэш","output"=>"Папка",_=>"Кэш и папка" });
                Row(disk.Disk+"  "+role,DriveFile.Bytes(disk.Required),DriveFile.Bytes(disk.Available));
            }
            var details=new Expander
            {
                Header=T("Место на дисках"), Content=disks,
                HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch
            };
            AutomationProperties.SetAutomationId(details,"RestoreDisks");
            ToolTipService.SetToolTip(details,T("Временные файлы до {0}",DriveFile.Bytes(plan.TemporaryBytes)));
            return details;
        }

        private void Shortage(RestoreSpace space)
        {
            var low=space.Disks.Where(d=>d.Shortfall>0).ToArray();
            var title=Columns(10,GridLength.Auto,Star);
            title.Width=260;
            title.Children.Add(new FontIcon { Style=(Style)Application.Current.Resources["RestoreWarning"] });
            var warning=Note(low.Length==1 ? T("Не хватает {0}",DriveFile.Bytes(low[0].Shortfall)) :
                T("Недостаточно места"),true);
            warning.FontSize=20;
            AutomationProperties.SetAutomationId(warning,"RestoreShortfall");
            AutomationProperties.SetLiveSetting(warning,AutomationLiveSetting.Assertive);
            Add(title,warning,1);
            Dialog.Title=title;
            Dialog.PrimaryButtonText=CheckLabel;
            Dialog.SecondaryButtonText="";
            var body=new StackPanel { Width=260,Spacing=10 };
            foreach(var disk in low)
            {
                // Moving the output cannot free space on a separate cache volume.
                bool cache=disk.Role=="cache";
                var location=Columns(12,GridLength.Auto,Star,GridLength.Auto);
                location.Children.Add(new FontIcon { Glyph=cache?"\uEDA2":"\uE8B7", FontSize=17 });
                var path=cache ? SingleLine(Note(T("Кэш на диске {0}",disk.Disk))) : FolderLabel();
                if (!cache)
                {
                    Add(location,FolderButton("Изменить…","RestoreChangeFolder"),2);
                }
                Add(location,path,1);
                body.Children.Add(location);
                body.Children.Add(Pair(Muted(T("Нужно {0}",DriveFile.Bytes(disk.Required))),
                    Muted(T("Свободно {0}",DriveFile.Bytes(disk.Available))),125,7));
            }
            host.Content=body;
        }
    }
}
