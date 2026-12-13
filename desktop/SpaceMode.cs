using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StorageFolder=Windows.Storage.StorageFolder;
using Launcher=Windows.System.Launcher;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private CloudFolder? _space;
    private static string SpaceRoot => Path.Combine(ExplorerIntegration.Root,"TFS Cloud");
    private const string StopFirst="Сначала отключите экономию места в боковой панели.";
    private const string Failure="Не удалось синхронизировать файл. Локальные правки сохранены. Повторите проверку.";

    private void EnsureSpaceCanSwitch()
    {
        if(_space!=null) throw new InvalidOperationException(StopFirst);
    }
    private void StopSpace()
    {
        var current=_space;
        _space=null;
        _cloudTimer?.Stop();
        _cloudTimer=null;
        _cloudState.Clear();
        _verifiedVersions.Clear();
        current?.Dispose();
        if(current!=null) UpdateAccount();
    }

    private void UpdateSpaceLabel()
    {
        if(SpaceLabel!=null) SpaceLabel.Text=T(_space==null?"Экономия места":"Облако подключено");
    }

    private async void SpaceClick(object sender,RoutedEventArgs e)
    {
        if(_busy || _session==null) return;
        if(_space is not {} folder)
        {
            if((_folder ?? _comparisonFolder) is {} selected)
                await Run("Экономия места",()=>ConnectSpace(selected));
            else
            {
                var choices=new MenuFlyout();
                AddMenu(choices,"Выбрать папку…",()=>Run("Экономия места",async ()=>
                {
                    if(await PickFolderAsync() is {} path) await ConnectSpace(path);
                }));
                AddMenu(choices,"Отдельная папка TFS Cloud",()=>Run("Экономия места",()=>ConnectSpace(null)));
                choices.ShowAt(SpaceButton);
            }
            return;
        }
        var menu=new MenuFlyout();
        void Add(string text,Func<Task> action)
        {
            var item=new MenuFlyoutItem{Text=T(text),FlowDirection=Manager.FlowDirection};
            item.Click+=async (_,_)=>{ if(_space==folder) await Run(text,action); };
            menu.Items.Add(item);
        }
        Add("Открыть папку",()=>OpenSpace(folder));
        Add("Проверить изменения",async ()=>
        {
            await Task.Run(()=>folder.Scan());
            await Task.Run(()=>folder.Refresh());
            _cloudPagingFailed=false;
            await LoadPage(false);
            Notify(T("Файлов в облачной папке — {0}",folder.Count));
        });

        Add("Освободить место",async ()=>
        {
            Progress.Visibility=Visibility.Collapsed;
            var panel=new StackPanel{Spacing=10};
            panel.Children.Add(PathText(folder.Root));
            panel.Children.Add(Note(T("TFS повторно скачает открытые ранее документы для проверки. Совпадающие копии останутся доступны по сети. Закреплённые файлы останутся на диске.")));
            var dialog=FolderDialog("Освободить место",panel,"Освободить место");
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary) return;
            Progress.Visibility=Visibility.Visible;
            int count=await Task.Run(()=>folder.Scan(true));
            Notify(T("Освобождено файлов — {0}",count));
        });

        Add("Отключить папку",()=>
        {
            SettingsStore.Disconnect(Test);
            StopSpace();
            Filter();
            Notify("Чтобы открыть облачные файлы, снова подключите эту папку в том же чате.",InfoBarSeverity.Informational);
            return Task.CompletedTask;
        });
        menu.ShowAt(SpaceButton);
    }

    private async Task<bool> ConfirmSpace(string path,bool reconnect)
    {
        Progress.Visibility=Visibility.Collapsed;
        var panel=new StackPanel{Spacing=10};
        panel.Children.Add(Note(TargetLabel(_destination),true));
        panel.Children.Add(PathText(path));
        panel.Children.Add(Note(T("TFS отправит файлы из этой папки и подпапок. Участники чата увидят их содержимое и пути.")));
        if(!reconnect)
        {
            panel.Children.Add(Note(T("После проверки копии в Telegram Windows освободит место. Файлы останутся видны здесь и скачаются при открытии.")));
        }
        panel.Children.Add(Note(T("Новые файлы и правки отправляются автоматически, пока TFS открыт.")));
        panel.Children.Add(Note(T("При следующем запуске TFS подключит эту папку. Чтобы остановить отправку, выберите «Отключить папку».")));
        var dialog=FolderDialog("Экономия места",panel,reconnect ? "Подключить папку" : "Отправить и освободить");
        var result=await dialog.ShowAsync();
        Progress.Visibility=Visibility.Visible;
        return result==ContentDialogResult.Primary && !App.Smoke && !App.Preview;
    }

    internal void ResumeOnLaunch()
    {
        if(SettingsStore.HasBinding(Test) && (SettingsStore.HasSaved || Credentials.EnvironmentPair()!=null))
            DispatcherQueue.TryEnqueue(()=>BeginLogin(this,new RoutedEventArgs()));
    }

    private async Task<bool> ResumeSpace()
    {
        if(App.Preview || App.Smoke || !SettingsStore.HasBinding(Test)) return false;
        try
        {
            var saved=await SettingsStore.LoadBinding(Profile,Test);
            if(saved==null) return false;
            var target=_targets.FirstOrDefault(t=>t.Allowed && t.Id==saved.Chat)
                ?? throw new InvalidOperationException(AccessChanged);
            await SwitchChatAsync(target);
            if(_destination.Id!=saved.Chat || !Directory.Exists(saved.Root)) throw new IOException();
            await ConnectSpace(saved.Selected ? saved.Root : null,saved);
            return true;
        }
        catch(Exception)
        {
            Notify("Автоподключение приостановлено. Проверьте папку и доступ к чату.",InfoBarSeverity.Warning);
            return false;
        }
    }

    private async Task ConnectSpace(string? selected,SettingsStore.Binding? saved=null)
    {
        if(!DestinationActive) throw new InvalidOperationException(AccessChanged);
        Progress.Visibility=Visibility.Collapsed;
        string scope=Profile+"-"+_destination.Id.ToString(System.Globalization.CultureInfo.InvariantCulture).TrimStart('-');
        string path=selected ?? Path.Combine(SpaceRoot,scope);
        bool resume=saved!=null;
        if(saved!=null && (saved.Chat!=_destination.Id || saved.Profile!=Profile || saved.Root!=path)) throw new InvalidDataException();
        bool reconnect=false;
        if(selected!=null)
        {
            if(!ExplorerIntegration.LocalPath(path) || Inside(SpaceRoot,path) || Inside(path,SpaceRoot))
                throw new InvalidOperationException("Выберите папку вне TFS Cloud.");
            var normalized=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant();
            scope+="-local-"+Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalized)))[..16];
            reconnect=File.Exists(Path.Combine(PreferencesDirectory,$"cloud-{scope}.json"));
            if(!resume && !await ConfirmSpace(path,reconnect)) return;
            if(!resume && !reconnect) await Client.CompareAsync(path,_destination.Id);
            StopSync();
        }
        else if(!resume)
        {
            var panel=new StackPanel{Spacing=12};
            panel.Children.Add(Note(Destination(),true));
            panel.Children.Add(Note(T("Освобождает место только в облачной папке TFS. Исходная папка на ПК не изменится.")));
            panel.Children.Add(Note(T("В Проводнике появятся ваши документы из этого чата. При открытии TFS скачает файл целиком.")));
            panel.Children.Add(Note(T("Правки автоматически отправляются в этот чат новой версией. Участники видят содержимое."),true));
            panel.Children.Add(Note(T("TFS подключит эту папку при запуске. Для новых файлов используйте «Загрузить».")));
            panel.Children.Add(PathText(path));
            var dialog=FolderDialog("Экономия места",panel,"Подключить папку");
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary || App.Preview || App.Smoke) return;
            Progress.Visibility=Visibility.Visible;
        }
        var store=new DriveClient.CloudStore(Client,_destination.Id,Test);
        var queue=DispatcherQueue;
        long limit=checked(_session!.Limit*4096);
        CloudFolder? current=null;
        void StatusChanged(Exception? failure)
        {
            queue.TryEnqueue(()=>
            {
                if(_space!=current || current==null) return;
                if(failure==null) Notify("Новая версия проверена в Telegram.");
                else Notify(failure is InvalidOperationException && Locale.Known(failure.Message)
                    ? failure.Message : Failure,InfoBarSeverity.Warning);
            });
        }
        try
        {
            await Task.Run(async ()=>
            {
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
            if(!resume) await SettingsStore.SaveBinding(new(Profile,_destination.Id,path,selected!=null),Test);
        }
        catch
        {
            current?.Dispose();
            throw;
        }
        _space=current!;
        ResetComparison();
        _backupsOnly=false;
        UpdateAccount();
        Filter();
        _space.VersionVerified+=entry=>queue.TryEnqueue(()=>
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
                    Tree=Path.GetFileName(current.Root)+"/"+entry.Name
                };
                _files.Insert(0,file);
                Filter();
                _=IndexFiles(_destination,[file]);
            }
            else _verifiedVersions.Add(doc.Id);
        });
        _space.Transferring+=(name,sending)=>queue.TryEnqueue(()=>
        {
            if(_space!=current) return;
            var leaf=Path.GetFileName(name);
            if(leaf.Length>34) leaf=leaf[..17]+"…"+leaf[^15..];
            SyncStatus.Text=name.Length>0
                ? T(sending?"Отправляется":"Проверка")+" · "+DriveClient.Display(leaf)
                : T("Файлов в облачной папке — {0}",current!.Count);
            ToolTipService.SetToolTip(SyncStatus,name.Length>0?DriveClient.Display(name,1024):null);
        });
        _space.Start();
        TrackCloud();
        Notify(selected!=null ? T("Автозагрузка включена · {0}",Path.GetFileName(path)) : T("Файлов в облачной папке — {0}",_space.Count));
        if(!resume) await OpenSpace(_space);
    }

    private static async Task OpenSpace(CloudFolder folder)
    {
        if(!await Launcher.LaunchFolderAsync(await StorageFolder.GetFolderFromPathAsync(folder.Root)))
            throw new IOException();
    }
}
