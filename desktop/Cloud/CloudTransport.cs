using System.Text.Json;
namespace TfsDesktop;

internal sealed record CloudDoc(long Id,string Name,long Size,long Date,string Version,long Root,long Parent,string Digest,bool Mine,string? Tree=null)
{
    internal string Series => Tree==null ? $"#{Root}/{Name}" : "/"+Tree;
    internal bool Matches(CloudDoc other) => this==other || Tree==null && this==other with {Tree=null};
    internal bool Valid => ValidRevision && ValidName(Name);
    internal bool ValidRevision => Mine && Id>0 && Root>0 && Date>0 && Date<253402300800
        && (Root==Id && Parent==0 || Root<=Parent && Parent<Id && Digest is {Length:64})
        && Version is {Length:>0 and <=512}
        && (Size>0 || Size==0 && Version.StartsWith("tfsjoin1:",StringComparison.Ordinal) && Name!=DriveFile.DirectoryMarker);

    internal static bool PlainName(string name,bool allowDot=false) =>
        !string.IsNullOrWhiteSpace(name) && name.Length<=255 && name.IndexOfAny(Path.GetInvalidFileNameChars())<0
        && name==name.TrimEnd(' ','.') && (allowDot || !name.StartsWith('.')) && !name.StartsWith("~$",StringComparison.Ordinal);

    internal static bool ValidName(string name) => PlainName(name) && ValidExtension(name);
    internal static bool ValidExtension(string name) => Path.GetExtension(name).ToLowerInvariant() is not (".tfskey" or ".tfswrapped" or ".tfsbackup" or ".tfspart" or ".tfslink" or ".tfsjoin" or ".tfschunk"
            or ".lnk" or ".url" or ".scf" or ".exe" or ".cmd" or ".bat" or ".ps1" or ".dll" or ".com" or ".msi" or ".hta"
            or ".reg" or ".vbs" or ".js" or ".scr" or ".library-ms" or ".search-ms" or ".website" or ".pif" or ".cpl");
}

internal record CloudPage(List<CloudDoc> Files,long? Next);
internal sealed record CloudAddition(string Relative,CloudDoc Doc);
internal sealed record CloudImports(List<CloudAddition> Files,int Conflicts,string[]? Busy=null,SyncIssue[]? Issues=null);
internal interface ICloudStore
{
    Task<CloudImports> Import(string folder,string[] paths,CancellationToken cancel,Action<SyncUpdate> progress);
    Task<CloudPage> List(long? before);
    Task Read(CloudDoc doc,Func<string,Task> consume,CancellationToken cancel,bool fresh=true);
    Task<CloudDoc> Write(CloudDoc doc,Func<string,Task> produce,CancellationToken cancel);
}

internal sealed partial class DriveClient
{
    internal sealed class CloudStore(DriveClient owner,long chat,bool test) : ICloudStore
    {
        public Task<CloudImports> Import(string folder,string[] paths,CancellationToken cancel,Action<SyncUpdate> progress) =>
            owner.Provider(chat,paths.FirstOrDefault()??"",true,cancel,async ()=>
        {
            var result=await owner.RequestAsync(new {op="cloudimport",folder,chat,paths},cancel,progress);
            return result.Deserialize<CloudImports>(Json) ?? throw new InvalidDataException();
        });

        public async Task<CloudPage> List(long? before)
        {
            var result=await owner.RequestAsync(new { op="cloudlist",chat,before });
            return result.Deserialize<CloudPage>(Json) ?? throw new InvalidDataException();
        }

        private string Lease(JsonElement response)
        {
            var raw=response.GetProperty("path").GetString() ?? throw new InvalidDataException();
            return CheckedTemporaryPath(raw,test,"cloud-");
        }

        private static void CheckLease(string path,CloudDoc doc)
        {
            if(Path.GetFileName(path)!=doc.Name || File.GetAttributes(Path.GetDirectoryName(path)!).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException();
        }

        private static CloudDoc Document(JsonElement response)
        {
            var file=response.GetProperty("file").Deserialize<CloudDoc>(Json);
            var hash=response.GetProperty("digest").GetString();
            if(file?.Valid!=true || hash is not {Length:64} || file.Digest!="" && file.Digest!=hash)
                throw new InvalidDataException();
            return file;
        }

        public Task Read(CloudDoc doc,Func<string,Task> consume,CancellationToken cancel,bool fresh=true) =>
            owner.Provider(chat,doc.Name,false,cancel,async ()=>
        {
            var result=await owner.RequestAsync(new {op="cloudget",chat,id=doc.Id,version=doc.Version,fresh},cancel);
            var path=Lease(result);
            try
            {
                CheckLease(path,doc);
                cancel.ThrowIfCancellationRequested();
                if(!doc.Matches(Document(result)) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ||
                    new FileInfo(path).Length!=doc.Size) throw new InvalidDataException();
                TransferJob.Current.Value?.Token.ThrowIfCancellationRequested();
                await consume(path);
                return true;
            }
            finally { await owner.RequestAsync(new {op="cloudrelease",chat,path},cleanup:true); }
        });

        public Task<CloudDoc> Write(CloudDoc doc,Func<string,Task> produce,CancellationToken cancel) =>
            owner.Provider(chat,doc.Name,true,cancel,async ()=>
        {
            var result=await owner.RequestAsync(new {op="cloudstage",chat,id=doc.Id,version=doc.Version},cancel);
            string path=Lease(result);
            try
            {
                CheckLease(path,doc);
                cancel.ThrowIfCancellationRequested();
                await produce(path);
                var sent=Document(await owner.RequestAsync(new {op="cloudput",chat,id=doc.Id,version=doc.Version,path},cancel));
                if(sent.Name!=doc.Name || sent.Root!=doc.Root || sent.Parent!=doc.Id || sent.Size!=new FileInfo(path).Length)
                    throw new InvalidDataException();
                return sent;
            }
            finally { await owner.RequestAsync(new {op="cloudrelease",chat,path},cleanup:true); }
        });
    }
}
