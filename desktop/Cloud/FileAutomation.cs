using System.Text.Json;

namespace TfsDesktop;

internal enum BusyAction { Ask, Retry, Skip, Wait }

internal sealed record FileAutomation(int SyncMinutes=1,BusyAction Busy=BusyAction.Ask,bool LiveSqlite=false,int WaitMinutes=0)
{
    internal static readonly int[] Intervals=[1,5,15,30,60];
    internal static bool ValidInterval(int minutes)=>minutes==0 || Intervals.Contains(minutes);
    internal static FileAutomation Load(string path)
    {
        try
        {
            var value=JsonSerializer.Deserialize<FileAutomation>(File.ReadAllBytes(path));
            if(value!=null && ValidInterval(value.SyncMinutes) && ValidInterval(value.WaitMinutes) && Enum.IsDefined(value.Busy)) return value;
        }
        catch(FileNotFoundException) { return new(); }
        catch(DirectoryNotFoundException) { return new(); }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException) {}
        return new(0);
    }

    internal void Save(string path)
    {
        if(!ValidInterval(SyncMinutes) || !ValidInterval(WaitMinutes) || !Enum.IsDefined(Busy)) throw new InvalidDataException();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        CloudFolder.ReplaceFile(path,JsonSerializer.SerializeToUtf8Bytes(this));
    }
}
