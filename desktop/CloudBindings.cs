using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Windows.Security.Cryptography.DataProtection;

namespace TfsDesktop;

// Only an active binding starts login at launch. A signed-out account keeps
// its encrypted permission separately, discoverable only after authentication.
internal sealed class CloudBindings(string directory,bool test)
{
    internal sealed record Binding(string Profile,long Chat,string Root,bool Selected,Binding[]? Others=null,int FreeMinutes=0,string? Identity=null)
    {
        internal Microsoft.Win32.SafeHandles.SafeFileHandle LockSavedRoot()
        {
            var pin=CloudNative.LockRoot(Root);
            try
            {
                if(Identity!=null && CloudNative.RootIdentity(pin)!=Identity)
                    throw new InvalidOperationException("Папка была заменена. Подключите её заново.");
                return pin;
            }
            catch { pin.Dispose(); throw; }
        }

        internal IEnumerable<Binding> All()
        {
            yield return this with {Others=null};
            foreach(var item in Others ?? []) yield return item;
        }
    }

    private static Binding Group(Binding[] items) =>
        items[0] with { Others=items.Length==1 ? null : items[1..] };

    internal async Task Put(Binding binding)
    {
        var current=await Load(binding.Profile);
        if(current?.All().Contains(binding)==true && (await Read(Active))?.Profile==binding.Profile) return;
        await Activate(Group([binding,..(current?.All() ?? []).Where(b=>b.Chat!=binding.Chat)]));
    }

    internal async Task Remove(string profile,long chat)
    {
        if(await Load(profile) is not {} saved) return;
        var keep=saved.All().Where(b=>b.Chat!=chat).ToArray();
        if(keep.Length==0) await Disconnect(profile);
        else await Activate(Group(keep));
    }
    private string Active => Path.Combine(directory,test ? "active-cloud-test.dpapi" : "active-cloud.dpapi");
    private string Paused(string profile)
    {
        if(profile is not {Length:16} || !profile.All(char.IsAsciiHexDigit)) throw new InvalidDataException();
        return Active+"."+profile;
    }
    internal bool AutoStart => File.Exists(Active);

    private static async Task<Binding?> Read(string path)
    {
        if(!File.Exists(path)) return null;
        if(new FileInfo(path).Length>1048576) throw new InvalidDataException();
        var data=await File.ReadAllBytesAsync(path);
        var decoded=await new DataProtectionProvider().UnprotectAsync(data.AsBuffer());
        var value=JsonSerializer.Deserialize<Binding>(decoded.ToArray()) ?? throw new InvalidDataException();
        if(value.Profile is not {Length:16} || !value.Profile.All(char.IsAsciiHexDigit) ||
            value.All().Any(b=>b==null || b.Others!=null || b.Profile!=value.Profile ||
                b.Chat>0 || !FileAutomation.ValidInterval(b.FreeMinutes) || string.IsNullOrEmpty(b.Root) || !Path.IsPathFullyQualified(b.Root) ||
                b.Identity is {} identity && (identity.Length!=40 || !identity.All(char.IsAsciiHexDigit))) ||
            value.All().DistinctBy(b=>b.Chat).Count()!=value.All().Count())
            throw new InvalidDataException();
        return value;
    }

    internal async Task<Binding?> Load(string profile)
    {
        var current=await Read(Active);
        if(current?.Profile==profile) return current;
        var saved=await Read(Paused(profile));
        return saved?.Profile==profile ? saved : null;
    }

    private async Task<Binding?> ReadForRemoval()
    {
        try { return await Read(Active); }
        catch(Exception e) when(e is InvalidDataException or JsonException or System.Security.Cryptography.CryptographicException
            or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            // An unreadable permission must not trap the user in a session or
            // be assigned to whichever account happens to be logged in.
            File.Move(Active,Active+"."+Guid.NewGuid().ToString("N")+".unreadable");
            return null;
        }
    }

    internal async Task Pause()
    {
        if(await ReadForRemoval() is {} current)
            File.Move(Active,Paused(current.Profile),true);
    }

    internal async Task Disconnect(string profile)
    {
        File.Delete(Paused(profile));
        if((await ReadForRemoval())?.Profile==profile) File.Delete(Active);
    }

    internal async Task Activate(Binding value)
    {
        var paused=Paused(value.Profile);
        var current=await Read(Active);
        if(current==value) return;
        Directory.CreateDirectory(directory);
        var tmp=Active+"."+Guid.NewGuid().ToString("N")+".tmp";
        var data=JsonSerializer.SerializeToUtf8Bytes(value);
        var encrypted=await new DataProtectionProvider("LOCAL=user").ProtectAsync(data.AsBuffer());
        if(encrypted.Length>1048576) throw new InvalidDataException();
        try
        {
            await using(var stream=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                await stream.WriteAsync(encrypted.ToArray());
                stream.Flush(true);
            }
            if(current!=null && current.Profile!=value.Profile) File.Move(Active,Paused(current.Profile),true);
            File.Move(tmp,Active,true);
            File.Delete(paused);
        }
        finally { File.Delete(tmp); }
    }
}
