using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace TfsDesktop;

// Display-only snapshot for an open flyout. Telegram IDs, not filtered row
// indexes or titles, identify the requested destination.
public sealed class TargetOption
{
    internal Target Target { get; }
    public string Name { get; }
    public string FullName => Name+Target.Identity;
    public string Glyph => Target.Kind=="private_channel" ? "\uE789" : char.ConvertFromUtf32((int)(Target.Id == 0 ? Symbol.Bookmarks : Symbol.People));
    public string ModeGlyph {get; init;}="";
    public string ModeLabel {get; init;}="";
    public string SelectionLabel { get; }
    public Visibility Mark { get; }

    internal TargetOption(Target target, bool selected)
    {
        Target = target;
        Name = Caption(target);
        SelectionLabel = selected ? Locale.T("Выбрано") : "";
        Mark = selected ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static string Caption(Target target) => target.Id==0 ? Locale.T("Избранное") :
        target.TopicName is {} topic ? Locale.T("{0}, тема «{1}»",DriveClient.Display(target.Title,128),DriveClient.Display(topic,128)) :
        target.DisplayName(256);

    public override string ToString() => Name;
}

public sealed partial class MainWindow
{
    private TargetOption[] _targetOptions = [];

    private void TargetPickerLoaded(object sender, RoutedEventArgs args) => UpdateTargetButton();

    private void UpdateTargetButton()
    {
        var current = new TargetOption(_destination, true);
        TargetGlyph.Glyph = current.Glyph;
        bool active = DestinationActive;
        bool writable=active && _destination.CanWrite;
        TopicButton.Visibility=VisibleIf(active && _destination.Forum);
        TopicButton.IsEnabled=!_busy;
        TopicLabel.Text=T("Темы");
        AutomationProperties.SetName(TopicButton,T(ChooseTopic));
        ToolTipService.SetToolTip(TopicButton,T(ChooseTopic));
        LocalFolderButton.IsEnabled=active && !_busy && (!_destination.WholeForum || _folder!=null);
        UploadButton.IsEnabled=writable && !_busy;
        ToolTipService.SetToolTip(UploadButton,!active || writable ? T("Загрузить") : T(_destination.Closed?ClosedTopic:TopicRequired));
        SpaceButton.IsEnabled=!_busy && (writable || _space!=null || _resumePending);
        BackupButton.IsEnabled = AddFolderButton.IsEnabled = !_busy;
        Manager.AllowDrop=writable;
        Search.IsEnabled=active;
        TargetTitle.Text = !active ? T("Выберите чат") : current.Name;
        TargetState.Text=active && (_destination.WholeForum || _destination.Closed)
            ? T(_destination.WholeForum ? AllTopics : "Закрыта") : "";
        TargetState.Visibility=VisibleIf(TargetState.Text.Length!=0);
        ToolTipService.SetToolTip(TargetTitle, active ? current.FullName : TargetTitle.Text);
    }

    private void PrepareTargets(object sender, object args)
    {
        ChooserPanel.FlowDirection = Manager.FlowDirection;
        ChooserPanel.Language = PageRoot.Language;
        var root = TargetPicker.XamlRoot.Size;
        ChooserPanel.Width = Math.Clamp(root.Width - 48, 180, 324);
        TargetRows.MaxHeight = 48 * Math.Clamp(Math.Floor(root.Height * .44 / 48), 2, 5);
        TargetSearch.PlaceholderText = T("Поиск групп и каналов");
        AutomationProperties.SetName(TargetSearch, TargetSearch.PlaceholderText);
        AutomationProperties.SetName(TargetRows, TargetSearch.PlaceholderText);
        NoTargets.Text = T("Чаты не найдены");
        CreateChatLabel.Text=T("Создать приватный чат");
        AutomationProperties.SetName(CreateChatButton,CreateChatLabel.Text);
        TargetSearch.Text = "";
        UpdateTargetRows();
    }

    private void UpdateTargetRows()
    {
        // Saved Messages is always pinned in the sidebar.
        _targetOptions = _targets.Where(t => t.Id < 0 && t.Allowed).DistinctBy(t => t.Id)
            .Select(t => new TargetOption(t, t.Id == _destination.Id)).ToArray();
        ShowMatchingTargets();
    }

    private void FocusTargetSearch(object sender, object args)
    {
        TargetSearch.Focus(FocusState.Programmatic);
        var selected = _targetOptions.FirstOrDefault(row => row.Target.Id == _destination.Id);
        if (selected is not null) TargetRows.ScrollIntoView(selected);
    }

    private void ClearTargets(object sender, object args)
    {
        _targetOptions = [];
        TargetRows.ItemsSource = null;
        TargetSearch.Text = "";
    }

    private void FilterTargets(object sender, TextChangedEventArgs args)
    {
        if (_targetOptions.Length > 0) ShowMatchingTargets();
    }

    private void ShowMatchingTargets()
    {
        string filter = TargetSearch.Text.Trim();
        var rows = filter.Length == 0 ? _targetOptions :
            _targetOptions.Where(row => row.FullName.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        TargetRows.ItemsSource = rows;
        TargetRows.Visibility = rows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        NoTargets.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (rows.Length > 0 && filter.Length > 0) TargetRows.ScrollIntoView(rows[0]);
    }

    private async Task ChooseTarget(TargetOption option)
    {
        TargetPopup.Hide();
        if (_busy || option.Target.Id == _destination.Id && !option.Target.WholeForum) return;
        var live = _targets.FirstOrDefault(t => t.Allowed && t.Id == option.Target.Id);
        if (live is not null)
        {
            await ChangeTargetAsync(live);
            if(_destination.Id==live.Id) RememberTarget();
        }
    }

    private async void TargetClicked(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is TargetOption row) await ChooseTarget(row);
    }

    private async void TargetKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape)
        {
            args.Handled = true;
            TargetPopup.Hide();
            return;
        }
        int count = TargetRows.Items.Count;
        if (count == 0) return;
        if (TargetSearch.FocusState != FocusState.Unfocused)
        {
            if (args.Key == VirtualKey.Enter)
            {
                args.Handled = true;
                var first = (TargetOption)TargetRows.Items[0];
                var current = string.IsNullOrWhiteSpace(TargetSearch.Text)
                    ? _targetOptions.FirstOrDefault(r => r.Target.Id == _destination.Id) : null;
                await ChooseTarget(current ?? first);
            }
            else if (args.Key is VirtualKey.Down or VirtualKey.Up)
            {
                args.Handled = true;
                int index = args.Key == VirtualKey.Down ? 0 : count - 1;
                TargetRows.ScrollIntoView(TargetRows.Items[index]);
                TargetRows.UpdateLayout();
                (TargetRows.ContainerFromIndex(index) as ListViewItem)?.Focus(FocusState.Keyboard);
            }
        }
        else if (args.Key == VirtualKey.Up &&
            TargetRows.ContainerFromIndex(0) is ListViewItem { FocusState: not FocusState.Unfocused })
        {
            args.Handled = true;
            TargetSearch.Focus(FocusState.Keyboard);
        }
        // Native ListView handles navigation and Enter/Space via ItemClick.
    }
}
