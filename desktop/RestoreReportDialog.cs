using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private static void RecordRestore(TransferJob job,RestoreReport.Completed report)
    {
        job.Receipt=report;
        if(report.HasSkips) job.Warning=T("Восстановлено с пропусками");
        else if(report.CleanupPending) job.Warning=T("Не удалось очистить кэш копии.");
    }

    private sealed partial class RestoreDialog
    {
        internal static ContentDialog ReportDialog(MainWindow owner,RestoreReport report)
        {
            bool complete=report is RestoreReport.Completed {HasSkips:false,CleanupPending:false};
            bool offline=report is RestoreReport.Interrupted {Reason:"network"};
            string caption=report switch
            {
                RestoreReport.Interrupted when offline => T("Telegram не ответил"),
                RestoreReport.Interrupted => T("Восстановление прервано"),
                RestoreReport.Completed {HasSkips:true} => T("Восстановлено с пропусками"),
                _ => T("Восстановлено")
            };
            bool compact=offline || report is RestoreReport.Interrupted {LastChecked:>0};
            var title=Columns(10,GridLength.Auto,Star);
            title.Width=compact ? 364 : 340;
            if(offline) title.Children.Add((Viewbox)((DataTemplate)Application.Current.Resources["RestoreOffline"]).LoadContent());
            else title.Children.Add(new FontIcon
            {
                Style=(Style)Application.Current.Resources[complete ? "RestoreAvailable" : "RestoreWarning"],
                FontSize=18
            });
            var heading=Note(caption,true);
            heading.FontSize=20;
            Add(title,heading,1);

            var body=new StackPanel { Width=title.Width,Spacing=14 };
            var name=SingleLine(Note(report.Name,true));
            var path=PathText(DriveClient.Display(report.Folder,report.Folder.Length));
            path.Opacity=.76;
            if(compact)
            {
                var cap=Columns(12,GridLength.Auto,Star,GridLength.Auto);
                cap.Children.Add(new FontIcon{Glyph="\uE8B7",FontSize=17});
                Add(cap,name,1);
                path.MaxWidth=162;
                Add(cap,SingleLine(path),2);
                body.Children.Add(cap);
            }
            else body.Children.Add(new StackPanel { Spacing=3,Children={ name,path } });
            var metrics=new StackPanel { Spacing=8 };
            void Row(string label,string value) => metrics.Children.Add(MeasureRow(label,value));
            if(report is RestoreReport.Completed result)
            {
                Row("Файлов восстановлено",result.Files.ToString());
                Row("Размер",DriveFile.Bytes(result.Bytes));
                if(result.ReusedBytes>0) Row("Из кэша",DriveFile.Bytes(result.ReusedBytes));
                if(result.Skipped>0) Row("Пропущено при создании",result.Skipped.ToString());
                body.Children.Add(metrics);
                if(result.Declined.Length>0)
                {
                    var list=new ListView
                    {
                        SelectionMode=ListViewSelectionMode.None,MaxHeight=152,
                        ItemContainerStyle=(Style)owner.PageRoot.Resources["RecoveryFolderContainer"],
                        ItemTemplate=(DataTemplate)owner.PageRoot.Resources["RestoreReportPath"]
                    };
                    var details=new Expander
                    {
                        Header=T("Не восстановлено ({0})",result.Declined.Length),Content=list,
                        HorizontalContentAlignment=HorizontalAlignment.Stretch,HorizontalAlignment=HorizontalAlignment.Stretch
                    };
                    AutomationProperties.SetAutomationId(details,"RestoreSkippedPaths");
                    details.Expanding+=(_,_)=>list.ItemsSource=result.Declined;
                    details.Collapsed+=(_,_)=>list.ItemsSource=null;
                    body.Children.Add(details);
                }
                if(result.CleanupPending) body.Children.Add(Muted(T("Не удалось очистить кэш копии.")));
            }
            else if(report is RestoreReport.Interrupted stop)
            {
                if(!offline || stop.Part!=null) body.Children.Add(Note(StopReason(stop)));
                else if(stop.Saved==null && stop.LastChecked==null)
                    body.Children.Add(Note(T("Проверьте интернет и настройки прокси.")));
                if(stop.LastChecked!=null || stop.Saved!=null)
                    body.Children.Add(Note(T("Для восстановления выберите ту же копию и папку.")));
                foreach(var disk in stop.Shortages)
                    Row(DriveClient.Display(disk.Disk),T("Не хватает {0}",DriveFile.Bytes(disk.Shortfall)));
                if(stop.Saved is {} saved)
                {
                    var current=MeasureRow("Сохранено в кэше",T("{0} из {1} частей",saved.Parts,stop.Parts));
                    string bytes=DriveFile.Bytes(saved.Bytes);
                    ToolTipService.SetToolTip(current,bytes);
                    AutomationProperties.SetHelpText(current,bytes);
                    metrics.Children.Add(current);
                }
                else if(stop.LastChecked is long count && count>0)
                    body.Children.Add(PreviousCheck(count,stop.Parts));
                if(metrics.Children.Count>0) body.Children.Add(metrics);
                if(stop.CleanupPending) body.Children.Add(Muted(T("Не удалось удалить временные файлы восстановления.")));
            }
            var dialog=new ContentDialog
            {
                XamlRoot=owner.PageRoot.XamlRoot,RequestedTheme=owner.PageRoot.RequestedTheme,
                Language=owner.PageRoot.Language,FlowDirection=owner.Manager.FlowDirection,
                Title=title,Content=body,CloseButtonText=T("Закрыть")
            };
            AutomationProperties.SetAutomationId(dialog,"RestoreReport");
            AutomationProperties.SetName(dialog,caption);
            return dialog;
        }

        // The metadata request failed before NoTFS could inspect the current cache.
        // Keep the old count separate from confirmed progress, including for screen readers.
        private static StackPanel PreviousCheck(long count,long total)
        {
            var row=MeasureRow("В кэше было",T("{0} из {1} частей",count,total));
            row.Visibility=Visibility.Collapsed;
            AutomationProperties.SetAutomationId(row,"RestoreLastChecked");
            var arrow=new FontIcon {Glyph="\uE70D",FontSize=10,Style=(Style)Application.Current.Resources["MutedSymbol"]};
            var label=SecondaryText(T("Последняя проверка"));
            label.VerticalAlignment=VerticalAlignment.Center;
            var clear=new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            var toggle=new ToggleButton
            {
                HorizontalAlignment=HorizontalAlignment.Left,
                Background=clear,BorderBrush=clear,Padding=new Thickness(0,3,6,3),MinHeight=28,
                Content=new StackPanel { Orientation=Orientation.Horizontal,Spacing=8,Children={label,arrow} }
            };
            toggle.Resources["ToggleButtonBackgroundChecked"]=clear;
            toggle.Resources["ToggleButtonBorderBrushChecked"]=clear;
            toggle.Resources["ToggleButtonBackgroundCheckedPointerOver"]=clear;
            toggle.Resources["ToggleButtonBorderBrushCheckedPointerOver"]=clear;
            AutomationProperties.SetName(toggle,label.Text);
            AutomationProperties.SetAutomationId(toggle,"RestoreCheckToggle");
            toggle.Checked+=(_,_)=>{ row.Visibility=Visibility.Visible; arrow.Glyph="\uE70E"; };
            toggle.Unchecked+=(_,_)=>{ row.Visibility=Visibility.Collapsed; arrow.Glyph="\uE70D"; };
            return new StackPanel { Spacing=4,Children={toggle,row} };
        }

        private static string StopReason(RestoreReport.Interrupted stop) => stop.Reason switch
        {
            "cancel" => T("Отменено"),
            "diskRead" => T("Не удалось прочитать часть копии на диске. Проверьте диск и повторите попытку."),
            "space" => T("Недостаточно места на диске."),
            "network" when stop.Part!=null => T("Не удалось скачать часть №{0}.",stop.Part.Value),
            _ when stop.Part!=null => PartError(stop.Reason,stop.Part.Value),
            "route" => T(ProxyProfile.NoRoute),
            "throttled" => T("Telegram ограничил запросы. Повторите позже."),
            "access" => T("Нет доступа к копии или папке."),
            _ => T("Проверьте копию и папку ещё раз.")
        };
    }
}
