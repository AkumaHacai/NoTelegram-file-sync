using System.Text.Json;

namespace TfsDesktop;

internal enum BusyAction { Ask, Retry, Skip, Wait }

// Each confirmed folder or schedule keeps the exact selection the user approved.
internal sealed record FileRules(bool Scripts=false,bool Programs=false,bool DotNames=false,
    bool Databases=false,bool EnvironmentFiles=false,string Masks="")
{
    internal static readonly FileRules Sync=new();
    internal static readonly FileRules Backup=new(Scripts:true,Databases:true);
    internal bool Expanded=>Scripts || Programs || DotNames;
    internal string[] Exclude=>Masks.Split([',','\r','\n'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
        .Select(p=>p.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray();
    internal bool Valid(bool backup)=>(backup || !Databases && !EnvironmentFiles) && Masks is {Length:<=4160} &&
        Exclude.Length<=32 && Exclude.All(m=>m.Length<=128 && m.IndexOfAny(['<','>',':','"','/','\\','|','?'])<0 && !m.Any(char.IsControl));

    internal object Wire(bool backup)
    {
        if(!Valid(backup)) throw new InvalidDataException("Проверьте правила выбора файлов.");
        return new { Scripts,Programs,DotNames,Databases,EnvironmentFiles,Exclude };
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
        SyncRules?.Valid(false)==true && BackupRules?.Valid(true)==true;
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
