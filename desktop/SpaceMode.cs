using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StorageFolder=Windows.Storage.StorageFolder;
using Launcher=Windows.System.Launcher;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private readonly Dictionary<long,CloudFolder> _spaces=[];
    private readonly Dictionary<long,CloudBindings.Binding> _pendingSpaces=[];
    private CloudFolder? _space=>_spaces.GetValueOrDefault(_destination.Id);
    private bool _resumePending=>_pendingSpaces.ContainsKey(_destination.Id);
    private static bool Overlap(string a,string b)=>Inside(a,b) || Inside(b,a);
    private IEnumerable<string> CloudRoots()=>_spaces.Values.Select(f=>f.Root)
        .Concat(_pendingSpaces.Values.Select(b=>b.Root)).Concat(_trees.Values.Select(t=>t.Root))
        .Concat(_catalogs.Values.Where(t=>t.IsCompletedSuccessfully).Select(t=>t.Result.Root));
    private void CheckFolder(string path,bool convert=false,long? chat=null)
    {
        long id=chat??_destination.Id;
        if(_spaces.ContainsKey(id) || _pendingSpaces.ContainsKey(id) && !convert) throw new InvalidOperationException(StopFirst);
        if(_catalogs.Values.Any(t=>t.IsCompletedSuccessfully && Overlap(t.Result.Root,path)) ||
            _spaces.Values.Any(c=>Overlap(c.Root,path)) || _trees.Values.Any(t=>Overlap(t.Root,path)) ||
            _pendingSpaces.Values.Any(b=>b.Chat!=id && Overlap(b.Root,path)) ||
            _syncRules.Values.Any(r=>Overlap(r.Source,path)) ||
            _folders.Any(p=>!(convert && p.Key==id && p.Value==path) && Overlap(p.Value,path)))
            throw new InvalidOperationException("Эта папка или её часть уже подключена.");
    }
    private static string SpaceRoot => Path.Combine(ExplorerIntegration.Root,"TFS Cloud");
    private const string StopFirst="Сначала отключите режим облака в боковой панели.";
    private const string Failure="Не удалось синхронизировать файл. Локальные правки сохранены. Повторите проверку.";

    private void ResetCloudView()
    {
        _cloudTimer?.Stop();
        _cloudTimer=null;
        _cloudState.Clear();
        _verifiedVersions.Clear();
        _cloudPagingFailed=false;
        SyncStatus.Text="";
        ToolTipService.SetToolTip(SyncStatus,null);
    }

    private async Task StopSpace()
    {
        ResetCloudView();
        if(_spaces.Remove(_destination.Id,out var current)) await current.StopAsync();
        UpdateAccount();
    }

    private static string CloudSummary(CloudFolder folder)=>folder.SelectedFolder
        ? $"{DriveClient.Display(Path.GetFileName(folder.Root),26)} ({folder.Count})"
        : T("В облаке ({0})",folder.Count);
    private void UpdateSpaceLabel()
    {
        if(SpaceLabel==null) return;
        SpaceLabel.Text=T(_space!=null?"Облако подключено":_resumePending?"Вернуть подключение":"Режим облака");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SpaceButton,SpaceLabel.Text);
        ToolTipService.SetToolTip(SpaceButton,_space?.Root ?? T("Файлы останутся видны на ПК. Для скачивания при открытии нужны интернет и запущенный NoTFS."));
    }

    // Closing a notice never resolves the underlying folder or authorizes a send.
    private void ShowFolderDecision()
    {
        if(_session==null || _stopping || _quitting) return;
        var target=_destination;
        if(_space is {NeedsAttention:true} folder)
        {
            Show(folder,"Telegram не подтвердил отправку","Перед повтором NoTFS запросит разрешение.","Синхронизировать сейчас",
                ()=>_space==folder && folder.NeedsAttention,()=>SyncSpace(folder));
        }
        else if(MassPaused(target.Id) && _folder is {} path)
        {
            // Previous releases persisted this pause. Only the original binding
            // may resume and only through the existing confirmation dialog.
            var item=new ScheduleItem(target,path,_syncRules.GetValueOrDefault(target.Id));
            Show(item,"Отправка приостановлена","Изменилось 20 или больше файлов. Проверьте папку.",ReviewMassTitle,
                ()=>MassPaused(target.Id) && _folder==path,()=>ReviewMassEdit(item with {Sync=_syncRules.GetValueOrDefault(target.Id)}));
        }

        void Show(object source,string title,string message,string label,Func<bool> current,Func<Task> action)
        {
            Notify(message,InfoBarSeverity.Warning,T(title));
            var button=new Button{Content=T(label),Tag=source,IsEnabled=!_busy};
            var owner=_client;
            button.Click+=async (_,_)=>
            {
                if(_session!=null && owner==_client && !_quitting && !_stopping && Status.IsOpen &&
                    Status.ActionButton==button && target.SameDestination(_destination) && current())
                    await Run(label,action);
            };
            Status.ActionButton=button;
        }
    }

    private void CloudAttentionChanged(long chat,CloudFolder folder)
    {
        if(_session==null || _stopping || _quitting || _spaces.GetValueOrDefault(chat)!=folder) return;
        RebuildSidebar();
        RefreshTray();
        if(_space!=folder) return;
        if(folder.NeedsAttention) ShowFolderDecision();
        else if(Status.ActionButton is Button b && b.Tag==folder)
        {
            Status.IsOpen=false;
            Status.ActionButton=null;
        }
    }

    private Task SyncSpace(CloudFolder folder)
    {
        var target=_destination;
        var owner=Client;
        var profile=Profile;
        Schedule(target,T("Синхронизировать сейчас"),async job=>
        {
            bool Current()=>owner==_client && _session!=null && Profile==profile && _spaces.GetValueOrDefault(job.Chat)==folder;
            if(!Current()) throw new OperationCanceledException();
            try { await Task.Run(()=>folder.Scan()); }
            catch(UnconfirmedUpload pending)
            {
                if(!await ConfirmResend(target,pending.Choice,job,Current))
                {
                    job.Warning=T(pending.Message);
                    if(_space==folder) ShowFolderDecision();
                    return;
                }
                await Task.Run(()=>folder.Scan(resend:pending));
                if(pending.OtherFailures)
                    job.Warning=T("Не удалось проверить некоторые файлы. Оригиналы остались на компьютере.");
            }
            await Task.Run(()=>folder.Refresh());
            if(!Current() || _space!=folder) return;
            _cloudPagingFailed=false;
            RequestReload(job.Chat);
            if(folder.Renamed is {} renamed) WarnRenamed(renamed);
            else if(folder.NeedsAttention) ShowFolderDecision();
            else if(job.Warning!=null) Notify(job.Warning,InfoBarSeverity.Warning,TargetLabel(target));
            else Notify(CloudSummary(folder));
        });
        return Task.CompletedTask;
    }

    private async void SpaceClick(object sender,RoutedEventArgs e)=>await ShowSpaceMenu();

    private async Task ShowSpaceMenu()
    {
        if(_busy || _session==null) return;
        if(_space is not {} folder)
        {
            if(_resumePending && _folder==null)
            {
                var retry=new MenuFlyout();
                AddMenu(retry,"Вернуть подключение",()=>Run("Режим облака",async ()=>{ await ResumeSpace(); }));
                AddMenu(retry,"Отключить режим облака",()=>Run("Отключить режим облака",DisconnectSpace));
                retry.ShowAt(SpaceButton);
                return;
            }
            if((_folder ?? _comparisonFolder) is {} selected)
                await Run("Режим облака",()=>ConnectSpace(selected));
            else
            {
                var choices=new MenuFlyout();
                AddMenu(choices,"Выбрать папку…",()=>Run("Режим облака",async ()=>
                {
                    if(await PickFolderAsync() is {} path) await ConnectSpace(path);
                }));
                AddMenu(choices,"Отдельная папка TFS Cloud",()=>Run("Режим облака",()=>ConnectSpace(null)));
                choices.ShowAt(SpaceButton);
            }
            return;
        }
        var menu=new MenuFlyout();
        void Add(string text,Func<Task> action)
        {
            var item=new MenuFlyoutItem{Text=T(text),FlowDirection=Manager.FlowDirection};
            ToolTipService.SetToolTip(item,text switch {
                "Открыть папку" => folder.Root,
                "Синхронизировать сейчас" => T("Проверить изменения и отправить правки в Telegram"),
                "Отключить режим облака" => T("Перед отключением можно скачать файлы на ПК"),
                _ => T("Освободить место на ПК после проверки копий в Telegram")
            });
            item.Click+=async (_,_)=>{ if(_space==folder) await Run(text,action); };
            menu.Items.Add(item);
        }
        Add("Открыть папку",()=>OpenSpace(folder));
        Add("Синхронизировать сейчас",()=>SyncSpace(folder));
        Add("Освободить место на ПК…",async ()=>
        {
            var plan=await Task.Run(folder.PreviewEviction);
            if(plan.Length==0)
            {
                Notify("Нет локальных копий, которые можно освободить.",InfoBarSeverity.Informational);
                return;
            }
            Progress.Visibility=Visibility.Collapsed;
            var panel=new StackPanel{Spacing=10};
            panel.Children.Add(PathText(folder.Root));
            panel.Children.Add(Note(T("Для проверки скачаем {0} файлов ({1}).",plan.Length,DriveFile.Bytes(plan.Sum(e=>e.Doc.Size))),true));
            panel.Children.Add(Note(T("После сверки совпавшие файлы останутся в Telegram и скачаются при открытии. Правки и закреплённые файлы останутся на ПК.")));
            var dialog=FolderDialog("Освободить место",panel,"Освободить место");
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary) return;
            Schedule(_destination,T("Освободить место"),async job=>
            {
                if(_spaces.GetValueOrDefault(job.Chat)!=folder) throw new OperationCanceledException();
                int count=await Task.Run(()=>folder.Scan(true,plan));
                Notify(T("Теперь только в облаке ({0})",count));
            });
        });

        AddMenu(menu,"Работа с файлами…",OpenFileSettings);
        Add("Отключить режим облака",DisconnectSpace);
        menu.ShowAt(SpaceButton);
    }

    private void WarnRenamed(CloudFolder.Rename file)
    {
        Notify(T("Чтобы отправить правки, верните файлу «{0}» имя «{1}».",
            DriveClient.Display(file.Current,150),DriveClient.Display(file.Original,150)),InfoBarSeverity.Warning,T("Файл переименован"));
    }

    private async Task DisconnectSpace()
    {
        var folder=_space;
        var chat=_destination.Id;
        var profile=Profile;
        var settings=SettingsStore.Folders(Test);
        var plan=folder==null ? null : await Task.Run(folder.PreviewReturn);
        var panel=new StackPanel{Spacing=12};
        panel.Children.Add(PathText(folder?.Root ?? _pendingSpaces[chat].Root));
        if(plan!=null)
            panel.Children.Add(Note(T("Только в облаке ({0} файлов, {1})",plan.Remote.Length,DriveFile.Bytes(plan.Bytes)),true));
        panel.Children.Add(Note(T("Без скачивания облачные файлы откроются только после повторного подключения. Файлы в Telegram сохранятся.")));
        var canReturn=plan?.Remote.Length>0;
        var dialog=FolderDialog("Отключить режим облака",panel,canReturn?"Скачать и отключить":"Отключить режим облака");
        if(canReturn) dialog.SecondaryButtonText=T("Не скачивать");
        dialog.DefaultButton=ContentDialogButton.Close;
        Progress.Visibility=Visibility.Collapsed;
        var choice=await dialog.ShowAsync();
        if(choice==ContentDialogResult.None) return;
        bool download=choice==ContentDialogResult.Primary && plan!=null;
        Schedule(_destination,T("Отключить режим облака"),async job=>
        {
            if(folder!=null)
            {
                if(_spaces.GetValueOrDefault(chat)!=folder) throw new OperationCanceledException();
                string current="";
                try
                {
                    await Task.Run(()=>folder.ReturnAndPause(download?plan:null,(i,name)=>
                    {
                        current=DriveClient.Display(Path.GetFileName(name),48);
                        job.Report(T("Скачано {0} из {1}",i-1,plan!.Remote.Length)+"\n"+current);
                    },()=>
                    {
                        job.Token.ThrowIfCancellationRequested();
                        current="";
                        return settings.Remove(profile,chat);
                    }));
                }
                catch(Exception ex) when(current.Length>0 && ex is not OperationCanceledException)
                {
                    Notify(current+"\n"+T(ErrorMessage(ex)),InfoBarSeverity.Error,T("Облако подключено"));
                    throw;
                }
                if(_space==folder) ResetCloudView();
                _spaces.Remove(chat);
                ForgetBusy(chat);
                await folder.StopAsync();
            }
            else
            {
                if(!_pendingSpaces.ContainsKey(chat) || _spaces.ContainsKey(chat)) throw new OperationCanceledException();
                await settings.Remove(profile,chat);
            }
            _pendingSpaces.Remove(chat);
            PlanRecovery();
            RefreshTray();
            UpdateAccount();
            Filter();
            if(download && folder is {SelectedFolder:true}) await Task.Run(folder.MakeLocal);
            Notify(download?"Папка отключена. Файлы доступны на ПК.":"Чтобы открыть облачные файлы, снова подключите эту папку в том же чате.",InfoBarSeverity.Informational);
        });
    }

    private static string SourceTotal(long files,long bytes)
    {
        var size=DriveFile.Bytes(bytes);
        if(files==1) return T("1 файл, {0}",size);
        string label=files%100 is 11 or 12 or 13 or 14 ? "{0} файлов, {1}" :
            (files%10) switch {1=>"{0} файл, {1}",2 or 3 or 4=>"{0} файла, {1}",_=>"{0} файлов, {1}"};
        return T(label,files,size);
    }

    private ContentDialog SpaceConsent(Target target,string path,bool wholeChat,(long Files,long Bytes)? total=null)
    {
        var panel=new StackPanel{Spacing=8};
        if(Test) panel.Children.Add(Note(Network,true));
        var title=TargetOption.Caption(target);
        bool duplicate=_targets.Any(t=>t.Id!=target.Id &&
            string.Equals(TargetOption.Caption(t),title,StringComparison.OrdinalIgnoreCase));
        var chat=DialogRow("\uE716",duplicate ? title+target.Identity : title);
        var identity=Destination(target);
        ToolTipService.SetToolTip(chat,identity);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chat,identity);
        var folder=DialogRow("\uE8B7",path,total is {} all ? SourceTotal(all.Files,all.Bytes) : null,
            path:true,bold:!wholeChat);
        panel.Children.Add(wholeChat ? chat : folder);
        panel.Children.Add(wholeChat ? folder : chat);
        var divider=DialogDivider();
        divider.Margin=new Thickness(0,8,0,6);
        panel.Children.Add(divider);
        bool topic=target.TopicId>0;
        var more=new StackPanel{Spacing=8};
        string question,action;
        if(wholeChat)
        {
            question=topic ? "Подключить тему?" : "Подключить весь чат?";
            action=topic ? "Подключить тему" : "Подключить чат";
            panel.Children.Add(Note(T(topic ? "Правки отправляются в тему автоматически." : "Правки отправляются в чат автоматически.")));
            panel.Children.Add(Note(T("Новые файлы добавляйте вручную.")));
            more.Children.Add(SecondaryText(T(topic ? "В Проводнике появятся документы темы. Исходная папка не изменится." :
                "В Проводнике появятся все документы чата. Исходная папка не изменится.")));
            more.Children.Add(SecondaryText(T("При чтении NoTFS скачает файл целиком. Нужны интернет и запущенный NoTFS.")));
            more.Children.Add(SecondaryText(T("Участники увидят ваши правки. При следующем запуске NoTFS подключит папку снова.")));
        }
        else
        {
            question=total==null ? "Снова подключить папку?" : "Режим облака";
            action=total==null ? "Подключить папку" : "Отправить и освободить место";
            panel.Children.Add(Note(T("Участники увидят файлы, пути и правки.")));
            if(total!=null) panel.Children.Add(Note(T("После проверки Windows освободит место.")));
            panel.Children.Add(SecondaryText(T("Для открытия нужны интернет и запущенный NoTFS.")));
            more.Children.Add(SecondaryText(T("NoTFS сам отправляет новые файлы и правки. Исключённые файлы останутся на ПК.")));
            more.Children.Add(SecondaryText(T("Папка подключится при следующем запуске. Чтобы остановить отправку, отключите режим облака.")));
            more.Children.Add(SecondaryText(T(HistoryHint)));
        }
        panel.Children.Add(new Expander
        {
            Header=T("Подробнее"),Content=more,MinHeight=36,Margin=new Thickness(0,8,0,0),Padding=new Thickness(12),
            HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch
        });
        var dialog=QuestionDialog(question,panel,action,394);
        // Keep Enter on Cancel. A safe default need not draw more attention than the action.
        foreach(var controls in Application.Current.Resources.MergedDictionaries.OfType<XamlControlsResources>())
        foreach(var entry in controls.ThemeDictionaries)
        {
            if(entry.Value is not ResourceDictionary theme || !theme.ContainsKey("ButtonBackground")) continue;
            var colors=new ResourceDictionary();
            foreach(string part in new[]{"Background","Foreground","BorderBrush"})
                foreach(string state in new[]{"","PointerOver","Pressed"})
                    colors["AccentButton"+part+state]=theme["Button"+part+state];
            dialog.Resources.ThemeDictionaries[entry.Key]=colors;
        }
        if(total!=null) dialog.PrimaryButtonStyle=(Style)Application.Current.Resources["CloudUpload"];
        return dialog;
    }

    private async Task<bool> ConfirmSpace(string path,bool reconnect)
    {
        var target=_destination;
        (long Files,long Bytes)? total=null;
        if(!reconnect)
        {
            Progress.Visibility=Visibility.Visible;
            total=await Task.Run(()=>CloudFolder.RequireLocalSource(path));
            if(!target.SameDestination(_destination)) return false;
        }
        Progress.Visibility=Visibility.Collapsed;
        var result=await SpaceConsent(target,path,false,total).ShowAsync();
        Progress.Visibility=Visibility.Visible;
        return result==ContentDialogResult.Primary && !App.Smoke && !App.Preview && target.SameDestination(_destination);
    }

    private string ResumeMarker=>Path.Combine(PreferencesDirectory,Test?"background-test.active":"background.active");
    private void SaveResumeMarker()
    {
        try { Directory.CreateDirectory(PreferencesDirectory); File.WriteAllText(ResumeMarker,"1"); }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { Notify(ErrorMessage(ex),InfoBarSeverity.Error); }
    }

    internal void ResumeOnLaunch()
    {
        _resumeLogin=(SettingsStore.Folders(Test).AutoStart || File.Exists(TreeAutoStart) ||
            (_background || _signIn) && File.Exists(ResumeMarker)) && (SettingsStore.HasSaved || Credentials.EnvironmentPair()!=null);
        PlanRecovery();
        if(_resumeLogin && !_transfers.Blocked)
            DispatcherQueue.TryEnqueue(()=>{
                if(_resumeLogin && !_quitting && _session==null && !_transfers.Blocked && !_confirming && !OpenDialog)
                    BeginLogin(this,new RoutedEventArgs());
            });
    }

    private bool _spaceStoreUnavailable;
    private bool SpaceRecoveryNeeded=>_spaceStoreUnavailable || _pendingSpaces.Count!=0;

    private async Task<CloudBindings.Binding[]> ReadSpaces(DriveClient owner)
    {
        string profile=Profile;
        CloudBindings.Binding? saved;
        try { saved=await SettingsStore.Folders(Test).Load(profile); }
        catch
        {
            if(owner==_client && _session!=null && Profile==profile) _spaceStoreUnavailable=true;
            throw;
        }
        if(owner!=_client || _session==null || Profile!=profile || _stopping || _quitting)
            throw new OperationCanceledException();
        _spaceStoreUnavailable=false;
        var bindings=(saved?.All()??[]).Where(b=>!_spaces.ContainsKey(b.Chat)).Reverse().ToArray();
        foreach(var b in bindings) _pendingSpaces[b.Chat]=b;
        return bindings;
    }

    private bool CanRetrySpace(DriveClient owner,CloudBindings.Binding b)=>
        owner==_client && _session!=null && b.Profile==Profile && !_stopping && !_quitting && !_visualsClosed &&
        !_transfers.Blocked && !_busy && !_confirming && !OpenDialog && _pendingSpaces.GetValueOrDefault(b.Chat)==b &&
        !_spaces.ContainsKey(b.Chat) && !_folders.ContainsKey(b.Chat) && !_syncRules.ContainsKey(b.Chat) && !_removing.Contains(b.Chat);

    private async Task RetrySpaces(DriveClient owner,Func<CloudBindings.Binding,Target,Task> mount)
    {
        if(_spaceStoreUnavailable)
        {
            try { await ReadSpaces(owner); }
            catch { return; }
        }
        foreach(var b in _pendingSpaces.Values.ToArray())
        {
            if(!CanRetrySpace(owner,b) || !Directory.Exists(b.Root)) continue;
            try
            {
                var target=await owner.CheckCloudTargetAsync(b.Chat);
                if(CanRetrySpace(owner,b)) await mount(b,target);
            }
            catch(Exception) { /* Keep the binding. The recovery timer backs off. */ }
        }
    }

    private async Task<bool> ResumeSpace()
    {
        if(App.Preview || App.Smoke) return false;
        bool selected=false;
        try
        {
            var bindings=await ReadSpaces(Client);
            // A cold TDLib session may not know chat_lists until getChats has run.
            if(bindings.Any(b=>b.Chat<0) && !Client.DirectoryLoaded) await WarmDirectory(Client);
            foreach(var b in bindings)
            {
                if(_folders.ContainsKey(b.Chat)) continue;
                try
                {
                    await SwitchChatAsync(b.Chat);
                    selected=true;
                    if(!Directory.Exists(b.Root)) throw new DirectoryNotFoundException();
                    await ConnectSpace(b.Selected ? b.Root : null,b);
                }
                catch(Exception) { /* Keep this permission for a later retry. */ }
            }
            if(_pendingSpaces.Count==0) return selected;
        }
        catch(Exception) { /* Do not replace an unreadable permission set. */ }
        finally { PlanRecovery(); RefreshTray(); }
        UpdateAccount();
        Notify("Автоподключение приостановлено. Проверьте папку и доступ к чату.",InfoBarSeverity.Warning);
        return selected;
    }

    private async Task ConnectSpace(string? selected,CloudBindings.Binding? saved=null,Target? deferred=null)
    {
        if(deferred!=null && (saved==null || !CanRetrySpace(Client,saved))) throw new OperationCanceledException();
        if(selected!=null && FolderSafety.SourceOnly(selected)) throw new InvalidOperationException(FolderSafety.ReadOnly);
        if(deferred==null && !DestinationActive) throw new InvalidOperationException(AccessChanged);
        if(_syncRules.ContainsKey(deferred?.Id??_destination.Id))
            throw new InvalidOperationException("Сначала остановите синхронизацию папки в этом чате.");
        bool removed=false;
        if(selected!=null && saved==null && _folder==null && !CloudNative.IsCloudPath(selected))
        {
            FolderSafety.Require(selected);
            CheckFolder(selected,convert:true);
            if(await ChooseStorage(selected,approved:state=>removed=state=="removed") is not {} storage) return;
            UseStorage(storage);
        }
        var target=deferred??_destination;
        var owner=Client;
        string profile=Profile;
        if(_removing.Contains(target.Id)) throw new InvalidOperationException("Дождитесь окончания операции.");
        if(!target.CanWrite) throw new InvalidOperationException(target.Closed?ClosedTopic:TopicRequired);
        if(deferred==null) Progress.Visibility=Visibility.Collapsed;
        string scope=profile+"-"+target.Id.ToString(System.Globalization.CultureInfo.InvariantCulture).TrimStart('-');
        string path=selected ?? Path.Combine(SpaceRoot,scope);
        bool resume=saved!=null;
        if(selected!=null) FolderSafety.Require(path);
        CheckFolder(path,convert:true,chat:target.Id);
        if(saved!=null && (saved.Chat!=target.Id || saved.Profile!=profile || saved.Root!=path)) throw new InvalidDataException();
        bool reconnect=false;
        if(selected!=null)
        {
            if(!ExplorerIntegration.LocalPath(path) || Inside(SpaceRoot,path) || Inside(path,SpaceRoot))
                throw new InvalidOperationException("Выберите папку вне TFS Cloud.");
            var normalized=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant();
            scope+="-local-"+Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalized)))[..16];
            var index=Path.Combine(PreferencesDirectory,$"cloud-{scope}.json");
            reconnect=File.Exists(index) || File.Exists(index+".recovery");
            if(!resume)
            {
                using var pin=CloudNative.LockRoot(path);
                var selectedChat=_destination.Id;
                if(!await ConfirmSpace(path,reconnect) || _destination.Id!=selectedChat) return;
                if(removed) await Client.ReconnectFolder(path,selectedChat);
                if(!reconnect) await Client.CompareAsync(path,selectedChat);
                if(_destination.Id!=selectedChat) return;
            }
        }
        else if(!resume)
        {
            var chosen=_destination;
            if(await SpaceConsent(chosen,path,true).ShowAsync()!=ContentDialogResult.Primary ||
                App.Preview || App.Smoke || !chosen.SameDestination(_destination)) return;
            Progress.Visibility=Visibility.Visible;
        }
        var store=new DriveClient.CloudStore(owner,target.Id,Test);
        var queue=DispatcherQueue;
        long limit=checked(_session!.Limit*4096);
        CloudFolder? current=null;
        void StatusChanged(Exception? failure)
        {
            queue.TryEnqueue(()=>
            {
                if(_space!=current || current==null || failure is UnconfirmedUpload ||
                    failure==null && current.NeedsAttention) return;
                if(failure==null) Notify("Новая версия проверена в Telegram.");
                else Notify(failure is InvalidOperationException && Locale.Known(failure.Message)
                    ? failure.Message : Failure,InfoBarSeverity.Warning);
            });
        }
        try
        {
            await Task.Run(async ()=>
            {
                using var savedRoot=saved?.LockSavedRoot();
                if(selected!=null)
                {
                    current=new CloudFolder(path,PreferencesDirectory,scope,store,limit,StatusChanged,true,resume);
                    return;
                }
                var parent=Directory.CreateDirectory(ExplorerIntegration.Root);
                if(parent.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
                if(Directory.CreateDirectory(SpaceRoot).Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
                current=new CloudFolder(path,PreferencesDirectory,scope,store,limit,StatusChanged,false,resume);
                await current.Refresh();
            });
            current!.SetFreeInterval(saved?.FreeMinutes??0);
            if(deferred!=null)
            {
                // A background retry may race with sign-out or explicit
                // detachment. Never recreate the saved permission here.
                if(!CanRetrySpace(owner,saved!)) throw new OperationCanceledException();
                CheckFolder(path,convert:true,chat:target.Id);
            }
            else await SettingsStore.Folders(Test).Put(new(profile,target.Id,path,selected!=null,
                FreeMinutes:current.FreeMinutes,Identity:current.RootId));
        }
        catch
        {
            current?.Dispose();
            throw;
        }
        bool visible=_destination.Id==target.Id;
        if(visible) ResetCloudView();
        _pendingSpaces.Remove(target.Id);
        _spaces.Add(target.Id,current!);
        if(visible && _folder!=null) StopSync();
        AttachWaits(target,path,current);
        if(deferred!=null)
        {
            UpdateTarget(target);
            RebuildSidebar();
            _=RefreshExplorerFolders(force:true);
        }
        else
        {
            RememberTarget();
            ResetComparison();
            _backupsOnly=false;
        }
        PlanRecovery();
        RefreshTray();
        if(visible) { UpdateAccount(); Filter(); }
        current!.AttentionChanged+=()=>queue.TryEnqueue(()=>CloudAttentionChanged(target.Id,current));
        current.VersionVerified+=entry=>queue.TryEnqueue(()=>
        {
            if(_space!=current) return;
            var doc=entry.Doc;
            // Publish confirmed siblings immediately. A subsequent ISO can
            // occupy the TDLib command queue for several minutes.
            if(current!.SelectedFolder && !_busy && _query.Length==0)
            {
                if(_files.Any(f=>f.Id==doc.Id)) return;
                var file=new DriveFile(doc.Id,doc.Name,doc.Size,doc.Date,doc.Mine)
                {
                    Version=doc.Version,Root=doc.Root,Parent=doc.Parent,Digest=doc.Digest,
                    Tree=Path.GetFileName(current.Root)+"/"+entry.Name
                };
                _files.Insert(0,file);
                Filter(keepPosition:true);
                _=IndexFiles(_destination,[file]);
            }
            else _verifiedVersions.Add(doc.Id);
        });
        current.Transferring+=(name,sending)=>queue.TryEnqueue(()=>
        {
            if(_space!=current) return;
            var leaf=Path.GetFileName(name);
            if(leaf.Length>34) leaf=leaf[..17]+"…"+leaf[^15..];
            SyncStatus.Text=name.Length>0
                ? WithName(sending?"Отправляется":"Проверка",DriveClient.Display(leaf))
                : CloudSummary(current!);
            ToolTipService.SetToolTip(SyncStatus,name.Length>0?DriveClient.Display(name,1024):null);
        });
        current.FileBusy+=(name,entry,schedule)=>queue.TryEnqueue(()=>ReportBusy(target,path,name,current,entry,schedule));
        current.RenameFound+=file=>queue.TryEnqueue(()=>
        {
            if(_spaces.GetValueOrDefault(target.Id)==current && current.Renamed==file) WarnRenamed(file);
        });
        current.SuspendMonitoring(_transfers.Blocked);
        current.Start();
        if(visible)
        {
            TrackCloud();
            await PrimeStates(current);
        }
        if(!resume)
        {
            Notify(selected!=null ? T("Автозагрузка включена для папки «{0}»",Path.GetFileName(path)) : CloudSummary(current));
            if(selected!=null) await OpenSpace(current);
        }
    }

    private static async Task OpenSpace(CloudFolder folder)
    {
        if(!await Launcher.LaunchFolderAsync(await StorageFolder.GetFolderFromPathAsync(folder.Root)))
            throw new IOException();
    }
}
