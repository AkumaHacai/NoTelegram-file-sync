using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TfsDesktop;

internal static class DisplayTime
{
    // Use the selected language's calendar (including the Persian new year),
    // after conversion to local time. File names and stored timestamps stay invariant.
    private static bool SameYear(DateTimeOffset date,DateTimeOffset reference)
    {
        var calendar=CultureInfo.CurrentCulture.DateTimeFormat.Calendar;
        return calendar.GetYear(date.LocalDateTime)==calendar.GetYear(reference.LocalDateTime);
    }

    internal static string Date(DateTimeOffset date,DateTimeOffset? reference=null)=>
        date.LocalDateTime.ToString(SameYear(date,reference??DateTimeOffset.Now)?"M":"d");
    internal static string Full(DateTimeOffset date)=>date.LocalDateTime.ToString("g");
    internal static string Clock(DateTimeOffset date)=>date.LocalDateTime.ToString("t");
    internal static string Short(DateTimeOffset date,DateTimeOffset? reference=null)
    {
        var today=reference??DateTimeOffset.Now;
        if(!SameYear(date,today)) return Full(date);
        string separator=CultureInfo.CurrentCulture.TwoLetterISOLanguageName switch {"fa"=>"، ","zh"=>" ",_=>", "};
        return Date(date,today)+separator+Clock(date);
    }
}

internal sealed record Credentials(string Id, string Hash)
{
    internal static Credentials? EnvironmentPair()
    {
        var id = Environment.GetEnvironmentVariable("TFS_API_ID");
        var hash = Environment.GetEnvironmentVariable("TFS_API_HASH");
        return string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(hash) ? null : new(id, hash);
    }

