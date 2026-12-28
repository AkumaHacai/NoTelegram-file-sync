using System.Text.Json;

namespace TfsDesktop;

internal sealed record RemovalFolders(string[] Roots,bool Pending);
internal sealed record RemovalExample(string Path,int Versions)
{
    internal bool Valid(string root)=>Versions>0 && Path is {Length:>0 and <=1024} &&
        Path.StartsWith(root+"/",StringComparison.Ordinal) && Path.IndexOfAny(['\\',':'])<0 &&
        Path==DriveClient.Display(Path,1024) && !Path.Contains("//",StringComparison.Ordinal) &&
        !Path.Split('/').Any(s=>s is "." or "..");
}
internal sealed record RemovalPlan(long Chat,string Root,string Token,bool Resuming,int Entries,int Versions,long Bytes,int Parts,
    int Retained,RemovalExample[] Examples)
{
    internal static bool SameRoot(string? path,string root)=>path!=null &&
        string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(path)),root,StringComparison.OrdinalIgnoreCase);
    internal bool Matches(Target target,string root)=>target.CanWrite && Chat==target.Id && Root==root &&
        Token is {Length:64} && Token.All(char.IsAsciiHexDigit) &&
        Entries>=0 && Versions>=Entries && (Entries>0 || Resuming && Versions==0) &&
        Bytes>=0 && Parts>=0 && Retained>=0 && (long)Versions+Parts<=int.MaxValue &&
        Examples!=null && Examples.Length==Math.Min(10,Entries) && Examples.All(e=>e!=null && e.Valid(root)) &&
        Examples.DistinctBy(e=>e.Path,StringComparer.Ordinal).Count()==Examples.Length &&
        (Entries==Examples.Length ? Examples.Sum(e=>(long)e.Versions)==Versions :
            Examples.Sum(e=>(long)e.Versions)<=Versions-(Entries-Examples.Length));
}
internal sealed record RemovalResult(int Removed,int Retained);

internal sealed partial class DriveClient
{
    internal async Task<Target[]> ForumTopicsAsync(Target group,bool readOnly=false)
    {
        if(!group.Allowed || !group.Forum) throw new InvalidDataException();
        var reply=await RequestAsync(new {op="forumtopics",chat=group.PhysicalId,read_only=readOnly});
        var topics=reply.GetProperty("topics").Deserialize<Target[]>(Json) ?? throw new InvalidDataException();
        if(topics.Any(t=>t is not {Allowed:true,TopicId:>0} || t.GroupId!=group.PhysicalId) ||
           topics.DistinctBy(t=>t.TopicId).Count()!=topics.Length || topics.DistinctBy(t=>t.Id).Count()!=topics.Length)
            throw new InvalidDataException();
        return topics;
    }

    internal async Task<Target> VerifyTopic(Target selected,bool writing)
    {
        if(selected is not {Allowed:true,TopicId:>0}) throw new InvalidDataException();
        var live=await SelectAsync(selected.Id);
        if(!live.SameDestination(selected)) throw new InvalidDataException();
        if(writing && !live.CanWrite) throw new InvalidOperationException("Тема закрыта или скрыта. Файлы не отправлены.");
        return live;
    }

    internal async Task<Target> CheckWriteTargetAsync(Target selected)
    {
        if(!selected.CanWrite) throw new InvalidDataException();
        var current=await CheckCloudTargetAsync(selected.Id);
        if(!current.SameDestination(selected)) throw new InvalidDataException();
        return current;
    }

    // Check an opaque saved chat or topic id without replacing the open
    // chat, its pagination cursor or the document selection.
    internal async Task<Target> CheckCloudTargetAsync(long chat)
    {
        if(chat>0) throw new InvalidDataException();
        var reply=await RequestAsync(new {op="checktarget",chat});
        var current=reply.Deserialize<Target>(Json);
        if(current is not {CanWrite:true} || current.Id!=chat) throw new InvalidDataException();
        return current;
    }

    internal Task ReconnectFolder(string path,long chat)=>
        RequestAsync(new {op="reconnectfolder",chat,folder=SourceRequest(path,chat)});

    private static bool ValidRemovalRoot(string root)=>root is {Length:>0 and <=255} &&
        root is not ("." or "..") && root.IndexOfAny(['\\','/',':'])<0 && root==Display(root,255) && !string.IsNullOrWhiteSpace(root);

    internal async Task<RemovalFolders> RemovalFoldersAsync(Target target)
    {
        if(!target.CanWrite) throw new InvalidDataException();
        var reply=await RequestAsync(new {op="removefolders",chat=target.Id});
        var result=reply.Deserialize<RemovalFolders>(Json);
        if(result?.Roots==null || result.Pending && result.Roots.Length!=1 ||
            result.Roots.Any(root=>!ValidRemovalRoot(root)) || result.Roots.Distinct(StringComparer.Ordinal).Count()!=result.Roots.Length)
            throw new InvalidDataException();
        return result;
    }

    internal async Task<RemovalPlan> RemovalPreviewAsync(Target target,string root)
    {
        if(!target.CanWrite || !ValidRemovalRoot(root)) throw new InvalidDataException();
        var reply=await RequestAsync(new {op="removeplan",chat=target.Id,root});
        var plan=reply.Deserialize<RemovalPlan>(Json);
        return plan?.Matches(target,root)==true ? plan : throw new InvalidDataException();
    }

    internal async Task<RemovalResult> RemoveConfirmedAsync(Target target,RemovalPlan plan,Action<int,int>? progress=null)
    {
        if(!ValidRemovalRoot(plan.Root) || !plan.Matches(target,plan.Root)) throw new InvalidDataException();
        // The helper always sends progress before its receipt, even without a UI observer.
        progress??=static (_,_)=>{};
        var reply=await RequestAsync(new {op="removecommit",chat=target.Id,root=plan.Root,token=plan.Token},removal:progress);
        var result=reply.Deserialize<RemovalResult>(Json);
        if(result==null || result.Removed<plan.Versions || result.Retained<plan.Retained ||
            (long)result.Removed+result.Retained!=(long)plan.Versions+plan.Parts+plan.Retained)
            throw new InvalidDataException();
        return result;
    }

    internal Task KeepRemainingAsync(Target target,string root)
    {
        if(!target.CanWrite || !ValidRemovalRoot(root)) throw new InvalidDataException();
        return RequestAsync(new {op="removekeep",chat=target.Id,root});
    }
}
