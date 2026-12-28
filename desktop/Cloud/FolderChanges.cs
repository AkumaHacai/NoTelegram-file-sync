namespace TfsDesktop;

// Empty batch = reconcile the entire folder. A null result means no work yet.
// Keep the batch until the previous transfer has finished. An editor may save
// the same document again while the first version is still being uploaded.
internal sealed class FolderChanges
{
    internal const int QuietMs=1200;
    internal const int MaxWaitMs=8000;
    private readonly Dictionary<string,string> _paths=new(StringComparer.OrdinalIgnoreCase);
    private long _first,_last;
    private bool _scan,_interrupted;
    internal bool Pending {get {lock(_paths) return _scan || _interrupted || _paths.Count!=0;}}

    // A history retry does a full reconciliation. It can clear this obligation
    // without dropping notifications received while it was running.
    internal void Interrupted(long now)
    {
        lock(_paths)
        {
            if(!_scan && _paths.Count==0) _first=_last=now;
            _interrupted=true;
        }
    }

    internal void Reconciled()
    {
        lock(_paths) _interrupted=false;
    }

    internal void Record(string? name,long now,string? oldName=null)
    {
        lock(_paths)
        {
            if(!_scan && !_interrupted && _paths.Count==0) _first=now;
            _last=now;
            if(_scan) return;
            if(oldName!=null) ForgetPath(oldName);
            if(!string.IsNullOrEmpty(name))
            {
                string key=name.Replace('\\','/');
                // Skip unambiguous editor artifacts before starting a transfer
                // or opening a history entry. Rust owns configurable exclusions.
                string leaf=Path.GetFileName(key);
                if(leaf.StartsWith("~$",StringComparison.Ordinal) ||
                    (leaf.StartsWith(".~lock.",StringComparison.OrdinalIgnoreCase) && leaf.EndsWith('#')) ||
                    leaf.EndsWith(".swp",StringComparison.OrdinalIgnoreCase)) return;
                _paths[key]=key;
                // The adapter accepts up to 64 paths. A larger request falls
                // back to one full scan, including for very long Windows paths.
                if(_paths.Count<=64 && _paths.Keys.Sum(p=>p.Length)<=8192) return;
            }
            _paths.Clear();
            _scan=true;
        }
    }

    internal void Forget(string name)
    {
        lock(_paths) ForgetPath(name);
    }

    private void ForgetPath(string name)
    {
        string path=name.Replace('\\','/').TrimEnd('/');
        _paths.Remove(path);
        string prefix=path+"/";
        foreach(string key in _paths.Keys)
            if(key.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)) _paths.Remove(key);
    }

    internal string[]? Take(long now)
    {
        lock(_paths)
        {
            if((!_scan && !_interrupted && _paths.Count==0) || (now-_last<QuietMs && now-_first<MaxWaitMs)) return null;
            var batch=_scan || _interrupted ? Array.Empty<string>() : _paths.Values.ToArray();
            _paths.Clear();
            _scan=_interrupted=false;
            return batch;
        }
    }
}

internal sealed class FolderWatch : IDisposable
{
    internal string Root {get;}
    internal Target Target {get;}
    internal readonly FolderChanges Changes=new();
    private FileSystemWatcher? _watch;
    private long _retry;
    private volatile bool _failed;
    internal bool Listening=>_watch!=null && !_failed;

    internal FolderWatch(Target target,string root)
    {
        Target=target;
        Root=root;
        EnsureListening(Environment.TickCount64);
    }

    // Only the owner thread starts or disposes the watcher. FileSystemWatcher
    // callbacks never touch UI, credentials, transfer queues or the filesystem
    // contents. Rust checks every candidate against the approved folder rules.
    internal void EnsureListening(long now)
    {
        if(Listening || now<_retry) return;
        bool reopening=_retry!=0;
        _retry=now+30000;
        _watch?.Dispose();
        _watch=null;
        _failed=false;
        try
        {
            _watch=new FileSystemWatcher(Root)
            {
                IncludeSubdirectories=true,
                NotifyFilter=NotifyFilters.FileName|NotifyFilters.DirectoryName|NotifyFilters.LastWrite|NotifyFilters.Size
            };
            _watch.Created+=Changed;
            _watch.Changed+=Changed;
            _watch.Deleted+=(_,e)=>Changes.Forget(e.Name??"");
            _watch.Renamed+=Changed;
            _watch.Error+=(_,_)=>{ _failed=true; Changes.Record(null,Environment.TickCount64); };
            _watch.EnableRaisingEvents=true;
            // Events may have been lost between an overflow, a failed reopen
            // and the first notification on the replacement handle.
            if(reopening) Changes.Record(null,now);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            _watch?.Dispose();
            _watch=null;
            Changes.Record(null,now);
        }
    }

    private void Changed(object sender,FileSystemEventArgs e)
    {
        bool directory=Directory.Exists(e.FullPath);
        if(directory && e.ChangeType==WatcherChangeTypes.Changed) return;
        Changes.Record(directory?null:e.Name,Environment.TickCount64,(e as RenamedEventArgs)?.OldName);
    }

    public void Dispose()
    {
        _watch?.Dispose();
        _watch=null;
    }
}
