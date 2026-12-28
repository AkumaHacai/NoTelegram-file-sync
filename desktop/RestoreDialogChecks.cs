using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private sealed partial class RestoreDialog
    {
        internal static void CheckReports(MainWindow owner)
        {
            if(!App.Smoke || !owner._queueShowing || owner._transfers.Jobs.Count!=0)
                throw new InvalidOperationException("Expected an empty offline queue");
            static void Expect(bool condition)
            {
                if(!condition) throw new InvalidDataException("Restore report state or translation");
            }
            const string name="Documents",parent=@"D:\Copies",output=@"D:\Copies\TFS-Restore-1";
            var full=new RestoreReport.Completed(name,output,20,12000000000,0,[],4500000000,false);
            foreach(var report in new[]{full,full with {Skipped=1},full with {Declined=[@"a\b.exe",@"a\c.ps1"]},
                full with {CleanupPending=true}})
            {
                var finished=owner._transfers.Enqueue(0,"Test","restore",job=>
                {
                    RecordRestore(job,report);
                    Expect(owner._queueRows.Single().ShowReport==Visibility.Collapsed);
                    return Task.CompletedTask;
                });
                bool warning=report.Declined.Length>0 || report.CleanupPending;
                Expect(finished.State==(warning ? TransferState.Warning : TransferState.Succeeded));
                var row=owner._queueRows.Single();
                Expect(row.ShowReport==Visibility.Visible && row.SummarySpan==1 && row.ReportLabel==T("Отчёт"));
                Expect(row.ShowCancel==Visibility.Collapsed && row.ReportName.Contains(name));
                var dialog=ReportDialog(owner,report);
                var body=(StackPanel)dialog.Content;
                Expect(dialog.FlowDirection==owner.Manager.FlowDirection && dialog.CloseButtonText==T("Закрыть"));
                Expect(AutomationProperties.GetName(dialog)==T(report.HasSkips ? "Восстановлено с пропусками" : "Восстановлено"));
                var details=body.Children.OfType<Expander>().SingleOrDefault();
                Expect((details!=null)==(report.Declined.Length>0));
                if(details!=null) Expect(!details.IsExpanded && details.Content is ListView {ItemsSource:null});
                var metrics=body.Children.OfType<StackPanel>().Last();
                Expect(metrics.Children.Count==(report.Skipped>0 ? 4 : 3));
                owner._transfers.ClearFinished();
                Expect(owner._queueRows.Count==0);
            }
            var stop=new RestoreReport.Interrupted(name,parent,"network",4,6,new(3,4500000000),[],false);
            var stopped=owner._transfers.Enqueue(0,"Test","restore",job=>
            {
                job.Receipt=stop;
                return Task.FromCanceled(new CancellationToken(true));
            });
            Expect(stopped.State==TransferState.Cancelled && owner._queueRows.Single().ShowReport==Visibility.Visible);
            var network=ReportDialog(owner,stop);
            var pending=(StackPanel)network.Content;
            Expect(AutomationProperties.GetName(network)==T("Telegram не ответил"));
            Expect(pending.Children.OfType<TextBlock>().First().Text==T("Не удалось скачать часть №{0}.",4));
            string resume=T("Для восстановления выберите ту же копию и папку.");
            Expect(pending.Children.OfType<TextBlock>().Last().Text==resume);
            var current=(Grid)pending.Children.OfType<StackPanel>().Single().Children.Single();
            Expect(current.Visibility==Visibility.Visible && AutomationProperties.GetHelpText(current)==DriveFile.Bytes(4500000000));
            Expect(current.Children.OfType<TextBlock>().Last().Text==T("{0} из {1} частей",3,6));
            var prior=stop with { Part=null,Saved=null,LastChecked=3 };
            var historical=(StackPanel)ReportDialog(owner,prior).Content;
            Expect(historical.Children.OfType<TextBlock>().Single().Text==resume);
            var previous=historical.Children.OfType<StackPanel>().Single();
            var toggle=previous.Children.OfType<ToggleButton>().Single();
            var old=previous.Children.OfType<Grid>().Single();
            Expect(AutomationProperties.GetAutomationId(old)=="RestoreLastChecked" &&
                AutomationProperties.GetName(toggle)==T("Последняя проверка") && old.Visibility==Visibility.Collapsed);
            toggle.IsChecked=true;
            Expect(old.Visibility==Visibility.Visible &&
                old.Children.OfType<TextBlock>().Select(t=>t.Text).SequenceEqual([T("В кэше было"),T("{0} из {1} частей",3,6)]));
            toggle.IsChecked=false;
            Expect(old.Visibility==Visibility.Collapsed);
            var routed=(StackPanel)ReportDialog(owner,prior with {Reason="route"}).Content;
            Expect(routed.Children.OfType<TextBlock>().First().Text==T(ProxyProfile.NoRoute));
            var first=(StackPanel)ReportDialog(owner,prior with {LastChecked=null}).Content;
            Expect(!first.Children.OfType<StackPanel>().Any() &&
                first.Children.OfType<TextBlock>().Single().Text==T("Проверьте интернет и настройки прокси."));
            Expect(ErrorMessage(new TemporaryDriveException(ProxyProfile.NoRoute))==T(ProxyProfile.NoRoute));
            Expect(ErrorMessage(new TemporaryDriveException("bad key"))==T("Telegram не ответил. Проверьте сеть и прокси."));
            var lost=(StackPanel)ReportDialog(owner,stop with {Saved=null,Reason="cancel",Part=null}).Content;
            Expect(lost.Children.Count==2 && lost.Children.Last() is TextBlock cancelled && cancelled.Text==T("Отменено"));
            owner._transfers.ClearFinished();
            App.Record($"Restore reports ready {Locale.Codes[Locale.Current]} {owner.PageRoot.RequestedTheme}");
        }

        // Drive the real WinUI buttons. The two pickers and the transport are
        // in memory, so the smoke test never reads the current user's backups.
        internal static async Task ExerciseAsync(MainWindow owner)
        {
            if (!App.Smoke || owner._client!=null) throw new InvalidOperationException("Expected offline restore");
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(7));
            var file=new DriveFile(4,"Документы.tfsbackup",1000,1798300800,true,"saved");
            var cache=new RestoreDisk("cache","C:",10_500_000_000,40_000_000_000,0);
            var output=new RestoreDisk("output","D:",12_000_000_000,10_000_000_000,2_000_000_000);
            var low=new RestorePreview("partsAvailable",new string('a',64),28,output.Required,6,0,
                9_000_000_000,cache.Required,new(0,0),new(false,[cache,output]));
            var ready=low with { Space=new(true,[cache,output with {Available=115_000_000_000,Shortfall=0}]) };
            var resume=ready with { Plan=new string('b',64),Retained=new(2,3_000_000_000),TransferBytes=6_000_000_000 };
            const string first=@"D:\Копии\TFS-Restore-1", second=@"E:\Копии\TFS-Restore-2";
            var folders=new Queue<string?>([first,null,second]);
            var checks=new Queue<RestorePreview>([low,ready,low,resume]);
            var dialog=new RestoreDialog(owner,file,()=>Task.FromResult<string?>(null),
                ()=>Task.FromResult(folders.Dequeue()),(key,path,token)=>
                {
                    if (token.IsCancellationRequested || key.Mode!="saved" || !key.Ready ||
                        path!=(checks.Count==1 ? second : first)) throw new InvalidDataException("Stale restore input");
                    return Task.FromResult(checks.Dequeue());
                });
            static void Expect(bool condition,string action)
            {
                if (!condition) throw new InvalidDataException("Restore dialog: "+action);
            }
            // Only inspect our own layout, not native control templates such
            // as PasswordBox, where masking characters are expected.
            static void CheckSeparators(UIElement item)
            {
                Expect(item is not Microsoft.UI.Xaml.Shapes.Ellipse,"no drawn dot separator");
                if (item is TextBlock text) Expect(!Locale.HasDotSeparator(text.Text),"no text dot separator");
                if (item is Panel panel)
                    foreach(var child in panel.Children) CheckSeparators(child);
                if (item is Expander { Content:UIElement content }) CheckSeparators(content);
            }
            static TextBlock Cell(Grid grid,int row,int column) =>
                grid.Children.OfType<TextBlock>().Single(c=>Grid.GetRow(c)==row && Grid.GetColumn(c)==column);
            static void CheckTable(Grid grid,int disks,params string[] headings)
            {
                Expect(grid.RowDefinitions.Count==disks+1 && grid.ColumnDefinitions.Count==headings.Length,"disk table dimensions");
                for(int col=0;col<headings.Length;col++)
                    Expect(Locale.Known(headings[col]) && Cell(grid,0,col).Text==T(headings[col]),"disk table heading "+col);
            }
            void CheckForm()
            {
                dialog.Dialog.UpdateLayout();
                var location=dialog.form.Children.OfType<ComboBox>().Single();
                var bottom=dialog.folder.TransformToVisual(dialog.form).TransformPoint(new(0,dialog.folder.ActualHeight));
                var top=location.TransformToVisual(dialog.form).TransformPoint(new(0,0));
                Expect(dialog.folder.ActualHeight>0 && location.ActualHeight>0 && bottom.Y<top.Y,"destination before key");
                CheckSeparators(dialog.form);
            }
            static Button? Find(DependencyObject root,string id)
            {
                if (root is Button b && (AutomationProperties.GetAutomationId(b)==id || Equals(b.Content,id))) return b;
                for (int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
                    if (Find(VisualTreeHelper.GetChild(root,i),id) is {} child) return child;
                return null;
            }
            async Task Wait(Func<bool> done)
            {
                while (!done()) await Task.Delay(10,timeout.Token);
            }
            PasswordBox? previousPassword=null;
            async Task Click(string id)
            {
                dialog.Dialog.UpdateLayout();
                var button=Find(dialog.Dialog,id);
                if (button is not { IsEnabled:true } ||
                    FrameworkElementAutomationPeer.CreatePeerForElement(button)?.GetPattern(PatternInterface.Invoke)
                        is not IInvokeProvider action)
                    throw new InvalidDataException("Cannot invoke restore action "+id);
                var delivered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Clicked(object sender,RoutedEventArgs args) => delivered.TrySetResult();
                button.Click+=Clicked;
                try
                {
                    action.Invoke();
                    await delivered.Task.WaitAsync(timeout.Token);
                }
                finally { button.Click-=Clicked; }
                dialog.Dialog.UpdateLayout();
            }
            async Task SetupInput()
            {
                await Wait(()=>dialog.form.IsLoaded);
                CheckForm();
                var location=dialog.form.Children.OfType<ComboBox>().Single();
                var fields=dialog.form.Children.OfType<StackPanel>().Single(p=>p.Children.OfType<PasswordBox>().Any());
                var password=fields.Children.OfType<PasswordBox>().First();
                previousPassword=password;
                password.Password="offline sample";
                location.SelectedIndex=0;
                Expect(password.Password=="" && dialog.Key.Mode=="local" && !dialog.Key.Ready,"clear on key switch");
                location.SelectedIndex=1;
                fields.Children.OfType<PasswordBox>().First().Password="offline sample";
                Expect(!dialog.Dialog.IsPrimaryButtonEnabled,"require destination");
                await Click("RestoreBrowse");
                await Wait(()=>dialog.Dialog.IsPrimaryButtonEnabled);
            }
            var open=dialog.ShowAsync();
            await SetupInput();
            await Click(CheckLabel);
            // WinUI can deliver PasswordChanged after removing the old key
            // control. Reproduce the event after the new check has finished.
            var old=previousPassword!;
            var changed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            old.PasswordChanged+=(_,_)=>changed.TrySetResult();
            old.Password="obsolete fixture";
            await changed.Task.WaitAsync(timeout.Token);
            old.Password="";
            Expect(dialog.Preview==low,"late password event from a detached key input");
            Expect(!open.IsCompleted && dialog.Preview==low && !dialog.Confirming &&
                dialog.Dialog.SecondaryButtonText=="" && dialog.host.Content is StackPanel { Width:260 },"compact shortage");
            var single=(StackPanel)dialog.host.Content;
            CheckSeparators(single);
            Expect(single.Children.OfType<Grid>().SelectMany(g=>g.Children.OfType<TextBlock>()).Select(t=>t.Text)
                .SequenceEqual([@"D:\Копии",T("Нужно"),DriveFile.Bytes(output.Required),T("Свободно"),DriveFile.Bytes(output.Available)]),
                "separate labels and values for a single drive");
            await Click("RestoreChangeFolder");
            Expect(dialog.Preview==low && dialog.Destination==first && checks.Count==3,"cancelled folder picker");
            await Click(CheckLabel);
            Expect(!open.IsCompleted && dialog.Preview==ready && dialog.Dialog.PrimaryButtonText==T("Восстановить"),"explicit confirmation");
            var disks=((StackPanel)dialog.host.Content).Children.OfType<Expander>().Single();
            Expect(!disks.IsExpanded,"disk details start collapsed");
            CheckTable((Grid)disks.Content,2,"Диск","Нужно","Свободно");
            CheckSeparators((StackPanel)dialog.host.Content);
            await Click(T("Назад"));
            Expect(dialog.Preview==null && dialog.Key.Ready && dialog.Destination==first,"back preserves inputs only");
            await Click(CheckLabel);
            await Click("RestoreChangeFolder");
            Expect(!open.IsCompleted && dialog.Preview==resume && dialog.Dialog.PrimaryButtonText==T("Продолжить") &&
                dialog.Destination==second && checks.Count==0,"changed folder rechecked before resuming");
            await Click(T("Продолжить"));
            Expect(await open.WaitAsync(timeout.Token) && dialog.Preview==resume,"confirm exact plan");
            dialog.Key.TakePassword();

            // A failed check must not leave the previous confirmation live.
            int attempt=0, picks=0;
            var cacheOnly=low with { Space=new(false,[
                cache with { Available=cache.Required-1,Shortfall=1 },ready.Space.Disks[1]]) };
            var bothLow=low with { Space=new(false,[
                cache with { Available=7_500_000_000,Shortfall=3_000_000_000 },output]) };
            var shared=new RestoreDisk("both","D:",21_000_000_000,20_000_000_000,1_000_000_000);
            var sharedLow=low with { Space=new(false,[shared]) };
            var sharedReady=ready with { Space=new(true,[shared with {Available=shared.Required,Shortfall=0}]) };
            dialog=new RestoreDialog(owner,file with {KeyMode="local"},()=>Task.FromResult<string?>(@"C:\Test\key.tfskey"),
                ()=>++picks==2 ? throw new IOException() : Task.FromResult<string?>(first), (key,_,_)=>
                {
                    if (key.Mode!="local" || key.Password!="" || key.Path!=@"C:\Test\key.tfskey")
                        throw new InvalidDataException("Local key selection lost");
                    if (++attempt==1)
                    {
                        var missing=new InvalidOperationException("Synthetic failure");
                        missing.Data[typeof(RestoreProblem)]=new RestoreProblem("missing",6,null,null,null,null);
                        throw missing;
                    }
                    return Task.FromResult(attempt switch { 2=>cacheOnly,3=>bothLow,4=>sharedLow,_=>sharedReady });
                });
            open=dialog.ShowAsync();
            await Wait(()=>dialog.form.IsLoaded);
            CheckForm();
            await Click(T("Выбрать ключ .tfskey…"));
            await Click("RestoreBrowse");
            await Click(CheckLabel);
            Expect(dialog.error.Text==T("Часть №{0} не найдена.",6) && dialog.Preview==null &&
                dialog.Dialog.IsPrimaryButtonEnabled,"missing part blocks restore and permits retry");
            await Click(CheckLabel);
            Expect(dialog.Preview==cacheOnly && Find(dialog.Dialog,"RestoreChangeFolder")==null &&
                !dialog.Confirming,"separate cache deficit");
            var amounts=((StackPanel)dialog.host.Content).Children.OfType<Grid>()
                .SelectMany(row=>row.Children.OfType<TextBlock>()).Select(t=>t.Text).ToArray();
            Expect(amounts.Any(s=>s.Contains(cache.Required.ToString("N0"))) &&
                amounts.Any(s=>s.Contains((cache.Required-1).ToString("N0"))),"one byte deficit survives rounding");
            await Click(CheckLabel);
            Expect(dialog.Preview==bothLow && !dialog.Confirming && dialog.Dialog.PrimaryButtonText==CheckLabel &&
                ((Grid)dialog.Dialog.Title).Children.OfType<TextBlock>().Single().Text==T("Мало места на двух дисках"),
                "two insufficient drives require another check");
            var body=(StackPanel)dialog.host.Content;
            CheckSeparators(body);
            var deficits=body.Children.OfType<Grid>().Single(g=>g.RowDefinitions.Count>0);
            CheckTable(deficits,2,"Диск","Не хватает");
            for(int i=0;i<2;i++)
            {
                var disk=bothLow.Space.Disks[i];
                var value=Cell(deficits,i+1,1);
                var help=AutomationProperties.GetHelpText(value);
                Expect(Cell(deficits,i+1,0).Text.Contains(disk.Disk) && value.Text==DriveFile.Bytes(disk.Shortfall) &&
                    help.Contains(DriveFile.Bytes(disk.Required)) && help.Contains(DriveFile.Bytes(disk.Available)),
                    "individual deficit and space details for "+disk.Disk);
            }
            await Click("RestoreChangeFolder");
            Expect(dialog.Destination==null && !dialog.Dialog.IsPrimaryButtonEnabled &&
                dialog.Preview==null && dialog.error.Visibility==Visibility.Visible,"invalid replacement clears stale folder");
            await Click("RestoreBrowse");
            await Click(CheckLabel);
            Expect(dialog.Preview==sharedLow && !dialog.Confirming && Find(dialog.Dialog,"RestoreChangeFolder")!=null &&
                ((Grid)dialog.Dialog.Title).Children.OfType<TextBlock>().Single().Text==T("Не хватает {0}",DriveFile.Bytes(shared.Shortfall)),
                "one combined shortfall on a shared volume");
            await Click(CheckLabel);
            CheckTable((Grid)((StackPanel)dialog.host.Content).Children.OfType<Expander>().Single().Content,1,"Диск","Нужно","Свободно");
            await Click(T("Восстановить"));
            Expect(await open.WaitAsync(timeout.Token) && dialog.Preview==sharedReady && attempt==5,"fresh local restore");

            int outages=2;
            dialog=new RestoreDialog(owner,file,()=>Task.FromResult<string?>(null),()=>Task.FromResult<string?>(first),
                (_,_,_)=>outages-->0 ? throw new TemporaryDriveException("corrupt") : Task.FromResult(resume));
            open=dialog.ShowAsync();
            await SetupInput();
            await Click(CheckLabel);
            Expect(dialog.retryPage && dialog.Dialog.PrimaryButtonText==T("Проверить снова") &&
                dialog.Dialog.CloseButtonText==T("Назад") && dialog.Preview==null && !dialog.Confirming,
                "network failure uses a dedicated retry step");
            await Click(T("Назад"));
            Expect(!open.IsCompleted && dialog.Key.Ready && dialog.Destination==first &&
                dialog.Dialog.CloseButtonText==T("Отмена"),"offline back preserves the key and folder");
            await Click(CheckLabel);
            await Click(T("Проверить снова"));
            Expect(dialog.Preview==resume && dialog.Confirming && dialog.Dialog.CloseButtonText==T("Отмена"),
                "retry uses fresh metadata and requires confirmation");
            await Click(T("Отмена"));
            Expect(!await open.WaitAsync(timeout.Token) && !dialog.Key.Ready,"cancel after retry forgets the password");

            bool cancelled=false;
            dialog=new RestoreDialog(owner,file,()=>Task.FromResult<string?>(null),()=>Task.FromResult<string?>(first),
                async (_,_,token)=>
                {
                    try { await Task.Delay(Timeout.Infinite,token); }
                    catch (OperationCanceledException) { cancelled=true; throw; }
                    return ready;
                });
            open=dialog.ShowAsync();
            await SetupInput();
            await Click(CheckLabel);
            Expect(dialog.busy && !dialog.Dialog.IsPrimaryButtonEnabled,"no double check");
            await Click(T("Отмена"));
            Expect(!await open.WaitAsync(timeout.Token) && cancelled && !dialog.Key.Ready && dialog.Preview==null,
                "cancel in-flight check and clear password");
            App.Record("Offline restore dialog: folder first, no dot separators, labeled disk columns, individual and shared deficits passed");
            App.Record("Offline restore dialog: setup, shortage, retry, back, folder change, missing part, local key, resume and cancellation passed");
        }
    }
}
