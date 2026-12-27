// Run in a separate process before and after the MSI upgrade. Use the installed
// version's own serializers and Windows user protection without loading WinUI.
using System.Reflection;
using System.Text.Json;

if (args is not [("seed" or "check"), var folder, var store, var version, ..] || args.Length>5)
    throw new ArgumentException("Expected seed/check, application folder, empty test profile, version and optional source version.");
var previous = Version.Parse(args.Length==5 ? args[4] : version);
bool seed = args[0] == "seed";
var assembly = Assembly.LoadFrom(Path.Combine(folder, "TfsDesktop.dll"));
Require(assembly.GetName().Version!.ToString(3) == version, "Unexpected installed version");
if (seed && Path.Exists(store)) throw new IOException("Fixture requires a fresh profile");
if (seed) Directory.CreateDirectory(store);
const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
Type Model(string name) => assembly.GetType("TfsDesktop." + name, throwOnError:true)!;
static void Require(bool ok, string error)
{
    if (!ok) throw new InvalidDataException(error);
}
static object Invoke(object target, string method, params object?[] args) =>
    (target as Type ?? target.GetType()).GetMethod(method, Members)!
        .Invoke(target is Type ? null : target, args)!;
static async Task<object> Read(object target, string method)
{
    var task = (Task)Invoke(target, method);
    await task;
    return task.GetType().GetProperty("Result")!.GetValue(task)!;
}
object Create(string name, object value) =>
    JsonSerializer.Deserialize(JsonSerializer.Serialize(value), Model(name))!;

var settings = Path.Combine(store, "file-actions.json");
var automation = Create("FileAutomation", new {SyncMinutes=15, Busy=1, WaitMinutes=5, OfferSnapshots=true});
var route = Create("ProxyProfile", new {Mode="socks5", Server="127.0.0.1", Port=12345, Username="sample", Password="test-only", Secret=""});
var connection = Activator.CreateInstance(Model("ConnectionStore"), store, false)!;
if (seed)
{
    Invoke(automation, "Save", settings);
    await (Task)Invoke(connection, "Save", route);
}
Require(automation.Equals(Invoke(Model("FileAutomation"), "Load", settings)), "File settings changed");
Require(route.Equals(await Read(connection, "Load")), "Connection settings changed");

var scope = (string)Invoke(Model("DriveLink"), "Scope", 42L, false);
var source = Path.Combine(store, "Synthetic");
if (seed) Directory.CreateDirectory(source);
// Read the old profile using its original semantics. A timed 0.7.5 job
// must never silently become an on-save connection during the upgrade.
bool live = previous>=new Version(0,7,6);
object target = live
    ? new {Id=-(1L<<62)-1, Title="General", Kind="group", Forum=true, GroupId=-15L, TopicId=1}
    : new {Id=-15L, Title="Test destination", Kind="group"};
var calendar = new {Minute=570, Days=31};
var due = new DateTimeOffset(2030, 1, 7, 9, 30, 0, TimeSpan.Zero);
var sync = Create("SyncRule", new {
    Target=target, Source=source, Identity="test-folder", Rules=new {Masks="*.tmp"},
    Calendar=live ? null : calendar, Due=live ? default : due, ApprovedState="known",
    OnChange=live, MassReviewRequired=live
});
var backup = Create("BackupRule", new {
    Id=Guid.Parse("12345678-1000-4000-8000-0123456789ab"), Target=target, Source=source,
    Identity="test-folder", Mode="saved", Secret="synthetic test only", Keys="", KeyIdentity="",
    Due=due.AddHours(11), Hours=-1, Calendar=new {Minute=1230, Days=127}, Verify=true
});
async Task VerifyJournal(string journal, object item, string? valid=null)
{
    var type = item.GetType();
    var work = Activator.CreateInstance(Model("WorkJournal`1").MakeGenericType(type), store, scope, journal)!;
    if (seed)
    {
        var entries = Array.CreateInstance(type, 1);
        entries.SetValue(item, 0);
        await (Task)Invoke(work, "Save", entries);
    }
    var loaded = ((Array)await Read(work, "Read")).Cast<object>().Single();
    Require(loaded.Equals(item) && (valid==null || (bool)type.GetProperty(valid, Members)!.GetValue(loaded)!), journal + " changed");
}
await VerifyJournal("sync-schedules",sync,"Valid");
await VerifyJournal("backups",backup,"ValidSchedule");
if(previous>=new Version(0,7,5))
{
    var suffix=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(store)))[..16];
    var restore=Path.Combine(Path.GetTempPath(),"NoTFS-recovery-"+suffix);
    if(seed)
    {
        Require(!Path.Exists(restore),"Recovery fixture must be new");
        Directory.CreateDirectory(restore);
    }
    var destination=Invoke(Model("RecoveryDestination"),"Capture",restore);
    var folderPlan=Create("TreePlan",new {Chat=-15L,Author=42L,Files=Array.Empty<object>()});
    var mountScope=Invoke(destination,"Scope",folderPlan,scope);
    var mount=Activator.CreateInstance(Model("RecoveryMount"),destination,mountScope,"fixture-root")!;
    await VerifyJournal("recovery-mounts",mount);
    if(!seed) Directory.Delete(restore,recursive:false);
    Console.WriteLine($"PASS {version} {args[0]} recovery path and NTFS identity");
}
string mode=live ? "General on-save binding and mass review pause" : "timed sync";
Console.WriteLine($"PASS {version} {args[0]} saved settings, proxy, {mode}, backup schedule and filters");
