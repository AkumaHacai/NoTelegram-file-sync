namespace TfsDesktop;

// The low seven bits are Monday through Sunday. Store the chosen wall time,
// not the elapsed hours between two local dates (which can vary across DST).
internal sealed record WeeklySchedule(int Minute,int Days)
{
    internal const int EveryDay=127;
    internal bool Valid=>Minute is >=0 and <1440 && Days is >0 and <=EveryDay;
    internal bool Includes(DayOfWeek day)=>(Days & (1<<(((int)day+6)%7)))!=0;

    private DateTimeOffset At(DateTime date,TimeZoneInfo zone)
    {
        var local=DateTime.SpecifyKind(date.Date.AddMinutes(Minute),DateTimeKind.Unspecified);
        // A missing wall time runs at the first valid minute. During a repeated
        // hour choose its first occurrence, so one local date has only one slot.
        while(zone.IsInvalidTime(local)) local=local.AddMinutes(1);
        return new(local,zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local));
    }

    internal DateTimeOffset Next(DateTimeOffset after,TimeZoneInfo? zone=null)
    {
        if(!Valid) throw new InvalidDataException();
        zone??=TimeZoneInfo.Local;
        var date=TimeZoneInfo.ConvertTime(after,zone).Date;
        for(int i=0;i<=7;i++,date=date.AddDays(1))
        {
            if(!Includes(date.DayOfWeek)) continue;
            var slot=At(date,zone);
            if(slot>after) return slot;
        }
        throw new InvalidDataException();
    }

    // Due was saved with the original local offset. Keep its calendar date
    // when the user travels or changes the Windows time zone.
    internal DateTimeOffset DueAt(DateTimeOffset due,TimeZoneInfo? zone=null)=>
        At(due.Date,zone??TimeZoneInfo.Local);
}

internal sealed record SyncRule(Target Target,string Source,string Identity,FileRules Rules,
    WeeklySchedule? Calendar,DateTimeOffset Due,string ApprovedState)
{
    public Guid? Revision {get;init;}
    // A missing calendar in an older or damaged record is never consent to
    // automatic uploads. Existing timed connections keep their original slots.
    public bool OnChange {get;init;}
    // History is bounded and may be cleared separately from folder settings.
    public bool MassReviewRequired {get;init;}
    // An approval can reach disk before the next job replaces the old
    // history entry. Only that specific pause was acknowledged.
    public Guid? ReviewedMassEdit {get;init;}
    internal static SyncRule Live(Target target,string source,string identity,FileRules rules,string state,bool receive)=>
        new(target,source,identity,rules,null,default,state){OnChange=true,ReceiveSaved=receive};
    // Older schedules never asked for permission to populate a local folder.
    public bool ReceiveSaved {get;init;}
    internal bool Valid=>Target?.Allowed==true && !string.IsNullOrEmpty(Source) && Path.IsPathFullyQualified(Source) &&
        (!ReceiveSaved || Target.Id==0) && !string.IsNullOrEmpty(Identity) && Rules?.Valid(false)==true &&
        (ApprovedState is "new" or "shared" or "existing" or "known") &&
        (OnChange ? Target.CanWrite && Calendar==null && Due==default : Calendar?.Valid==true && Due!=default && Calendar.Includes(Due.DayOfWeek));
    internal DateTimeOffset? DueAt=>Calendar?.DueAt(Due);
    internal SyncRule Next(DateTimeOffset now)=>this with {Due=(Calendar??throw new InvalidOperationException()).Next(now)};
    internal bool Matches(Target target,string identity,string state)=>
        target.CanWrite && target.SameDestination(Target) && identity==Identity &&
        (state=="known" || state==ApprovedState && (state is "new" or "shared" or "existing"));
}
