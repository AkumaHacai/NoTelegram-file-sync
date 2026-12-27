using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private sealed partial class RestoreDialog
    {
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
            async Task Click(string id)
            {
                dialog.Dialog.UpdateLayout();
                var button=Find(dialog.Dialog,id);
                if (button is not { IsEnabled:true } ||
                    FrameworkElementAutomationPeer.CreatePeerForElement(button)?.GetPattern(PatternInterface.Invoke)
                        is not IInvokeProvider action)
                    throw new InvalidDataException("Cannot invoke restore action "+id);
                action.Invoke();
                await Task.Delay(15,timeout.Token);
                dialog.Dialog.UpdateLayout();
            }
            async Task SetupInput()
            {
                await Wait(()=>dialog.form.IsLoaded);
                var location=dialog.form.Children.OfType<ComboBox>().Single();
                var fields=(StackPanel)dialog.form.Children[2];
                var password=fields.Children.OfType<PasswordBox>().First();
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
            Expect(!open.IsCompleted && dialog.Preview==low && !dialog.Confirming &&
                dialog.Dialog.SecondaryButtonText=="" && dialog.host.Content is StackPanel { Width:260 },"compact shortage");
            await Click("RestoreChangeFolder");
            Expect(dialog.Preview==low && dialog.Destination==first && checks.Count==3,"cancelled folder picker");
            await Click(CheckLabel);
            Expect(!open.IsCompleted && dialog.Preview==ready && dialog.Dialog.PrimaryButtonText==T("Восстановить"),"explicit confirmation");
            var disks=((StackPanel)dialog.host.Content).Children.OfType<Expander>().Single();
            Expect(!disks.IsExpanded && ((Grid)disks.Content).RowDefinitions.Count==3,"two disks");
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
                    return Task.FromResult(attempt==2 ? cacheOnly : attempt==3 ? low : ready);
                });
            open=dialog.ShowAsync();
            await Wait(()=>dialog.form.IsLoaded);
            await Click(T("Выбрать ключ .tfskey…"));
            await Click("RestoreBrowse");
            await Click(CheckLabel);
            Expect(dialog.error.Text==T("Часть №{0} не найдена.",6) && dialog.Preview==null &&
                dialog.Dialog.IsPrimaryButtonEnabled,"missing part blocks restore and permits retry");
            await Click(CheckLabel);
            Expect(dialog.Preview==cacheOnly && Find(dialog.Dialog,"RestoreChangeFolder")==null &&
                !dialog.Confirming,"separate cache deficit");
            await Click(CheckLabel);
            await Click("RestoreChangeFolder");
            Expect(dialog.Destination==null && !dialog.Dialog.IsPrimaryButtonEnabled &&
                dialog.Preview==null && dialog.error.Visibility==Visibility.Visible,"invalid replacement clears stale folder");
            await Click("RestoreBrowse");
            await Click(CheckLabel);
            await Click(T("Восстановить"));
            Expect(await open.WaitAsync(timeout.Token) && dialog.Preview==ready && attempt==4,"fresh local restore");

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
            App.Record("Offline restore dialog: setup, shortage, retry, back, folder change, missing part, local key, resume and cancellation passed");
        }
    }
}
