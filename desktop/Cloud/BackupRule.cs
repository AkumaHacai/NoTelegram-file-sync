namespace TfsDesktop;

internal sealed record BackupRule(Guid Id,Target Target,string Source,string Identity,string Mode,string Secret,
    string Keys,string KeyIdentity,bool LiveSqlite,DateTimeOffset Due,int Attempts=0,string[]? Waiting=null,
    int Hours=0,bool RetryBusy=true,DatabaseSource? Database=null,bool Verify=false)
{
    public FileRules Rules {get;init;}=FileRules.Backup;
    public Guid? Revision {get;init;}
    public WeeklySchedule? Calendar {get;init;}
    // Older builds ignore unknown JSON fields and treat Hours=0 as a one-off.
    // An unsupported period keeps them from running or rewriting this journal.
    private const int CalendarPeriod=-1;
    internal static readonly int[] Periods=[0,1,6,12,24,168];
    internal BackupRule WithSchedule(int hours,WeeklySchedule? calendar)=>
        this with {Hours=calendar==null ? hours : CalendarPeriod,Calendar=calendar};
    internal bool Recurring=>Hours>0 || Calendar!=null;
    internal bool Covers(Target target,string source,string identity)=>
        Database==null && Recurring && Target.SameDestination(target) && Identity==identity &&
        string.Equals(Path.TrimEndingDirectorySeparator(Source),Path.TrimEndingDirectorySeparator(source),
            StringComparison.OrdinalIgnoreCase);
    internal bool ValidSchedule=>Attempts is >=0 and <=4 && Due!=default &&
        (Calendar==null ? Periods.Contains(Hours) : Hours==CalendarPeriod && Calendar.Valid &&
            (Attempts>0 || Calendar.Includes(Due.DayOfWeek)));
    internal DateTimeOffset DueAt=>Calendar!=null && Attempts==0 ? Calendar.DueAt(Due) : Due;
    internal BackupRule? Next(DateTimeOffset now)=>!Recurring ? null :
        this with {Due=Calendar?.Next(now)??now.AddHours(Hours),Attempts=0,Waiting=null};
    internal static BackupRule Create(Target target,string source,string mode,string secret,string key,bool sqlite,DatabaseSource? database=null)
    {
        if(!target.Allowed || mode is not ("local" or "saved" or "chat")) throw new InvalidDataException();
        var keys=mode=="local" ? Path.GetDirectoryName(key) ?? throw new InvalidDataException() : "";
        if(mode=="local" ? secret!="" || keys=="" : secret.EnumerateRunes().Count() is <12 or >256)
            throw new InvalidDataException();
        return new(Guid.NewGuid(),target,database?.Label??source,database?.Label??Identify(source,source:true),mode,secret,keys,
            mode=="local"?Identify(keys):"",sqlite,DateTimeOffset.UtcNow,Database:database);
    }

    private static string Identify(string path,bool source=false)
    {
        if(source) FolderSafety.RequireSource(path);
        else FolderSafety.Require(path);
        using var root=CloudNative.LockRoot(path);
        return CloudNative.RootIdentity(root);
    }

    internal string NewKey(Guid? resume=null)
    {
        if(!Target.Allowed || (Database?.Label??Identify(Source,source:true))!=Identity) throw new InvalidDataException();
        if(Mode!="local") return "";
        if(Identify(Keys)!=KeyIdentity || CloudNative.IsCloudPath(Keys)) throw new InvalidDataException();
        return Path.Combine(Keys,$"Backup-{resume??Guid.NewGuid():N}.tfskey");
    }

    internal BackupRule? Retry(DateTimeOffset now,string[]? paths=null)
    {
        if(Attempts>=4 || !RetryBusy) return Next(now);
        if(paths!=null && paths.Any(n=>!n.Split('/').All(TreePlan.BackupSegment))) throw new InvalidDataException();
        return this with {Due=now.AddMinutes(1<<Attempts),Attempts=Attempts+1,Waiting=paths};
    }

    internal bool StillLocked()=>Waiting?.Any(name=>
    {
        bool locked=CloudFolder.ProbeBusy(Source,name,false);
        if(!locked && !File.Exists(Path.Combine(Source,name))) throw new FileNotFoundException();
        return locked;
    })==true;

    public override string ToString()=>Source;
}