    internal bool ValidId() =>
        int.TryParse(Id, NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id > 0;
    internal bool ValidHash() => Hash.Length == 32 && Hash.All(char.IsAsciiHexDigit);

    internal void Validate()
    {
        if (!ValidId() || !ValidHash())
            throw new InvalidOperationException("Проверьте API ID и API Hash. Нужны числовой ID и 32 шестнадцатеричных символа.");
    }
}

public sealed record DriveFile(long Id, string Name, long Size, long Date, bool Mine = false,
    [property:JsonPropertyName("key_mode")] string KeyMode = "local")
{
    internal const string DirectoryMarker="NoTFS-empty-directory.tfsdir";
    internal const string EmptyDigest="af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262";
    public string? Tree {get;init;}
    [JsonInclude] internal string? Version {get;init;}
    [JsonInclude] internal long Root {get;init;}
    [JsonInclude] internal long Parent {get;init;}
    [JsonInclude] internal string Digest {get;init;}="";
    internal CloudDoc? CatalogDocument => Version==null ? null : new(Id,Name,Size,Date,Version,Root,Parent,Digest,Mine,Tree);
    internal bool HasHistory => CatalogDocument?.ValidRevision==true && DriveLink.HistoryName(Name);
    internal bool Restricted => (Tree ?? Name).Split('/').Any(DriveLink.RequiresConfirmation);
    internal static IEnumerable<DriveFile> Latest(IEnumerable<DriveFile> files)
    {
        var current=new Dictionary<string,long>(StringComparer.Ordinal);
        var hidden=new HashSet<long>();
        foreach(var file in files.Where(f=>f.HasHistory))
        {
            string series=file.CatalogDocument!.Series;
            if(current.TryGetValue(series,out long id)) hidden.Add(Math.Min(id,file.Id));
            current[series]=Math.Max(id,file.Id);
        }
        return files.Where(file=>!hidden.Contains(file.Id));
    }
    [JsonIgnore] public bool Nested => Tree is {} path && path.EndsWith("/"+Name,StringComparison.Ordinal) && path.IndexOf('/')>0;
    [JsonIgnore] public string FolderLabel => Nested ? DisplayPath[..DisplayPath.LastIndexOf('\\')] : "";
    [JsonIgnore] public string DisplayPath => Tree is {} path && path.EndsWith("/"+Name,StringComparison.Ordinal)
        ? DriveClient.Display(path.Replace('/','\\'),1024) : DisplayName;
    [JsonIgnore] public string StatusLabel {get;init;}="";
    [JsonIgnore] public string StatusHint {get;init;}="";
    [JsonIgnore] public string StatusGlyph {get;init;}="\uE753";
    [JsonIgnore] public string StatusDescription=>StatusLabel==StatusHint || StatusHint.Length==0 ?
        StatusLabel : StatusLabel+"\n"+StatusHint;
    [JsonIgnore] public bool VerifiedMatch {get;init;}
    [JsonIgnore] public string? LocalPath {get;init;}
    [JsonIgnore] public bool LocalOnly => Id<0;
    public bool IsBackup => !LocalOnly && Name.EndsWith(".tfsbackup", StringComparison.OrdinalIgnoreCase);
    public bool IsPart => Name.EndsWith(".tfspart", StringComparison.OrdinalIgnoreCase);
    public bool Visible => !(Size==0 && Tree!=null && Name==DirectoryMarker) && !IsPart && Path.GetExtension(Name).ToLowerInvariant() is not (".tfsjoin" or ".tfschunk") && !Name.EndsWith(".tfswrapped", StringComparison.OrdinalIgnoreCase)
        && !Name.EndsWith(".tfskey", StringComparison.OrdinalIgnoreCase)
        && !Name.EndsWith(".tfslink", StringComparison.OrdinalIgnoreCase);
    public string DisplayName
    {
        get
        {
            if (!IsBackup || !Name.StartsWith("Backup-", StringComparison.OrdinalIgnoreCase))
                return DriveClient.Display(Name,300);
            string label = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName switch
            {
                "ru" => "Резервная копия", "fa" => "نسخهٔ پشتیبان", "zh" => "备份", _ => "Backup"
            };
            string id = Path.GetFileNameWithoutExtension(Name)[7..];
            return $"{label} ({DriveClient.Display(id,8)})";
        }
    }
    public override string ToString() => string.Join(", ",new[]{DisplayName,FullDate,SizeLabel}.Where(s=>s.Length>0));
    public string SizeLabel => IsBackup ? "" : Bytes(Size);
    public string DateLabel => Date is >0 and <=253402300799
        ? DisplayTime.Short(DateTimeOffset.FromUnixTimeSeconds(Date)) : "";
    [JsonIgnore] public string FileTooltip => FullDate.Length==0 ? DisplayPath : DisplayPath+"\n"+FullDate;
    [JsonIgnore] public string FullDate => Date is >0 and <=253402300799
        ? DisplayTime.Full(DateTimeOffset.FromUnixTimeSeconds(Date)) : "";

    public static string Bytes(long bytes)
    {
        string[] units = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName switch
        {
            "ru" => ["Б", "КБ", "МБ", "ГБ", "ТБ", "ПБ", "ЭБ"],
            "fa" => ["بایت", "کیلوبایت", "مگابایت", "گیگابایت", "ترابایت", "پتابایت", "اگزابایت"],
            _ => ["B","KB","MB","GB","TB","PB","EB"]
        };
        double value = bytes;
        int unit = 0;
        while (value >= 1000 && unit < units.Length - 1) { value /= 1000; unit++; }
        return $"{value:0.##} {units[unit]}";
    }
}

internal sealed record TelegramProfile(string Name, string Username, string? Avatar);
internal sealed record Session(long Account, long Limit, bool Premium = false, TelegramProfile? Profile = null, bool CleanupPending = false);
internal sealed record BackupExclusion(string Path,bool Directory,string Reason);
internal sealed record BackupPlan(long Files,long Bytes,long Skipped,long Limit,string Token,BackupExclusion[]? Exclusions=null,
    bool Premium=false,long MaxParts=0,long PremiumParts=0,long PremiumLimit=0,string[]? Sqlite=null,long SqliteBytes=0,bool Server=false)
{
    internal int PreSkipped {get;init;}
    internal FileRules Rules {get;init;}=FileRules.Backup;
    internal bool ComparePremium => !Premium && PremiumLimit>Limit && PremiumParts>0 && PremiumParts<MaxParts;
}
internal sealed record BackupProgress(string Stage, long Files, long Bytes, long Parts);
internal sealed record RestoreProgress(long Parts,long Bytes);
internal sealed record RestoreDisk(string Role,string Disk,long Required,long Available,long Shortfall);
internal sealed record RestoreSpace(bool Ready,RestoreDisk[] Disks)
{
    internal bool Valid =>
        Disks is [{Role:"both"}] or [{Role:"cache"},{Role:"output"}] &&
        Disks.All(d=>d is {Disk.Length:>0,Required:>=0,Available:>=0} &&
            d.Shortfall==Math.Max(0,d.Required-d.Available)) &&
        Ready==Disks.All(d=>d.Shortfall==0);
}
internal sealed record RestorePreview(string Status,string Plan,long Files,long Bytes,long Parts,long Skipped,
    long TransferBytes,long TemporaryBytes,RestoreProgress Retained,RestoreSpace Space,
    string[]? Restricted=null,string? Token=null,long? CacheReadPart=null)
{
    internal static bool ValidToken(string? value) => value is {Length:64} && value.All(char.IsAsciiHexDigit);
    internal bool Valid => Status=="partsAvailable" && ValidToken(Plan) &&
        Files>=0 && Bytes>=0 && Parts>=0 && Skipped>=0 && TransferBytes>=0 && TemporaryBytes>=0 &&
        Retained is {Parts:>=0,Bytes:>=0} && (Retained.Parts==0)==(Retained.Bytes==0) &&
        Retained.Parts<=Parts && Retained.Bytes<=TemporaryBytes &&
        (CacheReadPart==null || CacheReadPart>0 && CacheReadPart<=Parts && Retained.Parts<Parts) &&
        (Retained.Parts==Parts)==(TransferBytes==0) && Space is {Valid:true} &&
        (Restricted==null ? Token==null : Restricted.Length>0 && ValidToken(Token) &&
            Restricted.All(p=>!string.IsNullOrEmpty(p) && p.Split('/').All(TreePlan.BackupSegment)));

    internal bool Accepts(BackupResult result,bool allow)
    {
        // The helper can also verify a backup without writing any files.
        // Only a restore receipt matching this check and decision is final.
        string[] declined=allow || Restricted==null ? [] : Restricted;
        return result.Status is "restored" or "restoredWithSkips" &&
            result.Parts==Parts && result.Skipped==Skipped &&
            (result.Reused ?? new RestoreProgress(0,0))==Retained &&
            // The folder is already published. An older helper may not know
            // the size of a part it could not clean up.
            (result.Retained==null || result.Retained is {Parts:>0,Bytes:>=0} left &&
                left.Parts<=Parts && left.Bytes<=TemporaryBytes) &&
            result.Declined==declined.LongLength && (result.DeclinedPaths ?? []).SequenceEqual(declined) &&
            (declined.Length==0 ? result.Files==Files && result.Bytes==Bytes :
                result.Files<=Files && Files-result.Files<=result.Declined && result.Bytes<=Bytes);
    }
}
internal sealed record RestoreProblem(string? RestoreFailure,long? Part,string? Status,RestoreProgress? Retained,
    string? Retry,RestoreSpace? Space,bool CleanupPending=false,string? RestoreStage=null)
{
    internal static RestoreProblem? From(Exception error) => error.Data[typeof(RestoreProblem)] as RestoreProblem;
}
internal sealed record BackupResult(long Files, long Bytes, long Parts, long Skipped, string Catalog, DriveFile? File = null,
    long Stored = 0,long Declined=0,string[]? Busy=null,bool? Verified=null,string? Status=null,
    string[]? DeclinedPaths=null,RestoreProgress? Reused=null,RestoreProgress? Retained=null);
internal sealed record RecentFiles(long Chat, List<DriveFile> Files);
internal sealed record UsedChats(List<Target> Targets, long[] Checked, bool Partial, List<RecentFiles> Recent);
internal sealed record Target(long Id, string Title, string Kind, bool Forum=false, long GroupId=0,
    int TopicId=0, bool Closed=false,string? TopicName=null)
{
    // Only the adapter resolves a local topic key to a Telegram destination.
    // Reject partial descriptors, especially when reloading an old schedule.
    private const long TopicRange=-(1L<<62);
    internal bool Allowed => TopicId>0 ?
        Forum && Kind=="group" && Id<=TopicRange && Id!=long.MinValue &&
            GroupId is <0 and >TopicRange && !string.IsNullOrWhiteSpace(Title) &&
            (TopicName==null || !string.IsNullOrWhiteSpace(TopicName)) :
        TopicId==0 && GroupId==0 && TopicName==null && !Closed &&
            (Id==0 && Kind=="saved" && !Forum ||
             Id is <0 and >TopicRange && (Kind=="group" || Kind=="private_channel" && !Forum) &&
             !string.IsNullOrWhiteSpace(Title));
    internal static bool IsTopicKey(long id)=>id<=TopicRange;
    internal string DisplayName(int limit)=>TopicName!=null ?
        $"{DriveClient.Display(Title,limit/2)} ({DriveClient.Display(TopicName,limit/2)})" : DriveClient.Display(Title,limit);

    internal string TopicFor(Target group)
    {
        if(TopicName!=null) return TopicName;
        // Only old records have a joined title. Strip exactly the known
        // prefix, never split a user's topic name at an arbitrary character.
        var prefix=group.Title+" › ";
        return Title.StartsWith(prefix,StringComparison.Ordinal) ? Title[prefix.Length..] : Title;
    }
    internal bool WholeForum=>Forum && TopicId==0;
    internal bool CanWrite=>Allowed && !WholeForum && !Closed;
    internal long PhysicalId=>TopicId>0?GroupId:Id;
    internal string Identity=>Id==0 ? "" : TopicId==0 ? FormattableString.Invariant($" (ID {Id})") :
        FormattableString.Invariant($" (ID {GroupId} / #{TopicId})");
    internal bool SameDestination(Target other)=>Allowed && other.Allowed && Id==other.Id && Kind==other.Kind &&
        GroupId==other.GroupId && TopicId==other.TopicId && Forum==other.Forum;

    internal static bool ValidTitle(string title) => title.Length is >0 and <=128 &&
        title==title.Trim() && title==DriveClient.Display(title,128) &&
        !title.Any(c=>c is '\u061c' or (>= '\u200b' and <= '\u200d') or '\ufeff');
}
internal sealed record Comparison(List<LocalEntry> Entries,long Skipped,long LastAudit=0)
{
    internal DateTimeOffset? AuditTime => LastAudit is >0 and <=253402300799
        ? DateTimeOffset.FromUnixTimeSeconds(LastAudit).ToLocalTime() : null;
    // Keep the remaining rows from the last full comparison, including the
    // folder-wide skip count. Missing files drop out of the selected subset.
    internal Comparison Refresh(string[] paths,Comparison current)
    {
        var selected=paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if(current.Entries.Any(e=>!selected.Remove(e.Relative))) throw new InvalidDataException();
        selected.UnionWith(paths);
        return new([..Entries.Where(e=>!selected.Contains(e.Relative)),..current.Entries],Skipped,current.LastAudit);
    }
}
internal sealed record LocalEntry(string Relative,long Size,long Date,long Message,string State);
internal sealed record SyncUpdate(string Relative,string Stage);
internal sealed class TemporaryDriveException(string message):InvalidOperationException(message);
internal sealed class MassEditException(string message):InvalidOperationException(message);
internal sealed class RejectedDriveException(string message,bool throttled):InvalidOperationException(message)
{
    internal bool Throttled=>throttled;
}
internal sealed class BackupDeliveryException(string reason,string message):InvalidOperationException(message)
{
    internal string Reason=>reason;
}

internal sealed record BackupCheckpoint(string? State,Func<string,Task> Save)
{
    // Leave room for the rest of the 256 KiB command. Never resume from an
    // empty or truncated receipt that was meant to describe an existing send.
    internal const int MaxBytes=180*1024;
    internal static string Read(JsonElement state)
    {
        bool preparing=state.ValueKind==JsonValueKind.Object && state.TryGetProperty("preparing",out _);
        if(state.ValueKind!=JsonValueKind.Object || !state.TryGetProperty("tag",out var tag) ||
            !Guid.TryParseExact(tag.GetString(),"N",out _) ||
            !state.TryGetProperty("sealed",out var payload) || string.IsNullOrEmpty(payload.GetString()) ||
            !state.TryGetProperty("envelope",out var envelope) ||
            envelope.ValueKind is not (JsonValueKind.String or JsonValueKind.Null) ||
            state.EnumerateObject().Count()!=(preparing ? 4 : 3)) throw new InvalidDataException();
        if(preparing && (envelope.ValueKind!=JsonValueKind.Null ||
            state.GetProperty("preparing") is not {ValueKind:JsonValueKind.String} marker ||
            marker.GetString() is not {Length:64} value || !value.All(Uri.IsHexDigit)))
            throw new InvalidDataException();
        string raw=state.GetRawText();
        if(Encoding.UTF8.GetByteCount(raw)>MaxBytes) throw new InvalidDataException();
        return raw;
    }

