using System.Text.Json;

namespace TfsDesktop;

internal sealed partial class DriveClient
{
    private sealed record ShadowPlan(string Token,string Marker,string[] Paths,long Bytes);

    // The Rust worker owns a short-lived workspace under this account's private
    // profile. The UI never supplies an alternative upload directory to the worker.
    internal async Task<SyncResult> SyncShadowAsync(string folder,long chat,bool test,FileRules selection,string[] paths,
        Func<string,string[],long,Task> capture,Action<SyncUpdate> progress)
    {
        if(chat>0 || paths.Length is 0 or >64 || !paths.All(ShadowSnapshot.Candidate)) throw new InvalidDataException();
        var reply=await RequestAsync(new {op="shadowplan",folder=SourceRequest(folder,chat),chat,rules=selection.Wire(false),paths});
        var plan=reply.Deserialize<ShadowPlan>(Json) ?? throw new InvalidDataException();
        string token=plan.Token;
        try
        {
            string marker=CheckedTemporaryPath(plan.Marker,test,"sync-stage-");
            string stage=Path.GetDirectoryName(marker)!;
            if(Path.GetFileName(marker)!=".notfs-stage" || Path.GetFileName(stage)!=token ||
                plan.Paths==null || plan.Paths.Except(paths,StringComparer.Ordinal).Any()) throw new InvalidDataException();
            ShadowSnapshot.ValidateSelection(plan.Paths,plan.Bytes);
            await capture(stage,plan.Paths,plan.Bytes);
            // Capture completes only after the VSS helper has verified deletion.
            return ReadSync(await RequestAsync(new {op="shadowupload",chat,token},progress:progress));
        }
        finally
        {
            await RequestAsync(new {op="shadowrelease",chat,token},cleanup:true);
        }
    }
}
