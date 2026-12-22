using System.Text.Json;
using System.Text.Json.Serialization;

namespace TfsDesktop;

internal enum BusyAction { Ask, Retry, Skip, Wait }

// Each confirmed folder or schedule keeps the exact selection the user approved.
internal sealed record FileRules(bool Scripts=false,bool Programs=false,bool DotNames=false,
    bool Databases=false,bool EnvironmentFiles=false,string Masks="")
{
    internal static readonly FileRules Sync=new();
    internal static readonly FileRules Backup=new(Scripts:true,Databases:true);
    // A compact string keeps value equality for jobs, including across restarts.
    // These paths only belong in account-bound journals, never in global defaults.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? SecretPaths {get;init;}
    internal string[] ApprovedSecrets=>SecretPaths?.Split('\n')??[];
    internal bool RetryPath(string name)=>FileReview.IsSecret(Path.GetFileName(name))?
        ApprovedSecrets.Contains(name,StringComparer.Ordinal):name.Split('/').All(DriveLink.HistoryName);
    internal bool Expanded=>Scripts || Programs || DotNames;
    internal string[] Exclude=>Masks.Split([',','\r','\n'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
        .Select(p=>p.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray();
    internal bool Valid(bool backup)=>(backup || !Databases && !EnvironmentFiles) && Masks is {Length:<=4160} &&
        (SecretPaths==null || FileReview.ValidApprovals(ApprovedSecrets,DotNames)) &&
        Exclude.Length<=32 && Exclude.All(m=>m.Length<=128 && m.IndexOfAny(['<','>',':','"','/','\\','|','?'])<0 && !m.Any(char.IsControl));

    internal object Wire(bool backup)
    {
        if(!Valid(backup)) throw new InvalidDataException("Проверьте правила выбора файлов.");
        // In older configurations this switch allowed every .env file. Never
        // forward it to a new scan, including from an existing schedule.
        return new { Scripts,Programs,DotNames,Databases,EnvironmentFiles=false,Exclude,ApprovedSecrets };
    }
}

internal sealed record FileAutomation(int SyncMinutes=1,BusyAction Busy=BusyAction.Ask,bool LiveSqlite=false,int WaitMinutes=0)
{
    public bool OfferSnapshots {get;init;}
    public string? SavedCatalogProfile {get;init;}
    internal bool CatalogEnabled(string profile,long chat)=>chat!=0 || SavedCatalogProfile==profile;
    internal FileAutomation WithSavedCatalog(string profile,bool enabled)=>this with
    {
        SavedCatalogProfile=enabled ? profile : SavedCatalogProfile==profile ? null : SavedCatalogProfile
    };
    public FileRules SyncRules {get;init;}=FileRules.Sync;
    public FileRules BackupRules {get;init;}=FileRules.Backup;
    private bool Valid=>ValidInterval(SyncMinutes) && ValidInterval(WaitMinutes) && Enum.IsDefined(Busy) &&
        SyncRules?.Valid(false)==true && SyncRules.SecretPaths==null &&
        BackupRules?.Valid(true)==true && BackupRules.SecretPaths==null;
    internal static readonly int[] Intervals=[1,5,15,30,60];
    internal static bool ValidInterval(int minutes)=>minutes==0 || Intervals.Contains(minutes);
    internal static FileAutomation Load(string path)
    {
        try
        {
            var value=JsonSerializer.Deserialize<FileAutomation>(File.ReadAllBytes(path));
            if(value?.Valid==true) return value;
        }
        catch(FileNotFoundException) { return new(); }
        catch(DirectoryNotFoundException) { return new(); }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException) {}
        return new(0);
    }

    internal void Save(string path)
    {
        if(!Valid) throw new InvalidDataException();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        CloudFolder.ReplaceFile(path,JsonSerializer.SerializeToUtf8Bytes(this));
    }
}