    internal static Guid KeyId(string state)
    {
        using var doc=JsonDocument.Parse(state);
        Read(doc.RootElement);
        return Guid.ParseExact(doc.RootElement.GetProperty("tag").GetString()!,"N");
    }

    public override string ToString()=>"Backup checkpoint";
}

internal sealed record ResendChoice([property:JsonPropertyName("relative")]string Relative,
    [property:JsonPropertyName("ticket")]string Ticket)
{
    internal bool Valid=>Relative is {Length:>0 and <=32767} && Ticket is {Length:64} && Ticket.All(char.IsAsciiHexDigit);
}
internal sealed record SyncIssue(string Relative,string Reason,string? Ticket=null)
{
    internal ResendChoice? Choice=>Reason=="pending" && Ticket!=null ? new(Relative,Ticket) : null;
    internal bool Valid=>(Ticket==null || Choice is {Valid:true}) && Relative is {Length:>0 and <=32767} && Reason is "read" or "send" or "pending" or "verify" or "download" or "space" or "missing" or "rules" or "denied" or "databaseType" or "server" or "size" or "path";
}
internal sealed record SyncResult(int Uploaded, int Downloaded, int Conflicts, int Skipped,string[]? Restricted=null,string? Token=null,string[]? Busy=null,SyncIssue[]? Issues=null,string[]? Revisit=null,string[]? Deferred=null,BackupExclusion[]? Exclusions=null,int ExcludedCount=0,bool RetryConnection=false,bool Unconfirmed=false,string? WarningKey=null)
{
    // A one-file retry replaces just that issue. Preserve sibling warnings,
    // busy files and accounting from the completed folder check.
    internal SyncResult WithRetry(SyncIssue issue,SyncResult next)
    {
        if(issue.Choice is not {Valid:true} || Issues?.Contains(issue)!=true || Skipped<1) throw new InvalidDataException();
        var remaining=Issues.Where(i=>i!=issue).Concat(next.Issues??[]).ToArray();
        return this with {
            Uploaded=Uploaded+next.Uploaded,Downloaded=Downloaded+next.Downloaded,
            Skipped=Skipped-1+next.Skipped,Conflicts=Conflicts+next.Conflicts,
            Unconfirmed=next.Unconfirmed || next.Skipped>0 || next.Conflicts>0 || remaining.Any(i=>i.Reason=="pending") || Issues.Length>=64 && Unconfirmed && Skipped>Issues.Length,
            RetryConnection=RetryConnection || next.RetryConnection,Issues=remaining,WarningKey=null,
            Busy=(Busy??[]).Concat(next.Busy??[]).Distinct().ToArray(),
            Deferred=(Deferred??[]).Concat(next.Deferred??[]).Distinct().ToArray(),
            Revisit=(Revisit??[]).Concat(next.Revisit??[]).Distinct().ToArray()};
    }
}
internal sealed record Listing(List<DriveFile> Files, long? Next)
{
    internal static string CountLabel(int shown,int loaded,bool more) =>
        more ? shown==loaded ? "Загружено {0}, есть ещё" : "Показано {0} из {1} загруженных, есть ещё" :
        shown==loaded ? "Всего {0}" : "Показано {0} из {1}";

