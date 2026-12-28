using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

// Keep the same row for progress updates. ItemsRepeater creates controls only
// for the visible part of the list.
public sealed class TransferRow : INotifyPropertyChanged
{
    internal TransferJob Job { get; }
    internal bool WasActive { get; }
    private TransferState _state;
    private double? _percent;
    private string _detail = "";
    private int _language = -1;
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Title { get; }
    public string Chat { get; }
    public string Detail { get; private set; } = "";
    public void Cancel() => Job.Cancel();
    public string CancelLabel => Locale.T("Отменить передачу «{0}»", Title);
    public string StateLabel => Locale.T(_state switch
    {
        TransferState.Queued => "В очереди",
        TransferState.Running => "Выполняется",
        TransferState.Cancelling => "Отменяется",
        TransferState.Cancelled => "Отменено",
        TransferState.Succeeded => "Готово",
        TransferState.Warning => "Требует внимания",
        TransferState.Failed => "Ошибка",
        _ => ""
    });
    public double Value => _percent ?? 0;
    public string PercentLabel => _percent is double p ? $"{p:0}%" : "";
    public bool Indeterminate => _state == TransferState.Running && _percent == null;
    public Visibility ShowProgress => _state == TransferState.Running ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ShowDetail => Detail.Length > 0 || _percent != null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ErrorMark => _state is TransferState.Failed or TransferState.Warning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ShowCancel => Job.CanCancel ? Visibility.Visible : Visibility.Collapsed;
    private readonly Action<RestoreReport> showReport;
    private bool HasReport => !Job.Active && Job.Receipt!=null;
    public Visibility ShowReport => HasReport ? Visibility.Visible : Visibility.Collapsed;
    public int SummarySpan => HasReport ? 1 : 2;
    public string ReportLabel => Locale.T("Отчёт");
    public string ReportName => Locale.T("Отчёт о восстановлении «{0}»",Job.Receipt?.Name ?? "");
    public void OpenReport()
    {
        if(!Job.Active && Job.Receipt is {} report) showReport(report);
    }

    internal TransferRow(TransferJob job,Action<RestoreReport> showReport)
    {
        Job = job;
        this.showReport=showReport;
        WasActive = job.Active;
        Title = DriveClient.Display(job.Title, 300);
        Chat = DriveClient.Display(job.ChatTitle, 200);
        Refresh();
    }

    internal void Refresh()
    {
        if (_state == Job.State && _detail == Job.Detail && _percent == Job.Percent && _language == Locale.Current) return;
        _state = Job.State;
        _percent = Job.Percent;
        _language = Locale.Current;
        if (_detail != Job.Detail)
        {
            _detail = Job.Detail;
            Detail = string.IsNullOrWhiteSpace(_detail) ? "" : DriveClient.Display(_detail);
        }
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}

public sealed partial class MainWindow
{
    private readonly ObservableCollection<TransferRow> _queueRows = [];
    private bool _queueShowing;
    private int _queueCount = -1, _queueIssues = -1, _queueLanguage = -1;

    private void QueueOpening(object sender, object args)
    {
        var viewport = QueueButton.XamlRoot.Size;
        QueuePanel.Width = Math.Clamp(viewport.Width - 40, 220, 432);
        QueueScroll.MaxHeight = Math.Clamp(viewport.Height * .51, 108, 344);
        _queueShowing = true;
        QueueItems.ItemsSource = _queueRows;
        RenderQueue();
    }

    private void QueueClosed(object sender, object args)
    {
        _queueShowing = false;
        QueueItems.ItemsSource = null;
        _queueRows.Clear();
    }

    private async void QueueHistoryClick(object sender,RoutedEventArgs args)
    {
        QueuePopup.Hide();
        await Run(JobHistoryTitle,async ()=>
        {
            Progress.Visibility=Visibility.Collapsed;
            await ShowJobHistory(null);
        });
    }

    private async void OpenRestoreReport(RestoreReport report)
    {
        QueuePopup.Hide();
        await Run("Отчёт",async ()=>
        {
            Progress.Visibility=Visibility.Collapsed;
            await RestoreDialog.ReportDialog(this,report).ShowAsync();
        });
    }

    private void ShowTransfers(object sender,RoutedEventArgs args) => QueuePopup.ShowAt(QueueButton);

