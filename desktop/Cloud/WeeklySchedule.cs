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
    WeeklySchedule Calendar,DateTimeOffset Due,string ApprovedState)
{
    public Guid? Revision {get;init;}
    // Older schedules never asked for permission to populate a local folder.
    public bool ReceiveSaved {get;init;}
    internal bool Valid=>Target?.Allowed==true && !string.IsNullOrEmpty(Source) && Path.IsPathFullyQualified(Source) &&
        (!ReceiveSaved || Target.Id==0) && !string.IsNullOrEmpty(Identity) && Rules?.Valid(false)==true && Calendar?.Valid==true &&
        (ApprovedState is "new" or "shared" or "existing" or "known") &&
        Due!=default && Calendar.Includes(Due.DayOfWeek);
    internal DateTimeOffset DueAt=>Calendar.DueAt(Due);
    internal SyncRule Next(DateTimeOffset now)=>this with {Due=Calendar.Next(now)};
    internal bool Matches(Target target,string identity,string state)=>
        target.Allowed && target.Id==Target.Id && target.Kind==Target.Kind && identity==Identity &&
        (state=="known" || state==ApprovedState && (state is "new" or "shared" or "existing"));
}
