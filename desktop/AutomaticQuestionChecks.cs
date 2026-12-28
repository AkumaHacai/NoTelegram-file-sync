using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Media;
using System.Text.Json;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private async Task CheckAutomaticQuestions()
    {
        if(!App.Smoke || _client!=null || _transfers.Active || AppWindow.Presenter is not OverlappedPresenter window)
            throw new InvalidOperationException("Expected an offline window");
        static void Verify(bool value,string label)
        {
            if(!value) throw new InvalidDataException("Automatic question: "+label);
        }
        static async Task Until(Func<bool> done,string label)
        {
            for(int i=0;i<400 && !done();i++) await Task.Delay(15);
            Verify(done(),label);
        }
        var original=(_windowActive,_session,_explorerReady,_automation,_stopping);
        var dir=Directory.CreateTempSubdirectory("NoTFS-questions-");
        var target=new Target(-8705,"Offline files","group");
        // This scenario drives focus explicitly. A late OS activation after
        // Restore(false) must not overwrite those inputs on a shared desktop.
        // Keep real presenter, visibility, dialog and file-lock events in play.
        Activated-=TrackWindowActivation;
        try
        {
            _stopping=false;
            _explorerReady=false;
            _session=new(42,1_990_000_000);
            _automation=new();
            _targets.Add(target);
            _client=new DriveClient(new StringReader(""),TextWriter.Null);
            string root=dir.FullName, path=Path.Combine(root,"locked.txt");
            string id;
            using(var pin=CloudNative.LockRoot(root)) id=CloudNative.RootIdentity(pin);
            var entry=new WaitingFile(target.Id,root,id,"locked.txt",BusyAction.Ask,false,null,0,DateTimeOffset.UtcNow);
            foreach(string stage in new[]{"listing","rules"})
            {
                await Run("Загружаем список документов…",()=>
                {
                    StageWaits([entry,entry]);
                    return Task.FromException(new IOException(stage));
                });
                Verify(_resumeRoots.Count==1 && !Connected(target.Id) && !_busy,stage);
            }
            window.Minimize();
            await Until(()=>window.State==OverlappedPresenterState.Minimized,"minimize");
            _windowActive=true; // stale activation flag from a previous message
            _explorerReady=true;
            TryResumeWaits();
            Verify(!CanAsk && _resumeWaitPrompt && _question==null,"minimized launch");
            _windowActive=false;
            window.Restore(false);
            await Until(()=>window.State!=OverlappedPresenterState.Minimized && AppWindow.IsVisible,"restore");
            _windowActive=false;
            Verify(!CanAsk,"inactive restore");
            _windowActive=true;
            QuestionVisibilityChanged();
            await Until(()=>_question?.IsLoaded==true,"disconnected folder prompts on activation");
            Verify(!_busy && !Connected(target.Id),"no automatic restart");
            // Losing focus before an answer defers the question.
            _windowActive=false;
            QuestionVisibilityChanged();
            await Until(()=>!_resuming,"defer unanswered folder");
            Verify(_resumeWaitPrompt && !Connected(target.Id),"unanswered folder retained");
            _windowActive=true;
            QuestionVisibilityChanged();
            await Until(()=>_question?.IsLoaded==true,"folder returns on activation");
            var prompt=_question!;
            prompt.UpdateLayout();
            static Button? DialogButton(DependencyObject node,string name)
            {
                if(node is Button button && button.Name==name) return button;
                for(int i=0;i<VisualTreeHelper.GetChildrenCount(node);i++)
                    if(DialogButton(VisualTreeHelper.GetChild(node,i),name) is {} result) return result;
                return null;
            }
            static IInvokeProvider InvokeButton(ContentDialog dialog,string name)
            {
                if(DialogButton(dialog,name) is not {IsEnabled:true} control ||
                    FrameworkElementAutomationPeer.CreatePeerForElement(control)?.GetPattern(PatternInterface.Invoke)
                        is not IInvokeProvider click) throw new InvalidDataException("Dialog action unavailable: "+name);
                return click;
            }
            var click=InvokeButton(prompt,"CloseButton");
            bool clicked=false;
            prompt.CloseButtonClick+=(_,_)=>clicked=true;
            // Deliver deactivation before ShowAsync returns, even with motion disabled.
            prompt.Closing+=(_,args)=>{
                var pause=args.GetDeferral();
                DispatcherQueue.TryEnqueue(()=>{
                    _windowActive=false;
                    QuestionVisibilityChanged();
                    pause.Complete();
                });
            };
            click.Invoke();
            await Until(()=>clicked && !_resuming,"explicit cancel followed by deactivation");
            Verify(!_resumeWaitPrompt && !Connected(target.Id),"cancellation retained across focus loss");
            _windowActive=true;
            QuestionVisibilityChanged();
            TryResumeWaits();
            Verify(!_resuming && _question==null && _unmounted.Contains(entry),"no re-prompt or lost waiting file");
            StageWaits([]);
            _folders[target.Id]=root;
            _connections[target.Id]=(id,FileRules.Sync,false);
            var key=new PendingFile(target,root,entry.Name,null,null);
            _pendingFiles[key]=entry with {QuestionPending=true};
            using(var held=new FileStream(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
            {
                Verify(entry.LockedIdentity()!=null,"deny-read identity");
                var ask=AskBusy(key);
                await Until(()=>_question?.IsLoaded==true,"busy question shown");
                var other=Schedule(new(-8706,"Other","group"),"Offline",_=>Task.CompletedTask);
                await Until(()=>!other.Active,"second folder runs during a question");
                Verify(!_busy && other.State==TransferState.Succeeded,"second folder completed");
                // This transition must still dismiss a real dialog through the OS event.
                Verify(!ask.IsCompleted && _question?.IsLoaded==true,"busy question stays open");
                Activated+=TrackWindowActivation;
                try
                {
                    window.Minimize();
                    await Until(()=>window.State==OverlappedPresenterState.Minimized && ask.IsCompleted,
                        "minimize open question");
                }
                finally { Activated-=TrackWindowActivation; }
                await ask;
                Verify(_pendingFiles[key] is {Action:BusyAction.Ask,QuestionPending:true} &&
                    _automation.Busy==BusyAction.Ask && !_busy,"no answer or remembered consent");
                window.Restore(false);
                await Until(()=>window.State!=OverlappedPresenterState.Minimized && AppWindow.IsVisible && !OpenDialog,"restore busy window");
            }
            _windowActive=true;
            await AskBusy(key);
            Verify(_question==null && entry.LockedIdentity()==null,"unlocked before asking");
            using(var old=new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.Delete))
            {
                _windowActive=false;
                QuestionVisibilityChanged();
                _pendingFiles[key]=_pendingFiles[key] with {NextProbe=DateTimeOffset.UtcNow.AddMinutes(1)};
                await AskBusy(key);
                Verify(_question==null && _pendingFiles[key] is {Action:BusyAction.Ask,QuestionPending:true},
                    "inactive restore keeps pending choice");
                _windowActive=true;
                QuestionVisibilityChanged();
                Verify(CanAsk && _pendingFiles[key].NextProbe==default,"reactivation schedules a fresh probe");
                var wait=_pendingFiles[key];
                Verify(wait.SameQuestion(wait.Later(DateTimeOffset.UtcNow)) &&
                    !wait.SameQuestion(wait with {Since=wait.Since.AddTicks(1)}) &&
                    !wait.SameQuestion(wait with {Identity="replaced"}) && !wait.SameQuestion(wait with {Action=BusyAction.Skip}),
                    "only probe scheduling may change while answering");
                var accepted=AskBusy(key);
                await Until(()=>_question?.IsLoaded==true,"probe race question");
                _pendingFiles[key]=wait.Later(DateTimeOffset.UtcNow);
                _question!.Hide();
                await accepted;
                Verify(_pendingFiles[key].Action==BusyAction.Skip && _askingAbout==null,
                    "busy answer survives a concurrent probe");
                _pendingFiles[key]=wait;
                var ask=AskBusy(key);
                await Until(()=>_question?.IsLoaded==true,"second busy question");
                File.Move(path,path+".old");
                using var replacement=new FileStream(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
                _question!.Hide();
                await ask;
                Verify(_pendingFiles[key].Action==BusyAction.Ask,"answer cannot follow replaced file");
            }
            _pendingFiles.Clear();
            _folders.Remove(target.Id);
            _connections.Remove(target.Id);
            var file=new TreeItem(8,10,"setup.ps1",1,1000,"Home/setup.ps1",10,0,new string('a',64),new string('b',64));
            var plan=TreePlan.Build(target.Id,[file]).Single();
            var scope=plan.Scope(Profile);
            var index=Path.Combine(root,scope+".json");
            File.WriteAllText(index,JsonSerializer.Serialize(plan));
            _pendingTrees[scope]=new(index,root,id,null);
            _windowActive=false;
            TryResumeWaits();
            Verify(_pendingTrees.Count==1 && _question==null && !_busy,"hidden restricted tree");
            _windowActive=true;
            QuestionVisibilityChanged();
            await Until(()=>_question?.IsLoaded==true,"restricted tree on activation");
            Verify(_question!.DefaultButton==ContentDialogButton.Close && !_busy,"safe default");
            _windowActive=false;
            QuestionVisibilityChanged();
            await Until(()=>!_resuming,"restricted tree deferred");
            Verify(_pendingTrees.Count==1 && !_trees.ContainsKey(scope),"no implicit approval");
            _windowActive=true;
            QuestionVisibilityChanged();
            await Until(()=>_question?.IsLoaded==true,"return to tree");
            _question!.Hide();
            await Until(()=>!_resuming,"skip restricted files");
            Verify(_pendingTrees.Count==0 && !_trees.ContainsKey(scope),"no repeat on skip");
            TryResumeWaits();
            Verify(!_resuming && _question==null,"one decision per operation");
            // Exercise the same native dialog used by cloud edits, sync and
            // history. Only the result is observed. No upload is scheduled.
            foreach(bool approve in new[]{false,true})
            {
                var resend=ResendDialog(target,"plans/Договор.docx");
                Verify(resend.DefaultButton==ContentDialogButton.Close,"safe resend default");
                var answer=resend.ShowAsync().AsTask();
                await Until(()=>resend.IsLoaded,"resend dialog opened");
                resend.UpdateLayout();
                InvokeButton(resend,approve?"PrimaryButton":"CloseButton").Invoke();
                var choice=await answer.WaitAsync(TimeSpan.FromSeconds(6));
                Verify(choice==(approve?ContentDialogResult.Primary:ContentDialogResult.None),"resend action");
            }
            App.Record("Offline resend dialog: cancel and explicit approval invoked via Windows UI Automation");
        }
        finally
        {
            Activated+=TrackWindowActivation;
            _explorerReady=false;
            DeferQuestion();
            _pendingTrees.Clear();
            StageWaits([]);
            _pendingFiles.Clear();
            _folders.Remove(target.Id);
            _connections.Remove(target.Id);
            _targets.Remove(target);
            _client?.Dispose();
            _client=null;
            _transfers.ClearFinished();
            (_windowActive,_session,_explorerReady,_automation,_stopping)=original;
            Status.IsOpen=false;
            dir.Delete(true);
        }
        App.Record("Offline questions: minimized, inactive, reactivated pending choice, second folder, replaced lock, listing and rules errors, restricted resume and safe skip passed");
    }
}
