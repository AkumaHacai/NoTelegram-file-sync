using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text.Json;
using Windows.Security.Cryptography.DataProtection;

namespace TfsDesktop;

internal static class SettingsStore
{
    private static string DirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TFS-Desktop");
    private static string FilePath => Path.Combine(DirectoryPath, "api.dpapi");
    internal static bool HasSaved => File.Exists(FilePath);

    internal static async Task SaveAsync(Credentials credentials)
    {
        Directory.CreateDirectory(DirectoryPath);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(credentials);
        try
        {
            var protectedData = await new DataProtectionProvider("LOCAL=user").ProtectAsync(bytes.AsBuffer());
            await using var target = new FileStream(FilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await target.WriteAsync(protectedData.ToArray());
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static async Task<Credentials> ReadAsync()
    {
        if (new FileInfo(FilePath).Length > 16384) throw new InvalidDataException("Проверьте параметры подключения.");
        byte[] ciphertext = await File.ReadAllBytesAsync(FilePath);
        var clear = await new DataProtectionProvider().UnprotectAsync(ciphertext.AsBuffer());
        byte[] bytes = clear.ToArray();
        try { return JsonSerializer.Deserialize<Credentials>(bytes) ?? throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static CloudBindings Folders(bool test) => new(DirectoryPath,test);

    internal static void Forget() => File.Delete(FilePath);
}
