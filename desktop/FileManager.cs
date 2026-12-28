using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace TfsDesktop;

public static class FileArtwork
{
    // The catalog has its own lock in the same 20 DIP icon column.
    public static string Document(string name, bool isBackup)
    {
        if (isBackup) return "";
        var glyph = Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".webp" or ".svg" or ".heic" => Symbol.Pictures,
            ".mp3" or ".wav" or ".ogg" or ".opus" or ".m4a" or ".flac" => Symbol.MusicInfo,
            ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" => Symbol.Video,
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" => Symbol.Folder,
            _ => Symbol.Document
        };
        return char.ConvertFromUtf32((int)glyph);
    }
}

public sealed partial class MainWindow
{
    private readonly ObservableCollection<TargetOption> _sidebarRows = [];
    private long? _highlightedChat;

    private void ClearSelection(object sender, RoutedEventArgs args)
    {
        Files.SelectedIndex = -1;
        Files.Focus(FocusState.Programmatic);
    }

    private void SelectionKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Escape || Selected == null) return;
        args.Handled = true;
        ClearSelection(sender, args);
    }

    private bool _backupsOnly;
    private void SelectSection(object sender,RoutedEventArgs args)
    {
        _backupsOnly=ReferenceEquals(sender,BackupsTab);
        Filter();
    }

    private void UpdateSection()
    {
        FilesMark.Visibility=VisibleIf(!_backupsOnly);
        BackupsMark.Visibility=VisibleIf(_backupsOnly);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(FilesTab,_backupsOnly ? "" : T("Выбрано"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(BackupsTab,_backupsOnly ? T("Выбрано") : "");
        // Both commands share one fixed-width slot. Hide the old command first.
        (_backupsOnly ? UploadButton : BackupButton).Visibility = Visibility.Collapsed;
        (_backupsOnly ? BackupButton : UploadButton).Visibility = Visibility.Visible;
        UpdateFolderHint();
    }

    private void ShowFolderHint()
    {
        bool visible=_showTips && !string.IsNullOrEmpty(SectionHint.Text);
        SectionHint.Visibility=VisibleIf(visible && !_compact);
        ToolTipService.SetToolTip(FileCount,visible && _compact ? SectionHint.Text : null);
    }

    private void UpdateFolderHint()
    {
        if(_folder is {} path && !_backupsOnly)
        {
            var item=new ScheduleItem(_destination,path,_syncRules.GetValueOrDefault(_destination.Id));
            SectionHint.Text=AttachedBackup(item) is {} full ? BackupStatus(full) : DriveClient.Display(path);
        }
        else SectionHint.Text=_backupsOnly ? T("Выберите копию и нажмите «Восстановить».") :
            _comparisonFolder!=null ? T("Сравнение с открытым чатом. Файлы не отправляются.") :
            _space!=null ? T("Файлы скачиваются при открытии.") : "";
        ShowFolderHint();
    }

    private long? _creatingBackup;
    private TargetOption SidebarOption(Target target)
    {
        var id=target.Id;
        var (glyph,label)=_creatingBackup==id ? ("\uE72E",T("Создаём архив…")) :
            _spaces.GetValueOrDefault(id) is {NeedsAttention:true} ? ("\uE7BA",T("Требуется решение")) :
            _spaces.ContainsKey(id) ? ("\uE753",T("Облако подключено")) :
            _pendingSpaces.ContainsKey(id) ? ("\uE7BA",T("Вернуть подключение")) :
            MassPaused(id) ? ("\uE769",T("Приостановлено")) :
            _folders.ContainsKey(id) ? ("\uE895",T("Синхронизация включена")) : ("","");
        return new(target,id==_destination.Id){ModeGlyph=glyph,ModeLabel=label};
    }

    private void RebuildSidebar()
    {
        var options = UsedTargets().Where(t => t.Allowed).DistinctBy(t => t.Id)
            .OrderBy(t => t.Id != 0)
            .Select(SidebarOption).ToArray();
        SidebarChats.ItemsSource ??= _sidebarRows;
        // Keep unchanged ListView containers alive during background refreshes.
        for (int i = 0; i < options.Length; i++)
        {
            var next = options[i];
            if (i >= _sidebarRows.Count) _sidebarRows.Add(next);
            else if (_sidebarRows[i].Target != next.Target || _sidebarRows[i].Name != next.Name ||
                     _sidebarRows[i].ModeLabel!=next.ModeLabel || _sidebarRows[i].Mark != next.Mark || _sidebarRows[i].SelectionLabel != next.SelectionLabel)
                _sidebarRows[i] = next;
        }
        while (_sidebarRows.Count > options.Length) _sidebarRows.RemoveAt(_sidebarRows.Count - 1);
        if (Manager.Visibility == Visibility.Visible && _highlightedChat != _destination.Id &&
            _sidebarRows.FirstOrDefault(row => row.Mark == Visibility.Visible) is { } current)
        {
            _highlightedChat = current.Target.Id;
            SidebarChats.ScrollIntoView(current);
        }
    }

    private async void SidebarClicked(object sender, ItemClickEventArgs args)
    {
        CloseChats();
        if (_busy || args.ClickedItem is not TargetOption option) return;
        if(option.Target.Id==_destination.Id && !option.Target.WholeForum) { ShowFolderDecision(); return; }
        // A saved shortcut never grants access. Resolve the current allowed
        // target again just as the group picker does.
        if (_targets.FirstOrDefault(t => t.Allowed && option.Target.Id == t.Id) is { } target)
            await ChangeTargetAsync(target);
    }
}
