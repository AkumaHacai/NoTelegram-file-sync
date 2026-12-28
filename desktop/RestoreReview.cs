using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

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
            if (Dialog.FlowDirection==FlowDirection.RightToLeft) label.TextAlignment=TextAlignment.Right;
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

        private static FrameworkElement Caption(DriveFile file)
        {
            var name=SingleLine(Note(RestoreReport.CopyName(file),true));
            if (file.Date is <=0 or >253402300799) return name;
            var date=DateTimeOffset.FromUnixTimeSeconds(file.Date).LocalDateTime;
            string stamp=date.ToString(date.Year==DateTime.Now.Year ? "M" : "d");
            var caption=Columns(12,Star,GridLength.Auto);
            caption.Children.Add(name);
            Add(caption,Muted(stamp),1);
            return caption;
        }

        private static Grid MeasureRow(string label,string amount)
        {
            var row=Columns(12,Star,GridLength.Auto);
            row.Children.Add(Note(T(label)));
            Add(row,Note(amount,true),1);
            return row;
        }

        private static (string Need,string Free) SpaceValues(RestoreDisk disk)
        {
            string need=DriveFile.Bytes(disk.Required), free=DriveFile.Bytes(disk.Available);
            // A small deficit can be invisible after rounding both sizes.
            if (disk.Shortfall>0 && need==free)
                return (T("{0:N0} Б",disk.Required),T("{0:N0} Б",disk.Available));
            return (need,free);
        }

        private static string Availability(RestorePreview plan)
        {
            if(plan.CacheReadPart is {} part) return T("Часть №{0} не читается на диске. Скачаем её повторно.",part);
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
            status.Children.Add(new FontIcon { Style=(Style)Application.Current.Resources[plan.CacheReadPart!=null ? "RestoreWarning" : "RestoreAvailable"] });
            var available=Note(Availability(plan),true);
            AutomationProperties.SetAutomationId(available,"RestoreAvailability");
            AutomationProperties.SetLiveSetting(available,AutomationLiveSetting.Polite);
            Add(status,available,1);
            body.Children.Add(status);
            var totals=new StackPanel { Spacing=8 };
            totals.Children.Add(MeasureRow(resume ? "Осталось скачать" : "Скачать из Telegram",DriveFile.Bytes(plan.TransferBytes)));
            totals.Children.Add(MeasureRow("Размер папки",DriveFile.Bytes(plan.Bytes)));
            body.Children.Add(totals);
            body.Children.Add(DiskDetails(plan));
            host.Content=body;
        }

        private static Grid DiskTable(RestoreSpace space)
        {
            // The review compares required and free space. If both drives are
            // low, show the amount to free on each drive in the same position.
            var table=space.Ready ? Columns(24,Star,GridLength.Auto,GridLength.Auto)
                                  : Columns(24,Star,GridLength.Auto);
            table.RowSpacing=8;
            void Row(params TextBlock[] cells)
            {
                int i=table.RowDefinitions.Count;
                table.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
                for (int col=0;col<cells.Length;col++)
                {
                    if (col>0) cells[col].HorizontalAlignment=HorizontalAlignment.Right;
                    Add(table,cells[col],col,i);
                }
            }
            var header=Muted(T("Диск"));
            AutomationProperties.SetAutomationId(header,"RestoreDriveHeader");
            if (space.Ready) Row(header,Muted(T("Нужно")),Muted(T("Свободно")));
            else Row(header,Muted(T("Не хватает")));
            foreach(var disk in space.Disks)
            {
                string role=T(disk.Role switch { "cache"=>"Кэш","output"=>"Папка",_=>"Кэш и папка" });
                var drive=Note(disk.Disk+"  "+role);
                var (need,free)=SpaceValues(disk);
                if (space.Ready)
                {
                    Row(drive,Note(need,true),Note(free));
                    continue;
                }
                var deficit=Note(DriveFile.Bytes(disk.Shortfall),true);
                deficit.Style=(Style)Application.Current.Resources["RestoreDeficit"];
                AutomationProperties.SetAutomationId(deficit,disk.Role=="cache" ? "RestoreCacheShortfall" : "RestoreFolderShortfall");
                AutomationProperties.SetName(deficit,drive.Text+", "+T("Не хватает {0}",deficit.Text));
                string details=T("Нужно {0}",need)+"\n"+T("Свободно {0}",free);
                AutomationProperties.SetHelpText(deficit,details);
                ToolTipService.SetToolTip(drive,details);
                ToolTipService.SetToolTip(deficit,details);
                Row(drive,deficit);
            }
            return table;
        }

        private static Expander DiskDetails(RestorePreview plan)
        {
            var details=new Expander
            {
                Header=T("Место на дисках"), Content=DiskTable(plan.Space),
                HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch
            };
            AutomationProperties.SetAutomationId(details,"RestoreDisks");
            ToolTipService.SetToolTip(details,T("Временные файлы до {0}",DriveFile.Bytes(plan.TemporaryBytes)));
            return details;
        }

        private void Shortage(RestoreSpace space)
        {
            var low=space.Disks.Where(d=>d.Shortfall>0).ToArray();
            bool two=low.Length==2;
            var title=Columns(10,GridLength.Auto,Star);
            title.Width=two ? 306 : 260;
            title.Children.Add(new FontIcon { Style=(Style)Application.Current.Resources["RestoreWarning"] });
            var warning=Note(two ? T("Мало места на двух дисках") :
                T("Не хватает {0}",DriveFile.Bytes(low[0].Shortfall)),true);
            warning.FontSize=20;
            AutomationProperties.SetAutomationId(warning,"RestoreShortfall");
            AutomationProperties.SetLiveSetting(warning,AutomationLiveSetting.Assertive);
            Add(title,warning,1);
            Dialog.Title=title;
            Dialog.PrimaryButtonText=CheckLabel;
            Dialog.SecondaryButtonText="";
            var body=new StackPanel { Width=title.Width,Spacing=two ? 16 : 10 };
            if (two) body.Children.Add(DiskTable(space));

            // Moving the output cannot free space on a separate cache volume.
            bool cacheOnly=!two && low[0].Role=="cache";
            var location=Columns(10,GridLength.Auto,Star,GridLength.Auto);
            location.Children.Add(new FontIcon { Glyph=cacheOnly?"\uEDA2":"\uE8B7", FontSize=17 });
            if (cacheOnly)
            {
                // Keep the colon with the drive letter in right-to-left text.
                string drive=low[0].Disk+(Dialog.FlowDirection==FlowDirection.RightToLeft ? "\u200E" : "");
                Add(location,Note(T("Кэш на диске {0}",drive)),1);
            }
            else
            {
                Add(location,FolderLabel(),1);
                Add(location,FolderButton("Изменить…","RestoreChangeFolder"),2);
            }
            body.Children.Add(location);
            if (!two)
            {
                var (need,free)=SpaceValues(low[0]);
                body.Children.Add(MeasureRow("Нужно",need));
                body.Children.Add(MeasureRow("Свободно",free));
            }
            host.Content=body;
        }
    }
}
