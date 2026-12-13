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

    // A folder grants ongoing upload permission. Bind it to the signed-in
    // profile, Windows user and exact destination. Never store session secrets.
    internal sealed record Binding(string Profile,long Chat,string Root,bool Selected);
    private static string BindingPath(bool test) => Path.Combine(DirectoryPath,
        test ? "active-cloud-test.dpapi" : "active-cloud.dpapi");
    internal static bool HasBinding(bool test) => File.Exists(BindingPath(test));
    internal static void Disconnect(bool test) => File.Delete(BindingPath(test));
    internal static async Task SaveBinding(Binding value,bool test)
    {
        Directory.CreateDirectory(DirectoryPath);
        var target=BindingPath(test);
        var tmp=target+"."+Guid.NewGuid().ToString("N")+".tmp";
        var data=JsonSerializer.SerializeToUtf8Bytes(value);
        var encrypted=await new DataProtectionProvider("LOCAL=user").ProtectAsync(data.AsBuffer());
        try
        {
            await using(var stream=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                await stream.WriteAsync(encrypted.ToArray());
                stream.Flush(true);
            }
            File.Move(tmp,target,true);
        }
        finally { File.Delete(tmp); }
    }

    internal static async Task<Binding?> LoadBinding(string profile,bool test)
    {
        string path=BindingPath(test);
        if(!File.Exists(path)) return null;
        if(new FileInfo(path).Length>65536) throw new InvalidDataException();
        var data=await File.ReadAllBytesAsync(path);
        var decoded=await new DataProtectionProvider().UnprotectAsync(data.AsBuffer());
        var binding=JsonSerializer.Deserialize<Binding>(decoded.ToArray()) ?? throw new InvalidDataException();
        if(binding.Profile!=profile) return null;
        if(binding.Chat>0 || !Path.IsPathFullyQualified(binding.Root)) throw new InvalidDataException();
        return binding;
    }

    internal static void Forget() => File.Delete(FilePath);
}