    private void RenderQueue()
    {
        var jobs = _transfers.Jobs;
        int active = jobs.Count(job => job.Active);
        int issues = jobs.Count(job => job.State is TransferState.Failed or TransferState.Warning);
        if (active != _queueCount || issues != _queueIssues || _queueLanguage != Locale.Current)
        {
            _queueCount = active;
            _queueIssues = issues;
            _queueLanguage = Locale.Current;
            QueueCount.Text = active.ToString();
            QueueCount.Visibility=QueueAccent.Visibility=TransferSummary.Visibility=VisibleIf(active>0);
            IdleCount.Visibility=VisibleIf(active==0 && issues==0);
            QueueBadge.Visibility=VisibleIf(active>0 || issues==0);
            QueueAlert.Visibility=VisibleIf(issues>0);
            SyncStatus.MaxWidth=active>0?212:302;
            var label = T("Активные передачи ({0})", active);
            if(issues>0) label+="\n"+T("Требуют внимания ({0})",issues);
            AutomationProperties.SetItemStatus(QueueButton, label);
            ToolTipService.SetToolTip(QueueButton, label);
        }
        var current=jobs.FirstOrDefault(job=>job.State==TransferState.Running) ?? jobs.FirstOrDefault(job=>job.Active);
        TransferProgress.IsIndeterminate=current is {State:TransferState.Running,Percent:null};
        if(current!=null)
        {
            string stage=current.State switch
            {
                TransferState.Cancelling=>T("Отменяется"),
                TransferState.Queued=>T("В очереди"),
                _=>current.Detail.Length>0?current.Detail:T("Выполняется")
            };
            TransferPercent.Text=current.Percent is double p?$"{p:0}%":"";
            TransferPercent.Visibility=VisibleIf(current.Percent!=null);
            TransferContext.Text=DriveClient.Display(current.ChatTitle,80);
            TransferContext.Visibility=VisibleIf(current.Chat!=_destination.Id);
            TransferLabel.Text=DriveClient.Display(stage,100);
            TransferProgress.Value=current.Percent??0;
            var description=string.Join("\n",new[]{TransferContext.Text,DriveClient.Display(current.Title,120),
                TransferPercent.Text,TransferLabel.Text}.Where(value=>value.Length>0));
            AutomationProperties.SetItemStatus(TransferSummary,description);
            ToolTipService.SetToolTip(TransferSummary,description);
        }
        if (!_queueShowing) return;

        QueuePanel.FlowDirection = Manager.FlowDirection;
        QueuePanel.Language = PageRoot.Language;
        QueueHeading.Text = T("Очередь передач");
        AutomationProperties.SetName(QueueHistory,T(JobHistoryTitle));
        ToolTipService.SetToolTip(QueueHistory,T(JobHistoryTitle));
        QueueHistory.IsEnabled=!_busy && _history!=null;
        QueueEmpty.Text = T("Передач пока нет");
        QueueEmpty.Visibility = VisibleIf(jobs.Count == 0);
        QueueScroll.Visibility = VisibleIf(jobs.Count > 0);
        ClearQueueButton.Content = T("Убрать завершённые");
        ClearQueueButton.Visibility = VisibleIf(jobs.Count > active);

        // Active transfers stay in FIFO order. Only rows crossing into history
        // move, so the remaining controls keep their focus and scroll position.
        for (int i = _queueRows.Count - 1; i >= 0; i--)
            if (_queueRows[i].WasActive != _queueRows[i].Job.Active) _queueRows.RemoveAt(i);
        int index = 0;
        void Present(TransferJob job)
        {
            if (index < _queueRows.Count && ReferenceEquals(_queueRows[index].Job, job))
                _queueRows[index].Refresh();
            else
                _queueRows.Insert(index, new TransferRow(job,OpenRestoreReport));
            index++;
        }
        foreach (var job in jobs) if (job.Active) Present(job);
        for (int i = jobs.Count - 1; i >= 0; i--) if (!jobs[i].Active) Present(jobs[i]);
        while (_queueRows.Count > index) _queueRows.RemoveAt(_queueRows.Count - 1);
    }

    private void ClearFinishedTransfers(object sender, RoutedEventArgs args) => _transfers.ClearFinished();
}
