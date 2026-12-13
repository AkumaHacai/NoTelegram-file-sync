using TfsDesktop;
using System.Text.Json;

void Check(bool expected)
{
    if (!expected) throw new Exception("Offline drive contract check failed.");
}

// Pure JSONL fixture. No process, user profile, TDLib or network access.
const string responses = """
    {"event":"qr","png":"AA=="}
    {"event":"qr","png":"AQ=="}
    {"event":"password"}
    {"event":"password"}
    {"ok":true,"account":42,"limit":1990000000}
    {"ok":true,"files":[],"next":80}
    {"ok":true,"files":[{"id":75,"name":"пример.txt","size":50,"date":100}],"next":null}
    {"ok":true,"file":{"id":100,"name":"тест.txt","size":9,"date":200}}
    {"ok":true,"path":"view"}
    {"ok":true,"path":"saved"}
    {"ok":false,"error":"Недоступно"}
    {"ok":true}
    """;
int qrCount = 0, attempt = 0;
using var writer = new StringWriter();
using var client = new DriveClient(new StringReader(responses), writer);
var session = await client.LoginAsync(png => { Check(png[0] == qrCount++); return Task.CompletedTask; },
    () => Task.FromResult("test\n" + ++attempt));
Check(session.Account == 42 && session.Limit == 1990000000 && qrCount == 2 && attempt == 2);
var first = await client.ListAsync(null);
Check(first.Files.Count == 0 && first.Next == 80);
var second = await client.ListAsync(first.Next);
Check(second.Files.Single().Id == 75 && second.Files.Single().Name == "пример.txt" && second.Next == null);
const string path = @"C:\Мои файлы\файл & тест.txt";
Check((await client.UploadAsync(path)).Id == 100);
Check(await client.OpenAsync(75) == "view");
Check(await client.SaveAsync(75, @"C:\test") == "saved");
try { await client.ListAsync(null); throw new Exception("Error was ignored."); }
catch (InvalidOperationException ex) when (ex.Message == "Недоступно") { }
await client.LogoutAsync();
var sent = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
    .Select(x => JsonSerializer.Deserialize<JsonElement>(x)).ToArray();
Check(sent.Select(x => x.GetProperty("op").GetString()).SequenceEqual(
    ["login", "password", "password", "list", "list", "upload", "open", "save", "list", "logout"]));
Check(sent[2].GetProperty("value").GetString() == "test\n2");
Check(sent[4].GetProperty("before").GetInt64() == 80);
Check(sent[5].GetProperty("path").GetString() == path);
Check(sent[6].GetProperty("id").GetInt64() == 75);
var credentials = new Credentials("42", new string('a', 32));
foreach (bool test in new[] { false, true })
{
    var config = DriveClient.Options(credentials, test);
    Check(config.ArgumentList.SequenceEqual(test ? ["drive", "--test"] : new[] { "drive" }));
    Check(config.CreateNoWindow && config.RedirectStandardError && !config.UseShellExecute);
    Check(config.Environment["TFS_API_HASH"] == credentials.Hash);
    string original = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        test ? "TFS-Telegram-Test" : "TFS-Telegram", "view-0001", "f.txt");
    Check(DriveClient.CheckedPreviewPath(original, test) == original);
    foreach (string value in new[] { @"C:\some\file.pdf", original + ":stream", Path.Combine(original, "..", "..", "escape.pdf") })
    {
        try { DriveClient.CheckedPreviewPath(value, test); throw new Exception("Outside path accepted."); }
        catch (InvalidDataException) { }
    }
}
Check(DriveClient.Display("safe\u202e\n.txt") == "safe  .txt");
Console.WriteLine("Passed: offline drive protocol, QR renewal, repeated 2FA, paging, upload, open, save, logout, preview containment.");