    // Read a fresh prefix, including the old tail when new messages push it
    // onto the next page. A deleted tail must not trigger a full chat scan.
    internal static async Task<Listing> Reload(Listing first,IReadOnlyList<DriveFile> prior,
        Func<long,Task<Listing>> read,Func<bool> current)
    {
        if(prior.Count==0 || first.Next==null) return first;
        var rows=new List<DriveFile>(first.Files);
        var seen=rows.Select(f=>f.Id).ToHashSet();
        long tail=prior[^1].Id;
        long? next=first.Next;
        while(next is long cursor && current() &&
            (rows.Count<prior.Count || !seen.Contains(tail) && cursor>=tail))
        {
            var page=await read(cursor);
            if(page.Next is long following && following>=cursor) throw new InvalidDataException();
            rows.AddRange(page.Files.Where(f=>seen.Add(f.Id)));
            next=page.Next;
        }
        return new(rows,next);
    }
}

/// Each session has a single reader. Never echo requests, raw protocol lines,
/// standard error, credentials, QR payloads or 2FA input in diagnostics.
internal sealed partial class DriveClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TextReader _reader;
    private readonly TextWriter _writer;
    private readonly Process? _process;
    private bool _disposed;
    private readonly EventWaitHandle? _cancelEvent;

    internal DriveClient(TextReader reader, TextWriter writer,EventWaitHandle? signal=null)
    {
        _cancelEvent=signal;
        _reader = reader;
        _writer = writer;
    }

    internal DriveClient(Process process,EventWaitHandle signal) : this(process.StandardOutput, process.StandardInput,signal)
    {
        _process = process;
        _ = DrainAsync(process.StandardError.BaseStream);
    }

    private static async Task DrainAsync(Stream stderr)
    {
        try { await stderr.CopyToAsync(Stream.Null).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    internal static ProcessStartInfo Options(Credentials pair, bool test)
    {
        pair.Validate();
        var start=TransportOptions(test);
        start.Environment["TFS_API_ID"] = pair.Id;
        start.Environment["TFS_API_HASH"] = pair.Hash;
        return start;
    }

    private static ProcessStartInfo TransportOptions(bool test)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "tfs.exe"))
        {
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("drive");
        if (test) start.ArgumentList.Add("--test");
        start.Environment["TFS_TDJSON"] = Path.Combine(AppContext.BaseDirectory, "tdlib", "tdjson.dll");
        start.Environment.Remove("TFS_API_ID");
        start.Environment.Remove("TFS_API_HASH");
        return start;
    }

    internal static DriveClient Connect(Credentials pair, bool test)=>Start(Options(pair,test));

    private static DriveClient Start(ProcessStartInfo options)
    {
        if (!File.Exists(options.FileName) || !File.Exists(options.Environment["TFS_TDJSON"]))
            throw new InvalidOperationException("Не найдены компоненты NoTFS. Повторите сборку приложения.");
        var name=@"Local\TfsCancel-"+Guid.NewGuid().ToString("N");
        var signal=new EventWaitHandle(false,EventResetMode.ManualReset,name,out var created);
        try
        {
            if(!created) throw new IOException();
            options.Environment["TFS_CANCEL_EVENT"]=name;
            return new DriveClient(Process.Start(options) ?? throw new InvalidOperationException("Не удалось запустить NoTFS."),signal);
        }
        catch { signal.Dispose(); throw; }
    }

