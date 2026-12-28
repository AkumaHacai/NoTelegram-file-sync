using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private readonly TransferQueue _transfers=new();
    private readonly Dictionary<long,Listing> _recentPages=[];
    private long _listingVersion;
    // The visible list still belongs to _query until the new request finishes.
    private string? _readingQuery;
    private string RequestedQuery=>_readingQuery??_query;

    private void InvalidateListing()
    {
        _listingVersion++;
        _readingQuery=null;
    }

    private TaskCompletionSource? _dialogReady;
    private async Task WaitForDialog(CancellationToken token)
    {
        while(_busy || _confirming || _question!=null)
        {
            if(_busy) await (_dialogReady??=new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(token);
            else await Task.Delay(100,token);
        }
        token.ThrowIfCancellationRequested();
        if(!AppWindow.IsVisible && !_quitting && !App.Smoke && !App.Preview)
            ReceivePath(ExplorerRequest.Show);
    }

    private TransferJob Schedule(Target target,string label,Func<TransferJob,Task> work,Action? cancelled=null) =>
        _transfers.Enqueue(target.Id,TargetLabel(target),label,work,cancelled);

    private void CacheFirstPage(long id,Listing page)
    {
        if(_recentPages.Count>=24 && !_recentPages.ContainsKey(id)) _recentPages.Remove(_recentPages.Keys.First());
        _recentPages[id]=page;
    }

    private async Task WarmPages(DriveClient owner)
    {
        // Reconnect all previously indexed roots even when prefetch is throttled.
        var targets=UsedTargets().OrderBy(t=>t.Id!=0).ToArray();
        foreach(var target in targets)
        {
            if(owner!=_client || _session==null || _stopping) return;
            if(!_catalogs.ContainsKey(target.Id)) await IndexFiles(target,null);
        }
        // Only prefetch the first page of pinned chats. Never enumerate histories
        // of unrelated groups or fetch file contents for navigation.
        foreach(var target in targets.Take(8))
        {
            if(owner!=_client || _session==null || _busy || _transfers.Active) break;
            if(_destination.Id==target.Id || _recentPages.ContainsKey(target.Id)) continue;
            try
            {
                var page=await owner.ListAsync(null,target.Id);
                if(owner!=_client || _session==null) return;
                if(_destination.Id!=target.Id && !_recentPages.ContainsKey(target.Id))
                {
                    CacheFirstPage(target.Id,new(page.Files.Where(f=>f.Visible).ToList(),page.Next));
                    _=IndexFiles(target,page.Files);
                }
            }
            catch { /* Retry on explicit selection. */ }
        }
    }

    private void BrowseChat(Target target)
    {
        InvalidateListing();
        ResetComparison();
        ResetCloudView();
        _destination=target;
        if(_space!=null) TrackCloud();
        _comparisonFolder=_folder;
        _backupsOnly=false;
        _query="";
        _files.Clear();
        _next=null;
        Files.SelectedItem=null;
        Search.Text="";
        Status.IsOpen=false;
        if(_recentPages.TryGetValue(target.Id,out var cached))
        {
            _files.AddRange(cached.Files);
            _next=cached.Next;
        }
        RebuildPicker();
        UpdateAccount();
        Filter();
        if(_space is {} cloud) _=PrimeStates(cloud);
        ShowFolderDecision();
        _=BrowsePage(false,"");
    }

    private void RequestReload(long id,string[]? paths=null)
    {
        // Detach UI refreshes from the finishing job's cancellation scope.
        using(ExecutionContext.SuppressFlow())
            DispatcherQueue.TryEnqueue(()=>{ if(_session!=null && _destination.Id==id) _=BrowsePage(false,RequestedQuery,paths:paths,preserve:true); });
    }

    private async Task BrowsePage(bool append,string query,bool refresh=false,string[]? paths=null,bool preserve=false)
    {
        var client=Client;
        var target=_destination;
        var version=++_listingVersion;
        bool Current()=>version==_listingVersion && client==_client && _session!=null && target.Id==_destination.Id;
        preserve=(preserve || refresh) && !append && query==_query && _visibleChat==target.Id && _files.Count>0;
        var prior=preserve?_files.ToArray():Array.Empty<DriveFile>();
        _readingQuery=query;
        if(_files.Count==0) Empty.Text=T("Загружаем список документов…");
        try
        {
            // Supersede a stale request immediately, even while Run owns the adapter.
            if(_busy && !_authenticating)
            {
                await WaitForDialog(CancellationToken.None);
                if(!Current() || _stopping) return;
            }
            var page=await ReadPage(target.Id,append?_next:null,query);
            if(!Current()) return;
            var first=page;
            if(preserve)
            {
                page=await Listing.Reload(first,prior,cursor=>ReadPage(target.Id,cursor,query),Current);
                if(!Current()) return;
            }
            await PresentPage(page,append,query,paths:paths,first:preserve?first:null);
            if(!Current()) return;
            if(refresh)
            {
                if(_space is {} folder) await Task.Run(()=>folder.Refresh());
                if(Current()) _=WarmDirectory(client);
            }
        }
        catch(Exception ex)
        {
            if(!Current()) return;
            if(!append && query.Length==0 && !preserve)
            {
                _recentPages.Remove(target.Id);
                ClearListing();
                Empty.Text=T("Не удалось загрузить список. Нажмите «Обновить».");
            }
            Notify((preserve?T("Не удалось обновить список. Показаны предыдущие данные.")+" ":"")+ErrorMessage(ex),InfoBarSeverity.Warning);
            if(refresh) _=WarmDirectory(client);
        }
        finally
        {
            if(version==_listingVersion) _readingQuery=null;
        }
    }

    private void Published(Target target,DriveFile file)
    {
        if(target.Id<0 && _used.Add(target.Id)) SaveHistory();
        RebuildSidebar();
        if(_recentPages.TryGetValue(target.Id,out var page))
        {
            page.Files.RemoveAll(f=>f.Id==file.Id);
            page.Files.Insert(0,file);
        }
        if(_destination.Id==target.Id && _query.Length==0)
        {
            _files.RemoveAll(f=>f.Id==file.Id);
            _files.Insert(0,file);
            Filter();
        }
        using(ExecutionContext.SuppressFlow()) _=IndexFiles(target,[file]);
    }

    private async Task VerifySelection(Target target,DriveFile file,CancellationToken cancel=default)
    {
        // A refresh may have replaced the adapter's allowed-document list while
        // the item waited in the queue. Check the original selection again.
        var live=await Client.CheckFileAsync(target.Id,file.Id,cancel);
        if(live.Name!=file.Name || live.Size!=file.Size || live.Date!=file.Date || live.Mine!=file.Mine ||
            file.Version!=null && live.CatalogDocument!=file.CatalogDocument)
            throw new InvalidOperationException("Файл изменился или недоступен. Обновите список");
    }
}
