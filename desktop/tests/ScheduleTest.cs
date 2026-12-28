using System.Text.Json;
using System.Text.Json.Nodes;
using TfsDesktop;

internal static class ScheduleTest
{
    private static void Check(bool ok,string detail)
    {
        if(!ok) throw new Exception("Schedule: "+detail);
    }

    internal static void Calendar()
    {
        var utc=TimeZoneInfo.Utc;
        var monday=new DateTimeOffset(2026,12,21,9,30,0,TimeSpan.Zero);
        var workdays=new WeeklySchedule(570,31);
        var daily=workdays with {Days=WeeklySchedule.EveryDay};
        var sunday=workdays with {Days=64};
        Check(workdays.Next(monday.AddTicks(-1),utc)==monday,"first slot");
        Check(workdays.Next(monday,utc)==monday.AddDays(1),"no immediate repeat");
        Check(workdays.Next(monday.AddDays(4),utc)==monday.AddDays(7),"skip weekend");
        Check(sunday.Next(monday,utc)==monday.AddDays(6),"Sunday");
        Check(sunday.Next(monday.AddDays(6),utc)==monday.AddDays(13),"weekly wrap");
        Check(daily.Next(monday.AddDays(23).AddMinutes(1),utc)==monday.AddDays(24),"skip backlog");
        Check(new WeeklySchedule(0,127).Next(monday,utc)==monday.AddHours(14.5),"midnight");
        Check(new WeeklySchedule(1439,127).Next(monday,utc)==monday.AddHours(14.5).AddMinutes(-1),"23:59");
        foreach(var bad in new WeeklySchedule[]{new(-1,1),new(1440,1),new(5,0),new(5,128),new(600,-1)})
        {
            Check(!bad.Valid,"invalid masks and times");
            try { bad.Next(monday,utc); throw new Exception("Invalid schedule accepted"); }
            catch(InvalidDataException) {}
        }
        var east=TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows()?"Eastern Standard Time":"America/New_York");
        var gap=new WeeklySchedule(150,127).Next(new(2026,3,8,6,0,0,TimeSpan.Zero),east);
        Check(gap==new DateTimeOffset(2026,3,8,7,0,0,TimeSpan.Zero) && gap.Hour==3,"spring gap");
        var repeated=new WeeklySchedule(90,127);
        var first=repeated.Next(new(2026,11,1,4,0,0,TimeSpan.Zero),east);
        Check(first==new DateTimeOffset(2026,11,1,5,30,0,TimeSpan.Zero),"fall overlap");
        Check(repeated.Next(first,east)==first.AddHours(25),"do not run twice");
        Check(daily.DueAt(monday,east)==monday.AddHours(5),"saved date in another time zone");
        Console.WriteLine("Passed: local daily and weekly times, missed runs, invalid input, time zone and DST transitions.");
    }

