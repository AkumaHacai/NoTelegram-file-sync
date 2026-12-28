namespace TfsDesktop;

public sealed partial class MainWindow
{
    // Retry an unclaimed slot or a missing folder binding without waiting
    // for the next sign-in. Only metadata was requested by the failed probe.
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _recoveryTimer;
    private int _recoveryStep;
    private void PlanRecovery()
    {
        if(_stopping || _session==null || _awaitingDirectory.Count==0 && _waitingForAccess.Count==0)
        {
            _recoveryTimer?.Stop();
            _recoveryStep=0;
            return;
        }
        if(_recoveryTimer==null)
        {
            _recoveryTimer=DispatcherQueue.CreateTimer();
            _recoveryTimer.IsRepeating=false;
            _recoveryTimer.Tick+=async (_,_)=>await RetryAccess();
        }
        if(_recoveryTimer.IsRunning) return;
        _recoveryTimer.Interval=TimeSpan.FromMinutes(_recoveryStep switch {0=>1,1=>5,_=>15});
        _recoveryTimer.Start();
    }

    private async Task RetryAccess()
    {
        if(_stopping || _session==null) return;
        if(_busy || _transfers.Active) { PlanRecovery(); return; }
        _recoveryStep=Math.Min(2,_recoveryStep+1);
        var owner=Client;
        _waitingForAccess.Clear();
        if(_awaitingDirectory.Count!=0) await WarmDirectory(owner);
        if(owner!=_client || _stopping || _session==null) return;
        UpdateScheduleClock();
        if(_scheduleClock!=null) CheckSchedules(_scheduleClock,this);
        PlanRecovery();
    }
}
