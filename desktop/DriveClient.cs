using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TfsDesktop;

internal sealed record Credentials(string Id, string Hash)
{
    internal static Credentials? EnvironmentPair()
    {
        var id = Environment.GetEnvironmentVariable("TFS_API_ID");
        var hash = Environment.GetEnvironmentVariable("TFS_API_HASH");
        return string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(hash) ? null : new(id, hash);
    }

    internal void Validate()
    {
        if (!int.TryParse(Id, NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id < 1 ||
            Hash.Length != 32 || !Hash.All(char.IsAsciiHexDigit))
            throw new InvalidOperationException("Проверьте API ID и API Hash. Нужны числовой ID и 32 шестнадцатеричных символа.");
    }
}

public sealed record DriveFile(long Id, string Name, long Size, long Date)
{
    public string DisplayName => DriveClient.Display(Name, 300);
    public string SizeLabel => Bytes(Size);
    public string DateLabel => Date is >= 0 and <= 253402300799
        ? DateTimeOffset.FromUnixTimeSeconds(Date).LocalDateTime.ToString("dd.MM.yyyy  HH:mm") : "—";

    public static string Bytes(long bytes)
    {
        string[] units = ["Б", "КБ", "МБ", "ГБ", "ТБ", "ПБ", "ЭБ"];
        double value = bytes;
        int unit = 0;
        while (value >= 1000 && unit < units.Length - 1) { value /= 1000; unit++; }
        return $"{value:0.##} {units[unit]}";
    }
}

internal sealed record Session(long Account, long Limit);
internal sealed record Listing(List<DriveFile> Files, long? Next);

/// Each session has a single reader. Never echo requests, raw protocol lines,
/// standard error, credentials, QR payloads or 2FA input in diagnostics.
internal sealed class DriveClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TextReader _reader;
    private readonly TextWriter _writer;
    private readonly Process? _process;
    private bool _disposed;

    internal DriveClient(TextReader reader, TextWriter writer)
    {
        _reader = reader;
        _writer = writer;
    }

    private DriveClient(Process process) : this(process.StandardOutput, process.StandardInput)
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
        start.Environment["TFS_API_ID"] = pair.Id;
        start.Environment["TFS_API_HASH"] = pair.Hash;
        return start;
    }

    internal static DriveClient Connect(Credentials pair, bool test)
    {
        var options = Options(pair, test);
        if (!File.Exists(options.FileName) || !File.Exists(options.Environment["TFS_TDJSON"]))
            throw new InvalidOperationException("Не найдены компоненты TFS. Повторите сборку приложения.");
        return new DriveClient(Process.Start(options) ?? throw new InvalidOperationException("Не удалось запустить TFS."));
    }

    internal static string Display(string? text, int limit = 380)
    {
        if (string.IsNullOrEmpty(text)) return "—";
        var cleaned = new string(text.Select(c => char.IsControl(c) || c is (>= '\u202a' and <= '\u202e')
            or (>= '\u2066' and <= '\u2069') or '\u200e' or '\u200f' ? ' ' : c).ToArray());
        return cleaned.Length <= limit ? cleaned : cleaned[..limit] + "…";
    }

    private async Task WriteAsync(object request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _writer.WriteLineAsync(JsonSerializer.Serialize(request)).ConfigureAwait(false);
        await _writer.FlushAsync().ConfigureAwait(false);
    }

    private async Task<JsonElement> ReadAsync()
    {
        string? line = await _reader.ReadLineAsync().ConfigureAwait(false);
        if (line is null) throw new IOException("Соединение с TFS закрыто. Повторите вход.");
        var response = JsonSerializer.Deserialize<JsonElement>(line);
        if (response.TryGetProperty("event", out _)) return response;
        if (!response.GetProperty("ok").GetBoolean())
            throw new InvalidOperationException(response.TryGetProperty("error", out var error)
                ? Display(error.GetString()) : "TFS не смог выполнить операцию.");
        return response;
    }

    internal async Task<Session> LoginAsync(Func<byte[], Task> qr, Func<Task<string>> password)
    {
        await WriteAsync(new { op = "login" });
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

    private async Task<JsonElement> RequestAsync(object request)
    {
        await WriteAsync(request);
        return await ReadAsync();
    }

    internal async Task<Listing> ListAsync(long? before) =>
        (await RequestAsync(new { op = "list", before })).Deserialize<Listing>(Json)
            ?? throw new InvalidDataException("Нет ответа со списком файлов.");

    internal async Task<DriveFile> UploadAsync(string path) =>
        (await RequestAsync(new { op = "upload", path })).GetProperty("file").Deserialize<DriveFile>(Json)
            ?? throw new InvalidDataException("Нет подтверждения загрузки.");

    internal async Task<string> OpenAsync(long id) =>
        (await RequestAsync(new { op = "open", id })).GetProperty("path").GetString()
            ?? throw new InvalidDataException("Нет пути временной копии.");

    internal static string CheckedPreviewPath(string raw, bool test)
    {
        if (raw.StartsWith(@"\\?\", StringComparison.Ordinal)) raw = raw[4..];
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            test ? "TFS-Telegram-Test" : "TFS-Telegram");
        if (!Path.IsPathFullyQualified(raw) || !raw.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Неожиданный путь временной копии.");
        string path = Path.GetFullPath(raw);
        string? dir = Path.GetDirectoryName(path);
        if (dir is null || !string.Equals(Path.GetDirectoryName(dir), root, StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(dir).StartsWith("view-", StringComparison.Ordinal)
            || string.IsNullOrEmpty(Path.GetFileName(path)) || Path.GetFileName(path).Contains(':'))
            throw new InvalidDataException("Неожиданный путь временной копии.");
        return path;
    }
    internal async Task<string> SaveAsync(long id, string folder) =>
        (await RequestAsync(new { op = "save", id, folder })).GetProperty("path").GetString()
            ?? throw new InvalidDataException("Нет пути сохранённого файла.");
    internal Task LogoutAsync() => RequestAsync(new { op = "logout" });

    internal void AbortLogin()
    {
        try { if (_process is { HasExited: false }) _process.Kill(); }
        catch (InvalidOperationException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _writer.Dispose(); } catch (IOException) { }
        _reader.Dispose();
        _process?.Dispose();
    }
}
