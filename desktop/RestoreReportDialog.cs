using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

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
            string caption=report switch
            {
                RestoreReport.Interrupted => T("Восстановление прервано"),
                RestoreReport.Completed {HasSkips:true} => T("Восстановлено с пропусками"),
                _ => T("Восстановлено")
            };
            var title=Columns(10,GridLength.Auto,Star);
            title.Width=340;
            title.Children.Add(new FontIcon
            {
                Style=(Style)Application.Current.Resources[complete ? "RestoreAvailable" : "RestoreWarning"],
                FontSize=18
            });
            var heading=Note(caption,true);
            heading.FontSize=20;
            Add(title,heading,1);

            var body=new StackPanel { Width=title.Width,Spacing=14 };
            var cap=new StackPanel { Spacing=3 };
            cap.Children.Add(SingleLine(Note(report.Name,true)));
            var path=PathText(DriveClient.Display(report.Folder,report.Folder.Length));
            path.Opacity=.76;
            cap.Children.Add(path);
            body.Children.Add(cap);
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
                body.Children.Add(Note(StopReason(stop)));
                foreach(var disk in stop.Shortages)
                    Row(DriveClient.Display(disk.Disk),T("Не хватает {0}",DriveFile.Bytes(disk.Shortfall)));
                if(stop.Saved is {} saved)
                {
                    Row("Сохранено частей",T("{0} из {1}",saved.Parts,stop.Parts));
                    Row("В кэше",DriveFile.Bytes(saved.Bytes));
                }
                if(metrics.Children.Count>0) body.Children.Add(metrics);
                if(stop.CleanupPending) body.Children.Add(Muted(T("Не удалось удалить временные файлы восстановления.")));
                if(stop.Saved!=null) body.Children.Add(Muted(T("Чтобы продолжить, выберите эту же копию и папку.")));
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

        private static string StopReason(RestoreReport.Interrupted stop) => stop.Reason switch
        {
            "cancel" => T("Отменено"),
            "space" => T("Недостаточно места на диске."),
            "network" when stop.Part!=null => T("Не удалось скачать часть №{0}.",stop.Part.Value),
            _ when stop.Part!=null => PartError(stop.Reason,stop.Part.Value),
            "network" => T("Не удалось связаться с Telegram."),
            "throttled" => T("Telegram ограничил запросы. Повторите позже."),
            "access" => T("Нет доступа к копии или папке."),
            _ => T("Проверьте копию и папку ещё раз.")
        };
    }
}
