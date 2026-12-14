using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using static TfsDesktop.Locale;

namespace TfsDesktop;

public sealed record VersionItem(string Number, string Date, string Size, string Status, bool Bookmarked)
{
    public string BookmarkLabel => T("В закладках");
    public string Description => $"{T("Версия")} {Number}, {Date}, {Size}" +
        (Status.Length > 0 ? ", " + Status : "") + (Bookmarked ? ", " + BookmarkLabel : "");
    public override string ToString() => Description;
}

public sealed partial class VersionDialog : ContentDialog
{
    internal bool OpenRequested { get; private set; }
    internal ListView Versions => Rows;

    internal VersionDialog(DriveFile[] versions, HashSet<long> pins, Action savePins, Action<Exception> warning)
    {
        InitializeComponent();
        Title = T("История версий");
        PrimaryButtonText = T("Восстановить");
        SecondaryButtonText = T("Скачать копию");
        CloseButtonText = T("Закрыть");
        var file = versions[0];
        DocumentIcon.Glyph = FileArtwork.Document(file.Name, file.IsBackup);
        FileName.Text = file.DisplayName;
        Folder.Text = Path.GetDirectoryName(file.DisplayPath) ?? "";
        Folder.Visibility = Folder.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(FileName, file.DisplayPath);
        ToolTipService.SetToolTip(Folder, Folder.Text);
        VersionHeader.Text = T("Версия");
        DateHeader.Text = T("Дата");
        SizeHeader.Text = T("Размер");
        StatusHeader.Text = T("Статус");
        OpenLabel.Text = T("Открыть");
        Hint.Text = T("Версии хранятся в Telegram. Закладки видны только на этом компьютере.");
        AutomationProperties.SetName(Rows, T("История версий"));
        AutomationProperties.SetName(OpenButton, OpenLabel.Text);

        void Select()
        {
            int i = Rows.SelectedIndex;
            IsPrimaryButtonEnabled = i > 0;
            IsSecondaryButtonEnabled = BookmarkButton.IsEnabled = i >= 0;
            OpenButton.IsEnabled = i >= 0 && !versions[i].Restricted;
            bool bookmarked = i >= 0 && pins.Contains(versions[i].Id);
            BookmarkText.Text = T(bookmarked ? "Убрать закладку" : "В закладки");
            BookmarkIcon.Glyph = bookmarked ? "\uE735" : "\uE734";
            AutomationProperties.SetName(BookmarkButton, BookmarkText.Text);
        }
        void Populate(int index)
        {
            Rows.ItemsSource = versions.Select((v,i) => new VersionItem((versions.Length-i).ToString(), v.DateLabel, v.SizeLabel,
                i == 0 ? T("Текущая") : "", pins.Contains(v.Id))).ToArray();
            Rows.SelectedIndex = index;
            Select();
        }
        Rows.SelectionChanged += (_,_) => Select();
        BookmarkButton.Click += (_,_) =>
        {
            int i = Rows.SelectedIndex;
            if (i < 0) return;
            long id = versions[i].Id;
            bool added = pins.Add(id);
            if (!added) pins.Remove(id);
            try { savePins(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (added) pins.Remove(id); else pins.Add(id);
                warning(e);
                return;
            }
            Populate(i);
            Rows.ScrollIntoView(Rows.SelectedItem);
        };
        Populate(0);
    }

    private void OpenSelected(object sender, RoutedEventArgs args)
    {
        OpenRequested = true;
        Hide();
    }
}
