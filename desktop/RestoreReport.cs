namespace TfsDesktop;

// Session-only. Never keep the request, password, key path, plan tokens or a
// raw exception alive after a transfer. The catalog only counts source skips.
internal abstract record RestoreReport(string Name,string Folder)
{
    internal sealed record Completed(string Name,string Folder,long Files,long Bytes,long Skipped,
        string[] Declined,long ReusedBytes,bool CleanupPending) : RestoreReport(Name,Folder)
    {
        // Source exclusions stay in the report, but were never in the backup.
        internal bool HasSkips => Declined.Length>0;
    }

    internal sealed record Interrupted(string Name,string Folder,string Reason,long? Part,long Parts,
        RestoreProgress? Saved,RestoreDisk[] Shortages,bool CleanupPending) : RestoreReport(Name,Folder);

    internal static string CopyName(DriveFile file)
    {
        string label=file.DisplayName;
        return label.EndsWith(".tfsbackup",StringComparison.OrdinalIgnoreCase) && label.Length>10
            ? label[..^10] : label;
    }

    internal static Completed Restored(DriveFile file,string dest,BackupResult result) =>
        new(CopyName(file),dest,result.Files,result.Bytes,result.Skipped,
            result.DeclinedPaths?.Select(p=>DriveClient.Display(p.Replace('/','\\'),p.Length)).ToArray() ?? [],
            result.Reused?.Bytes ?? 0,result.Retained is {Parts:>0});

    internal static Interrupted Stopped(DriveFile file,string dest,RestorePreview plan,Exception error)
    {
        var problem=RestoreProblem.From(error);
        string reason=error switch
        {
            OperationCanceledException => "cancel",
            _ when problem?.RestoreFailure is "missing" or "changed" or "corrupt" or "access"
                or "network" or "throttled" or "space" => problem.RestoreFailure,
            TemporaryDriveException => "network",
            RejectedDriveException {Throttled:true} => "throttled",
            UnauthorizedAccessException or RejectedDriveException => "access",
            _ => "unknown"
        };
        long? part=problem?.Part is >0 && problem.Part<=plan.Parts ? problem.Part : null;
        var saved=problem is {Status:"interrupted",Retry:"sameBackupAndParent",Retained:{Parts:>0,Bytes:>0} progress}
            && progress.Parts<=plan.Parts && progress.Bytes<=plan.TemporaryBytes ? progress : null;
        RestoreDisk[] shortages=reason=="space" && problem?.Space is {Valid:true,Ready:false} space
            ? space.Disks.Where(d=>d.Shortfall>0).ToArray() : [];
        // A staged restore is never published under dest on interruption.
        return new(CopyName(file),Path.GetDirectoryName(dest)!,reason,part,plan.Parts,saved,
            shortages,problem?.CleanupPending==true);
    }
}