#if WINDOWS
    internal static async Task Journals(string root,string storage,string identity,BackupRule original)
    {
        var now=DateTimeOffset.UtcNow;
        var calendar=new WeeklySchedule(1010,21);
        var backup=original.WithSchedule(0,calendar).Next(now)!;
        var wake=backup.DueAt.AddDays(17);
        var claimed=backup.Next(wake)!;
        Check(claimed.DueAt>wake && claimed.DueAt==calendar.Next(wake) && claimed.DueAt>wake.AddHours(-1),
            "one catch-up after sleep and no second claim after clock rollback");
        var retry=backup.Retry(now,["busy.db"])!;
        Check(backup.Recurring && backup.ValidSchedule && backup.DueAt==calendar.Next(now),"scheduled backup");
        Check(retry.DueAt==now.AddMinutes(1) && retry.ValidSchedule,"retry uses elapsed time");
        Check((retry with {Attempts=4}).Retry(now)==backup,"restore calendar after retry limit");
        Check(!(backup with {Hours=1}).ValidSchedule,"no overlapping recurrence kinds");
        Check(!(backup with {Calendar=null}).ValidSchedule && !(backup with {Hours=0}).ValidSchedule,"reject incomplete schedule");
        Check(backup.WithSchedule(24,null).Next(now)==(original with {Hours=24,Due=now.AddDays(1)}),"return to elapsed hours");
        var backups=new WorkJournal<BackupRule>(storage,"schedule-test","backups");
        var raw=new WorkJournal<JsonObject>(storage,"schedule-test","backups");
        var legacy=JsonSerializer.SerializeToNode(original with {Hours=6})!.AsObject();
        legacy.Remove("Calendar");
        await raw.Save([legacy]);
        var previous=(await backups.Read()).Single();
        Check(previous.ValidSchedule && previous.Calendar==null && previous.Next(now)?.Due==now.AddHours(6),"read 0.7.1 journal");
        await backups.Save([backup, original with {Hours=6}]);
        var serialized=(await raw.Read())[0];
        Check(!new[]{0,1,6,12,24,168}.Contains(serialized["Hours"]!.GetValue<int>()),"0.7.1 rejects calendar jobs before dispatch");
        var schedules=await backups.Read();
        Check(schedules[0]==backup && schedules[1].Next(now)?.Due==now.AddHours(6),"preserve existing intervals");
        var target=new Target(-51,"Notes","group");
        var sync=new SyncRule(target,root,identity,new(Masks:"*.bak"),calendar,calendar.Next(now),"new");
        Check(sync.Valid && sync.Matches(target,identity,"new") && sync.Matches(target,identity,"known"),"retained consent");
        Check(!sync.Matches(target,identity,"existing") && !sync.Matches(target,identity,"conflict") &&
            !sync.Matches(target,identity,"shared") && !sync.Matches(target with {Id=-52},identity,"new") &&
            !sync.Matches(target with {Kind="private_channel"},identity,"new") &&
            !sync.Matches(target,"different folder","known"),"reject changed folder or chat");
        Check(!(sync with {Rules=FileRules.Backup}).Valid && !(sync with {ApprovedState="conflict"}).Valid,"invalid sync consent");
        var syncs=new WorkJournal<SyncRule>(storage,"schedule-test","sync-schedules");
        await syncs.Save([sync]);
        var loaded=(await syncs.Read()).Single();
        var resumed=now.AddDays(20);
        Check(loaded==sync && loaded.DueAt<resumed && loaded.Next(resumed).DueAt>resumed,"coalesce missed scans");
        var live=SyncRule.Live(target,root,identity,sync.Rules,"known",false);
        Check(live.Valid && live.OnChange && live.DueAt==null && live.Matches(target,identity,"known"),"live rule is not timed");
        Check(!(sync with {Calendar=null,Due=default}).Valid && !(sync with {OnChange=true}).Valid &&
            !(live with {ReceiveSaved=true}).Valid && !(live with {Due=now}).Valid,"no implicit or mixed live consent");
        await syncs.Save([live]);
        Check((await syncs.Read()).Single()==live,"remember live folder and masks after restart");
        var saved=sync with { Target=new(0,"Saved","saved") };
        var legacySaved=System.Text.Json.JsonSerializer.SerializeToNode(saved)!.AsObject();
        legacySaved.Remove("ReceiveSaved");
        legacySaved.Remove("OnChange");
        Check(System.Text.Json.JsonSerializer.Deserialize<SyncRule>(legacySaved) is {Valid:true,ReceiveSaved:false,OnChange:false},
            "legacy schedules upload only");
        Check(!(sync with {ReceiveSaved=true}).Valid,"groups cannot receive");
        await syncs.Save([saved with {ReceiveSaved=true}]);
        var enabled=(await syncs.Read()).Single();
        Check(enabled.Valid && enabled.Next(resumed).ReceiveSaved,"scheduled receive requires persisted consent");
        Check((await new WorkJournal<SyncRule>(storage,"other-account","sync-schedules").Read()).Length==0,"account separation");
        var damaged=new WorkJournal<JsonElement>(storage,"schedule-test","sync-schedules");
        var badType=JsonSerializer.SerializeToNode(live with {Target=target with {Id=-52}})!.AsObject();
        badType["OnChange"]="true";
        var badCalendar=sync with {Target=target with {Id=-53},Calendar=null};
        var duplicate=live with {Target=target with {Id=-54}};
        await damaged.Save([JsonSerializer.SerializeToElement(live),JsonSerializer.SerializeToElement(badType),
            JsonSerializer.SerializeToElement(badCalendar),JsonSerializer.SerializeToElement(duplicate),
            JsonSerializer.SerializeToElement(duplicate with {ReceiveSaved=true}),JsonSerializer.SerializeToElement(legacySaved),
            JsonSerializer.SerializeToElement<object?>(null)]);
        var recovered=new SyncRuleStore(storage,"schedule-test");
        Check((await recovered.Read()).SequenceEqual([live,saved]) && recovered.Skipped==5,
            "one damaged rule disabled a healthy folder or an ambiguous approval was accepted");
        await recovered.Save([saved]);
        Check((await damaged.Read()).Length==6 && (await recovered.Read()).Single()==saved && recovered.Skipped==5,
            "editing a healthy folder discarded damaged records");
        await recovered.Save([saved,duplicate]);
        var restart=new SyncRuleStore(storage,"schedule-test");
        Check((await restart.Read()).SequenceEqual([saved,duplicate]) && restart.Skipped==3,
            "explicit reconnect must replace both conflicting records");
        await damaged.Save([JsonSerializer.SerializeToElement(duplicate),JsonSerializer.SerializeToElement(duplicate),
            JsonSerializer.SerializeToElement(badCalendar)]);
        Check((await restart.Read()).Length==0 && restart.Skipped==3,"automatic consent from duplicates or missing calendar");
        File.Copy(Path.Combine(storage,"sync-schedules-schedule-test.dpapi"),Path.Combine(storage,"sync-schedules-other-profile.dpapi"));
        try { await new SyncRuleStore(storage,"other-profile").Read(); throw new Exception("cross-profile sync approval"); }
        catch(InvalidDataException) {}
        Console.WriteLine("Passed: isolated malformed and duplicate sync rules, retained approvals and profile binding.");
        await syncs.Save([]);
        Check((await syncs.Read()).Length==0,"stop persists");
        Console.WriteLine("Passed: 0.7.1 compatibility, schedule roundtrip, busy retries, retained filters, chat binding and one catch-up.");
    }
#endif
}