    internal static string Display(string? text, int limit = 380)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var cleaned = new string(text.Select(c => char.IsControl(c) || c is (>= '\u202a' and <= '\u202e')
            or (>= '\u2066' and <= '\u2069') or '\u200e' or '\u200f' ? ' ' : c).ToArray());
        return cleaned.Length <= limit ? cleaned : cleaned[..limit] + "…";
    }

    private async Task WriteAsync(object? request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _writer.WriteLineAsync(JsonSerializer.Serialize(request)).ConfigureAwait(false);
        await _writer.FlushAsync().ConfigureAwait(false);
    }

    private async Task<JsonElement> ReadAsync()
    {
        string? line = await _reader.ReadLineAsync().ConfigureAwait(false);
        if (line is null) throw new IOException("Соединение с NoTFS закрыто. Повторите вход.");
        var response = JsonSerializer.Deserialize<JsonElement>(line);
        if (response.TryGetProperty("event", out _)) return response;
        // Keep the existing exception types for queue cancellation, access
        // revocation and retries. The caller can inspect the recovery report.
        T WithRestore<T>(T error) where T:Exception
        {
            if(response.TryGetProperty("restoreFailure",out _) || response.TryGetProperty("retained",out _))
                error.Data[typeof(RestoreProblem)]=response.Deserialize<RestoreProblem>(Json);
            return error;
        }
        if(response.TryGetProperty("cancelled",out var cancelled) && cancelled.ValueKind==JsonValueKind.True)
            throw WithRestore(new OperationCanceledException());
        if (!response.GetProperty("ok").GetBoolean())
        {
            string message=response.TryGetProperty("error",out var error) ? Display(error.GetString()) : "NoTFS не смог выполнить операцию.";
            if(response.TryGetProperty("stop",out var stop) && stop.GetString() is "access" or "throttled")
                throw WithRestore(new RejectedDriveException(message,stop.GetString()=="throttled"));
            if(stop.ValueKind==JsonValueKind.String && stop.GetString()=="massEdit")
                throw new MassEditException(message);
            if(response.TryGetProperty("backupFailure",out var reason) && reason.GetString() is "changed" or "pending" or "storage")
                throw new BackupDeliveryException(reason.GetString()!,message);
            if(response.TryGetProperty("transient",out var temporary) && temporary.ValueKind==JsonValueKind.True)
                throw WithRestore(new TemporaryDriveException(message));
            throw WithRestore(new InvalidOperationException(message));
        }
        return response;
    }

    // The test process has no API credentials or login. Closing the dialog
    // cancels only this child, never the main desktop connection.
    internal static async Task<long> CheckProxyAsync(ProxyProfile route,CancellationToken cancel)
    {
        var wire=route.Wire();
        cancel.ThrowIfCancellationRequested();
        using var probe=Start(TransportOptions(false));
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var registration=deadline.Token.Register(probe.ForceStop);
        try
        {
            var reply=await probe.RequestAsync(new {op="checkproxy",proxy=wire},deadline.Token).ConfigureAwait(false);
            return reply.GetProperty("milliseconds").GetInt64();
        }
        catch(Exception) when(cancel.IsCancellationRequested){throw new OperationCanceledException(cancel);}
        catch {throw new InvalidOperationException(ProxyProfile.Unavailable);}
    }

    internal Task ChangeProxyAsync(ProxyProfile? route,bool verify=false,bool rollback=false)=>
        RequestAsync(new {op="setproxy",proxy=route?.Wire(),verify},cleanup:rollback);

    internal async Task<Session> LoginAsync(Func<byte[], Task> qr, Func<Task<string>> password,ProxyProfile? route=null,bool verify=false)
    {
        await WriteAsync(new { op = "login",proxy=route?.Wire(),verify });
        while (true)
        {
            var response = await ReadAsync();
            if (!response.TryGetProperty("event", out var ev))
            {
                var session = response.Deserialize<Session>(Json);
                return session is { Account: > 0, Limit: > 0 } ? session : throw new InvalidDataException("Нет данных аккаунта.");
            }
            switch (ev.GetString())
            {
                case "transfer": break;
                case "qr":
                    string? png = response.GetProperty("png").GetString();
                    if (png is null or { Length: > 2_000_000 })
                        throw new InvalidDataException("Некорректный QR-код.");
                    await qr(Convert.FromBase64String(png));
                    break;
                case "password":
                    await WriteAsync(new { op = "password", value = await password() });
                    break;
                default:
                    throw new InvalidDataException("Неизвестный шаг входа.");
            }
        }
    }

    // The WinUI thread and Windows Cloud Files callbacks share one TDLib
    // session. Serialize complete commands including multi-event responses.
    private readonly SemaphoreSlim _commands = new(1,1);
    internal Func<long,string,bool,CancellationToken,Task<TransferJob>>? ObserveProvider {get;set;}

    // A provider operation includes validating and delivering the bytes and
    // releasing the lease. A successful pipe reply alone is not completion.
    private async Task<T> Provider<T>(long chat,string name,bool sending,CancellationToken cancel,Func<Task<T>> work)
    {
        if(TransferJob.Current.Value!=null || ObserveProvider==null) return await work().ConfigureAwait(false);
        var job=await ObserveProvider(chat,name,sending,cancel).ConfigureAwait(false);
        TransferJob.Current.Value=job;
        try
        {
            var result=await work().ConfigureAwait(false);
            job.OnOwner(()=>job.Finish(TransferState.Succeeded));
            return result;
        }
        catch(Exception ex)
        {
            job.OnOwner(()=>job.Finish(ex is OperationCanceledException?TransferState.Cancelled:TransferState.Failed,Display(ex.Message)));
            throw;
        }
        finally { TransferJob.Current.Value=null; }
    }

    private async Task<JsonElement> RequestAsync(object request,CancellationToken cancel=default,
        Action<SyncUpdate>? progress=null,Action<BackupProgress>? backup=null,bool cleanup=false,
        BackupCheckpoint? checkpoint=null,TreeItem[]? tree=null,Action<int>? treeProgress=null,Action<int,int>? removal=null)
    {
        var job=cleanup ? null : TransferJob.Current.Value;
        using var linked=job==null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancel,job.Token);
        var token=linked?.Token ?? cancel;
        await _commands.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Cancellation is scoped to the current pipe owner. Always drain the
            // terminal reply before the next request, including after Cancel.
            using var registration=token.CanBeCanceled && _cancelEvent!=null
                ? token.Register(()=>_cancelEvent.Set()) : default;
            token.ThrowIfCancellationRequested();
            await WriteAsync(request).ConfigureAwait(false);
            int sent=0;
            while(true)
            {
                var response=await ReadAsync().ConfigureAwait(false);
                if(!response.TryGetProperty("event",out var ev))
                {
                    if(tree!=null && sent!=tree.Length) throw new InvalidDataException();
                    return response;
                }
                switch(ev.GetString())
                {
                    case "transfer":
                        if(job!=null && response.TryGetProperty("bytes",out var count) && count.TryGetInt64(out long bytes) &&
                            response.TryGetProperty("total",out var size) && size.TryGetInt64(out long total) && total>0 && bytes>=0)
                            job.Report(DriveFile.Bytes(bytes)+" / "+DriveFile.Bytes(total),100d*bytes/total);
                        break;
                    case "removal" when removal!=null:
                        if(response.TryGetProperty("done",out var completed) && completed.TryGetInt32(out int processed) &&
                            response.TryGetProperty("total",out var expected) && expected.TryGetInt32(out int messages) &&
                            processed>0 && processed<=messages) removal(processed,messages);
                        break;
                    case "sync" when progress!=null:
                        progress(response.Deserialize<SyncUpdate>(Json) ?? throw new InvalidDataException());
                        break;
                    case "treeEntry":
                        // A negative reply also drains the child after Cancel, instead
                        // of leaving a line from this job for the next command.
                        if(token.IsCancellationRequested || tree==null || sent>=tree.Length ||
                            !response.TryGetProperty("index",out var index) || !index.TryGetInt32(out int requested) || requested!=sent)
                        {
                            await WriteAsync(null).ConfigureAwait(false);
                            break;
                        }
                        var entry=tree[sent++];
                        await WriteAsync(new {id=entry.Id,tree=entry.Tree,token=entry.Token,digest=entry.Digest,size=entry.Size}).ConfigureAwait(false);
                        break;
                    case "treeProgress" when tree!=null:
                        if(response.TryGetProperty("done",out var done) && done.TryGetInt32(out int files) && files>=0 && files<=sent)
                            treeProgress?.Invoke(files);
                        break;
                    case "backupCheckpoint":
                        // Always reply, including on disk failure. The child cannot
                        // publish until the receipt is durable. Drain its terminal
                        // response before releasing the pipe to another job.
                        bool stored=false;
                        if(checkpoint!=null)
                        {
                            try
                            {
                                await checkpoint.Save(BackupCheckpoint.Read(response.GetProperty("state"))).ConfigureAwait(false);
                                stored=true;
                            }
                            catch { /* The negative reply aborts the backup. */ }
                        }
                        await WriteAsync(new {stored}).ConfigureAwait(false);
                        break;
                    case "backup" when backup!=null:
                        var update=response.Deserialize<BackupProgress>(Json);
                        if(update is not { Stage: "pack" or "upload" or "download" or "restore" or "verify", Files: >= 0, Bytes: >= 0, Parts: >= 0 })
                            throw new InvalidDataException();
                        backup(update);
                        break;
                    default: throw new InvalidDataException();
                }
            }
        }
        finally
        {
            _cancelEvent?.Reset();
            _commands.Release();
        }
    }

    internal async Task<Listing> ListAsync(long? before, long chat = 0, string query = "") =>
        (await RequestAsync(new { op = "list", before, chat, query })).Deserialize<Listing>(Json)
            ?? throw new InvalidDataException("Нет ответа со списком файлов.");

    // Per-session memory only. Recovery groups never become write destinations.
    private Target[]? _readGroups;
    internal bool DirectoryLoaded=>_readGroups!=null;
    private Task<List<Target>>? _directoryRequest;
    internal Task<List<Target>> TargetsAsync(bool refresh=true)
    {
        if(_directoryRequest is {} pending && (!pending.IsCompleted || !refresh && pending.IsCompletedSuccessfully))
            return pending;
        return _directoryRequest=ReadDirectory();
    }

    private async Task<List<Target>> ReadDirectory()
    {
        var reply=await RequestAsync(new {op="targets"}).ConfigureAwait(false);
        var targets=reply.GetProperty("targets").Deserialize<List<Target>>(Json) ?? throw new InvalidDataException();
        if(reply.TryGetProperty("recovery",out var groups))
            _readGroups=ParseGroups(groups);
        return targets.Where(t=>t.Allowed).DistinctBy(t=>t.Id).ToList();
    }
    private static Target[] ParseGroups(JsonElement groups) =>
        (groups.Deserialize<Target[]>(Json) ?? throw new InvalidDataException())
            .Where(t=>t.Id<0 && t.Allowed).DistinctBy(t=>t.Id).ToArray();

    internal async Task<Target[]> RecoveryGroups()
    {
        if(_readGroups!=null) return _readGroups;
        if(_directoryRequest is {IsCompleted:false} pending) await pending.ConfigureAwait(false);
        if(_readGroups!=null) return _readGroups;
        var reply=await RequestAsync(new {op="restoregroups"}).ConfigureAwait(false);
        return _readGroups=ParseGroups(reply.GetProperty("targets"));
    }

    internal async Task<UsedChats> UsedChatsAsync(IEnumerable<long> skip) =>
        (await RequestAsync(new { op = "usedchats", skip })).Deserialize<UsedChats>(Json)
            ?? throw new InvalidDataException();

    internal async Task<DriveFile> LocateAsync(long chat, long id)
    {
        var file=await CheckFileAsync(chat,id);
        return file.Mine ? file : throw new InvalidDataException();
    }

    internal async Task<DriveFile[]> HistoryAsync(long chat,DriveFile file)
    {
        if(chat>0 || !file.HasHistory) throw new InvalidDataException();
        var reply=await RequestAsync(new {op="history",chat,id=file.Id,version=file.Version});
        var versions=reply.GetProperty("files").Deserialize<DriveFile[]>(Json) ?? throw new InvalidDataException();
        long last=long.MaxValue;
        var tree=file.Tree ?? versions.FirstOrDefault(v=>v.Root==file.Root && v.Tree!=null)?.Tree;
        foreach(var item in versions)
        {
            if(!item.HasHistory || item.Id>=last || item.Name!=file.Name ||
                item.Tree!=null && item.Tree!=tree || item.Root!=file.Root && (tree==null || item.Tree!=tree))
                throw new InvalidDataException();
            last=item.Id;
        }
        if(!versions.Any(v=>v.CatalogDocument==file.CatalogDocument))
            throw new InvalidOperationException("Файл изменился или недоступен. Обновите список");
        return versions;
    }

    internal async Task<DriveFile> RestoreVersionAsync(long chat,DriveFile head,DriveFile source,string? folder,bool allowRestricted=false,
        string? resend=null)
    {
        if(chat>0 || !head.HasHistory || !source.HasHistory || !allowRestricted && (source.Restricted || head.Restricted) ||
            resend!=null && !new ResendChoice(head.DisplayPath,resend).Valid ||
            source.Id>=head.Id || source.Name!=head.Name ||
            source.Root!=head.Root && (head.Tree==null || source.Tree!=head.Tree)) throw new InvalidDataException();
        var reply=await RequestAsync(new {op="restoreversion",chat,id=head.Id,version=head.Version,
            source=source.Id,previous=source.Version,folder,allow_restricted=allowRestricted,resend});
        CheckReceipt(reply,head.DisplayPath,resend);
        var sent=reply.GetProperty("file").Deserialize<DriveFile>(Json);
        if(sent?.HasHistory!=true || sent.Root!=head.Root || sent.Parent!=head.Id || sent.Name!=head.Name ||
            sent.Tree!=head.Tree || sent.Size!=source.Size || source.Digest!="" && sent.Digest!=source.Digest)
            throw new InvalidDataException();
        return sent;
    }

    internal async Task<DriveFile> CheckFileAsync(long chat,long id,CancellationToken cancel=default)
    {
        if (chat > 0 || id <= 0) throw new InvalidDataException();
        var file = (await RequestAsync(new { op = "locate", chat, id },cancel)).GetProperty("file").Deserialize<DriveFile>(Json);
        return file is { Visible:true } && file.Id == id ? file : throw new InvalidDataException();
    }

    internal async Task<Target> SelectAsync(long chat)
    {
        if (chat > 0) throw new InvalidDataException();
        var target = (await RequestAsync(new { op = "select", chat })).Deserialize<Target>(Json)
            ?? throw new InvalidDataException();
        if (!target.Allowed || target.Id != chat) throw new InvalidDataException();
        return target;
    }

    internal async Task<Target> CreateChatAsync(string title,bool channel)
    {
        title=title.Trim();
        if(!Target.ValidTitle(title)) throw new InvalidOperationException("Проверьте название чата. Допустимо от 1 до 128 символов.");
        var target=(await RequestAsync(new {op="createchat",title,channel})).Deserialize<Target>(Json);
        if(target?.Allowed!=true || target.Id>=0 || target.Kind!=(channel?"private_channel":"group") || target.Title!=title)
            throw new InvalidDataException();
        if(_directoryRequest is {IsCompletedSuccessfully:true} directory)
            _directoryRequest=Task.FromResult<List<Target>>([..directory.Result.Where(t=>t.Id!=target.Id),target]);
        if(_readGroups!=null) _readGroups=[target,.._readGroups.Where(t=>t.Id!=target.Id)];
        return target;
    }

    // The user's choice is scoped to this client and to the actual directory.
    // Scheduled jobs re-authorize only their own previously approved identity.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Folder,long Chat,SelectionMode Mode),string>
        _applicationSources=new();

    internal void ApproveSource(string folder,string identity,long chat=0,SelectionMode mode=SelectionMode.Sync)
    {
        if(FolderSafety.SourceOnly(folder)) _applicationSources[(folder.ToUpperInvariant(),chat,mode)]=identity;
    }

    private object SourceRequest(string folder,long chat,SelectionMode mode=SelectionMode.Sync,bool receive=false)
    {
        if(!FolderSafety.SourceOnly(folder)) return folder;
        string path=folder.ToUpperInvariant();
        if(receive || !_applicationSources.TryGetValue((path,chat,mode),out var approved) &&
            (mode!=SelectionMode.Compare || !_applicationSources.TryGetValue((path,chat,SelectionMode.Sync),out approved)))
            throw new InvalidOperationException(FolderSafety.ReadOnly);
        using var root=CloudNative.LockRoot(folder);
        if(CloudNative.RootIdentity(root)!=approved)
            throw new InvalidOperationException("Папка была заменена. Подключите её заново.");
        return new {confirmed_read_only=folder};
    }

    internal async Task<string> FolderStatusAsync(string folder,long chat)
    {
        var result=await RequestAsync(new {op="folderstatus",folder=SourceRequest(folder,chat),chat});
        var state=result.GetProperty("state").GetString();
        return state is "new" or "known" or "existing" or "shared" or "conflict" or "removed" ? state : throw new InvalidDataException();
    }

    internal async Task<Comparison> CompareAsync(string folder,long chat,FileRules? selection=null,string[]? paths=null)
    {
        var response=await RequestAsync(new {op="comparefolder",folder=SourceRequest(folder,chat,SelectionMode.Compare),
            chat,paths,rules=(selection??FileRules.Sync).Wire(false)});
        var comparison=response.Deserialize<Comparison>(Json);
        // Reject incomplete replies before replacing the last usable file list.
        if(comparison?.Entries==null || comparison.Skipped<0 || comparison.Entries.Any(e=>
            e==null || string.IsNullOrEmpty(e.Relative) || e.Relative.Contains('\0') || string.IsNullOrEmpty(e.State)))
            throw new InvalidDataException();
        return comparison;
    }

    internal async Task<SyncResult> SyncAsync(string folder,long chat,Action<SyncUpdate>? progress=null,bool repair=false,string? approval=null,string[]? retry=null,FileRules? selection=null,bool receive=false,ResendChoice? resend=null)
    {
        var rules=(selection??FileRules.Sync).Wire(false);
        if(resend!=null && (!resend.Valid || !repair || retry!=null || approval!=null || receive)) throw new InvalidDataException();
        receive=receive && chat==0 && retry==null;
        return ReadSync(await RequestAsync(new {op="sync",folder=SourceRequest(folder,chat,receive:receive),chat,repair,approval,retry,rules,receive,resend},progress:progress ?? (_=>{})));
    }

    private static SyncResult ReadSync(JsonElement response)
    {
        var result=response.Deserialize<SyncResult>(Json) ?? throw new InvalidDataException();
        if(result is {Uploaded:<0} or {Downloaded:<0} or {Conflicts:<0} || result.ExcludedCount<0 || result.ExcludedCount>result.Skipped || result.Exclusions?.Length>200 ||
            result.Exclusions?.Any(e=>e is not {Path.Length:>0,Reason.Length:>0})==true) throw new InvalidDataException();
        if(result.WarningKey is {} key && (key.Length!=64 || !key.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException();
        if(result.Issues is {} issues && (issues.Length>64 || issues.Length>result.Skipped || issues.Any(i=>i is not {Valid:true})))
            throw new InvalidDataException();
        foreach(var list in new[]{result.Revisit,result.Deferred})
            if(list!=null && (list.Length>100_000 || list.Any(p=>string.IsNullOrEmpty(p) || p.Length>32767)))
                throw new InvalidDataException();
        if(result.Busy!=null && (result.Busy.Length>result.Skipped || result.Busy.Any(string.IsNullOrEmpty)))
            throw new InvalidDataException();
        return result;
    }

    internal async Task<BackupPlan> PlanBackupAsync(string folder, long chat,bool liveSqlite=false,FileRules? selection=null)
    {
        if (chat > 0) throw new InvalidDataException();
        selection??=FileRules.Backup;
        var plan = (await RequestAsync(new { op = "backupplan", folder=SourceRequest(folder,chat,SelectionMode.Backup), chat,live_sqlite=liveSqlite,rules=selection.Wire(true) })).Deserialize<BackupPlan>(Json);
        return plan is { Files: >= 0, Bytes: >= 0, Skipped: >= 0, Limit: > 0, Token.Length: 64 }
            && (plan.Bytes==0 ? plan.MaxParts==0 : plan.MaxParts>0 && plan.MaxParts<=plan.Bytes)
            && plan.SqliteBytes>=0 && plan.SqliteBytes<=plan.Bytes
            && (plan.Sqlite is not {Length:>0} || liveSqlite && plan.Sqlite.Length<=plan.Files && plan.Sqlite.All(p=>p is {Length:>0}))
            && (plan.Exclusions==null || plan.Exclusions.Length==plan.Skipped &&
                plan.Exclusions.All(e=>e is {Path.Length:>0,Reason.Length:>0}))
            ? plan with {Rules=selection} : throw new InvalidDataException();
    }

    internal Task<BackupResult> BackupAsync(string folder, string key, long chat, string token, Action<BackupProgress> progress,
        string mode = "local", string password = "",bool liveSqlite=false,bool verify=false,int preSkipped=0,FileRules? selection=null,
        BackupCheckpoint? checkpoint=null) =>
        BackupOperation(KeyRequest(new { op = "backup", folder=SourceRequest(folder,chat,SelectionMode.Backup), key, chat, token,verify,pre_skipped=preSkipped,live_sqlite=liveSqlite,rules=(selection??FileRules.Backup).Wire(true) },key,mode,password), chat, progress,checkpoint);

    internal async Task<RestorePreview> CheckBackupAsync(long id,string key,string dest,long chat,Action<BackupProgress> progress,
        string mode="local",string password="",CancellationToken cancel=default)
    {
        if(chat>0 || id<=0) throw new InvalidDataException();
        var reply=await RequestAsync(KeyRequest(new {op="restorebackup",step="check",id,key,dest,chat},
            key,mode,password),cancel,backup:progress);
        cancel.ThrowIfCancellationRequested();
        return reply.Deserialize<RestorePreview>(Json) is {Valid:true} plan ? plan : throw new InvalidDataException();
    }

    internal async Task<BackupResult> RestoreBackupAsync(long id,string key,string dest,long chat,Action<BackupProgress> progress,
        string mode="local",string password="",Func<string[],Task<bool>>? confirm=null,RestorePreview? preview=null)
    {
        if(chat>0 || id<=0 || preview is not (null or {Valid:true,Space.Ready:true})) throw new InvalidDataException();
        Task<JsonElement> Restore(object? decision,string? plan)
        {
            object request=plan==null ? new { op="restorebackup",id,key,dest,chat,decision } :
                new { op="restorebackup",id,key,dest,chat,decision,step=new { confirm=plan } };
            return RequestAsync(KeyRequest(request,key,mode,password),backup:progress);
        }
        bool approved=preview?.Restricted is {} restricted && confirm!=null && await confirm(restricted);
        object? decision=preview?.Restricted==null ? null : new { token=preview.Token,allow=approved };
        var reply=await Restore(decision,preview?.Plan);
        if(reply.TryGetProperty("restricted",out var list))
        {
            var token=reply.GetProperty("token").GetString();
            string? plan=reply.TryGetProperty("plan",out var fingerprint) ? fingerprint.GetString() : null;
            if(preview!=null || !RestorePreview.ValidToken(token) || plan!=null && !RestorePreview.ValidToken(plan) ||
                list.Deserialize<string[]>() is not {Length:>0} paths)
                throw new InvalidDataException();
            bool allow=confirm!=null && await confirm(paths);
            reply=await Restore(new {token,allow},plan);
        }
        var result=ReadBackupResult(reply);
        if(result.Status=="contentVerified" || preview!=null && !preview.Accepts(result,approved))
            throw new InvalidDataException();
        return result;
    }

    private static object KeyRequest(object command, string key, string mode, string password)
    {
        if (mode == "local" && key.Length != 0 && password.Length == 0) return command;
        if (mode is not ("saved" or "chat") || key.Length != 0 || password.EnumerateRunes().Count() is < 12 or > 256)
            throw new InvalidDataException("Проверьте место хранения ключа.");
        var request = JsonSerializer.SerializeToNode(command)!.AsObject();
        request["key_mode"] = mode;
        request["passphrase"] = password;
        return request;
    }

    private async Task<BackupResult> BackupOperation(object request,long chat,Action<BackupProgress> progress,BackupCheckpoint? checkpoint)
    {
        if(chat>0) throw new InvalidDataException();
        if(checkpoint!=null)
        {
            var command=JsonSerializer.SerializeToNode(request)!.AsObject();
            if(checkpoint.State is {} state) BackupCheckpoint.KeyId(state);
            command["resume"]=System.Text.Json.Nodes.JsonNode.Parse(checkpoint.State??"{}");
            if(Encoding.UTF8.GetByteCount(command.ToJsonString())>=262140) throw new InvalidDataException();
            request=command;
        }
        return ReadBackupResult(await RequestAsync(request,backup:progress,checkpoint:checkpoint));
    }

    private static BackupResult ReadBackupResult(JsonElement reply)
    {
        var result=reply.Deserialize<BackupResult>(Json);
        return result is { Files: >= 0, Bytes: >= 0, Parts: >= 0, Skipped: >= 0, Declined:>=0, Catalog.Length: > 0 }
            && (result.Busy==null || result.Busy.Length<=result.Skipped && result.Busy.All(p=>p is {Length:>0}))
            && (result.DeclinedPaths==null || result.DeclinedPaths.LongLength==result.Declined && result.DeclinedPaths.All(p=>!string.IsNullOrEmpty(p)))
            && (result.Reused==null || result.Reused is {Bytes:>=0,Parts:>=0} && result.Reused.Parts<=result.Parts)
            && result.Status switch {
                null => true, // pre-0.8 reply
                "contentVerified" => result.Verified==true,
                "restored" => result.Skipped==0 && result.Declined==0,
                "restoredWithSkips" => (result.Skipped>0 || result.Declined>0) && (result.Declined==0 || result.DeclinedPaths!=null),
                _ => false
            }
            ? result : throw new InvalidDataException();
    }

    internal async Task<DriveFile> UploadAsync(string path, long chat = 0,string? confirmedSecret=null) =>
        (await RequestAsync(new { op = "upload", path, chat, confirmed_secret=confirmedSecret })).GetProperty("file").Deserialize<DriveFile>(Json)
            ?? throw new InvalidDataException("Нет подтверждения загрузки.");

    internal async Task<string> OpenAsync(long id, long chat = 0) =>
        (await RequestAsync(new { op = "open", id, chat })).GetProperty("path").GetString()
            ?? throw new InvalidDataException("Нет пути временной копии.");

    internal static string CheckedPreviewPath(string raw, bool test) => CheckedTemporaryPath(raw,test,"view-");

    internal static string CheckedTemporaryPath(string raw, bool test,string prefix)
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            test ? "TFS-Telegram-Test" : "TFS-Telegram");
        return CheckedTemporaryPath(raw,root,prefix);
    }

    internal static string CheckedTemporaryPath(string raw,string root,string prefix)
    {
        if (raw.StartsWith(@"\\?\", StringComparison.Ordinal)) raw = raw[4..];
        if (!Path.IsPathFullyQualified(raw) || !raw.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Неожиданный путь временной копии.");
        string path = Path.GetFullPath(raw);
        string? dir = Path.GetDirectoryName(path);
        if (dir is null || !string.Equals(Path.GetDirectoryName(dir), root, StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(dir).StartsWith(prefix, StringComparison.Ordinal)
            || string.IsNullOrEmpty(Path.GetFileName(path)) || Path.GetFileName(path).Contains(':'))
            throw new InvalidDataException("Неожиданный путь временной копии.");
        return path;
    }
    internal async Task<string> SaveAsync(long id, string folder, long chat = 0,bool allowRestricted=false) =>
        (await RequestAsync(new { op = "save", id, folder, chat,allow_restricted=allowRestricted })).GetProperty("path").GetString()
            ?? throw new InvalidDataException("Нет пути сохранённого файла.");
    internal Task LogoutAsync() => RequestAsync(new { op = "logout" });

    internal void AbortLogin()
    {
        // Let the signed-in process remove its own temporary TDLib entry on exit.
        // Closing stdin also releases a pending password prompt.
        _cancelEvent?.Set();
        try { _writer.Dispose(); } catch(Exception ex) when(ex is IOException or InvalidOperationException) { }
    }

    // Give the adapter EOF first so it can flush TDLib state. A stalled
    // request must not outlive the owner or overlap a replacement process.
    internal async Task ShutdownAsync(int graceMs=5000)
    {
        if(_disposed || _process==null) return;
        try { _writer.Close(); } catch(IOException) {}
        using var limit=new CancellationTokenSource(graceMs);
        try { await _process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
        catch(OperationCanceledException)
        {
            ForceStop();
            await _process.WaitForExitAsync().ConfigureAwait(false);
        }
    }

    internal void ForceStop()
    {
        try { if (_process is { HasExited: false }) _process.Kill(); }
        catch (Exception ex) when(ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _writer.Dispose(); } catch (IOException) { }
        _reader.Dispose();
        if(_process is {HasExited:false} && !_process.WaitForExit(1500))
        {
            ForceStop();
            _process.WaitForExit(2000);
        }
        _process?.Dispose();
        _cancelEvent?.Dispose();
    }
}
