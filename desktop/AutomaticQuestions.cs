using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    // An unsolicited question is not an operation. In particular it must never
    // own Run, the transfer queue or a file handle while waiting for the user.
    private ContentDialog? _question;
    private bool _dismissQuestion;
    private bool OpenDialog => PageRoot.XamlRoot is {} root &&
        VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p=>p.IsOpen && p.Child is ContentDialog);
    private bool Interactive => _windowActive && AppWindow.IsVisible && !_stopping && !_quitting && !_confirming &&
        !_transfers.Blocked &&
        AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };
    private bool CanAsk => Interactive && !_busy && _question==null && !OpenDialog;

    private void DeferQuestion()
    {
        if(_question==null || _dismissQuestion) return;
        _dismissQuestion=true;
        _question.Hide();
    }

    private void QuestionVisibilityChanged()
    {
        if(!Interactive) { DeferQuestion(); return; }
        if(_question!=null) return;
        foreach(var (file,record) in _pendingFiles.Where(p=>NeedsChoice(p.Value)).ToArray())
            _pendingFiles[file]=record with {NextProbe=default};
        DispatcherQueue.TryEnqueue(TryResumeWaits);
    }

    // null means that no choice was made. None means the user dismissed
    // the dialog while it was interactive. Never remember a hidden answer.
    private async Task<ContentDialogResult?> AskInForeground(ContentDialog dialog)
    {
        if(!CanAsk) return null;
        var owner=_client;
        _question=dialog;
        _dismissQuestion=false;
        try
        {
            var answer=await dialog.ShowAsync();
            return _dismissQuestion || !Interactive || _client!=owner ? null : answer;
        }
        finally
        {
            _question=null;
            DispatcherQueue.TryEnqueue(TryResumeWaits);
        }
    }

    private bool _resuming;
    private async void TryResumeWaits()
    {
        if(_resuming || !_explorerReady || _pendingPath!=null || _session==null || _transfers.Active ||
            !(_resumeWaitPrompt || _pendingTrees.Count!=0) || !CanAsk) return;
        _resuming=true;
        try
        {
            var owner=_client;
            if(_pendingTrees.Count!=0) await ResumeRestrictedTrees();
            if(_resumeWaitPrompt && owner==_client && CanAsk) await ResumeWaits();
        }
        catch(Exception ex) { if(!_stopping) Notify(ErrorMessage(ex),InfoBarSeverity.Warning); }
        finally { _resuming=false; RefreshTray(); }
    }
}
