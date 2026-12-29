using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;

namespace TfsDesktop;

internal static class Locale
{
    internal static readonly string[] Codes = ["ru", "en", "fa", "zh-Hans"];
    private static readonly string FileName = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"TFS-Desktop","language.txt");
    private static readonly Dictionary<string,string[]> Text = Load();
    // Only built-in keys have ordinals. Never collect dynamic messages,
    // paths, names or formatted arguments from the translation boundary.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string,byte>? Used=
        App.Smoke ? new(StringComparer.Ordinal) : null;

    internal static void RecordCoverage()
    {
        if(Used==null) return;
        var seen=Text.Keys.Select((key,index)=>Used.ContainsKey(key)?index:-1).Where(i=>i>=0);
        App.Record($"Built-in labels {Used.Count}/{Text.Count}. Covered indices {string.Join(',',seen)}");
    }

    internal static bool HasDotSeparator(string text) =>
        text.IndexOfAny(['\u00B7','\u2022','\u2027','\u2219','\u22C5','\u25CF']) >= 0 ||
        text.Contains(" . ",StringComparison.Ordinal);

    private static Dictionary<string,string[]> Load()
    {
        var text = new Dictionary<string,string[]>();
        foreach (var name in new[] {"Labels","Translations","ManagerLabels","StorageLabels","CloudLabels","UpdateLabels","ScheduleLabels","ProxyLabels","JobLabels"})
        {
            using var input = new StreamReader(typeof(Locale).Assembly.GetManifestResourceStream($"TfsDesktop.{name}.txt")!);
            while (input.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (App.Smoke && HasDotSeparator(line))
                    throw new InvalidDataException($"Use separate fields instead of dot separators in {name}: {line}");
                var parts = line.Replace("\\n", "\n").Split('|');
                if (parts.Length != Codes.Length || parts.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException(line);
                text.Add(parts[0],parts);
            }
        }
        return text;
    }
    internal static int Current { get; private set; } = ReadLanguage();
    private static int ReadLanguage()
    {
        if(App.Smoke) return 0;
        try
        {
            var code=File.Exists(FileName) ? File.ReadAllText(FileName).Trim() : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            return Math.Max(0, Array.IndexOf(Codes, code == "zh" ? "zh-Hans" : code));
        }
        catch { return 0; }
    }
    internal static void Set(int index, bool save)
    {
        Current=index;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(Codes[index]);
        CultureInfo.CurrentUICulture = CultureInfo.CurrentCulture;
        if (save)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
            File.WriteAllText(FileName,Codes[index]);
        }
    }
    internal static bool Known(string s) => Text.ContainsKey(s);
    internal static string T(string key, params object[] values)
    {
        if(!Text.TryGetValue(key,out var row)) return values.Length==0?key:string.Format(CultureInfo.CurrentCulture,key,values);
        Used?.TryAdd(key,0);
        var template=row[Current];
        return values.Length==0 ? template : string.Format(CultureInfo.CurrentCulture,template,values);
    }
}

public sealed partial class MainWindow
{
    private static string T(string key, params object[] values) => Locale.T(key,values);
    private static string WithName(string label, string name) => T("{0} «{1}»",T(label),name);
    private readonly List<Action> _labels = [];
    // Capture static XAML labels once, before the first translation. Do not visit
    // file names, user input, chat names or generated item containers.
    private void CaptureLabels(FrameworkElement element)
    {
        void Label(string? key,Action<string> apply)
        {
            if (string.IsNullOrWhiteSpace(key) || !key.Any(c=>c is >= 'А' and <= 'я')) return;
            if (App.Smoke && !Locale.Known(key)) throw new InvalidDataException("Translation missing: "+key);
            _labels.Add(()=>apply(T(key)));
        }
        Label(AutomationProperties.GetName(element),v=>AutomationProperties.SetName(element,v));
        Label(ToolTipService.GetToolTip(element) as string,v=>ToolTipService.SetToolTip(element,v));
        switch (element)
        {
            case TextBlock block: Label(block.Text,v=>block.Text=v); break;
            case TextBox box: Label(box.PlaceholderText,v=>box.PlaceholderText=v); break;
            case PasswordBox pass:
                Label(pass.PlaceholderText,v=>pass.PlaceholderText=v);
                Label(pass.Header as string,v=>pass.Header=v);
                break;
            case SplitView { Pane: FrameworkElement pane, Content: FrameworkElement workspace }:
                CaptureLabels(pane);
                CaptureLabels(workspace);
                break;
            case Panel panel:
                foreach (var child in panel.Children.OfType<FrameworkElement>()) CaptureLabels(child);
                break;
            case Border { Child:FrameworkElement child }: CaptureLabels(child); break;
            case Viewbox { Child:FrameworkElement view }: CaptureLabels(view); break;
            case ContentControl control:
                if (control.Content is FrameworkElement nested) CaptureLabels(nested);
                else Label(control.Content as string,v=>control.Content=v);
                break;
        }
    }

    private void SetupLanguage()
    {
        CaptureLabels(PageRoot);
        LanguagePicker.ItemsSource = new[] { "Русский", "English", "فارسی", "简体中文" };
        LanguagePicker.SelectedIndex = Locale.Current;
        ApplyLanguage(Locale.Current,false);
        LanguagePicker.SelectionChanged += (_,_) =>
        {
            if (LanguagePicker.SelectedIndex >= 0) ApplyLanguage(LanguagePicker.SelectedIndex,!App.Smoke && !App.Preview);
        };
    }

    private void ApplyLanguage(int index, bool save)
    {
        bool failed=false;
        try { Locale.Set(index,save); } catch { failed=true; }
        var dir = index==2 ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        PageRoot.Language=Locale.Codes[index];
        BackIcon.Glyph=index==2 ? "\uE72A" : "\uE72B";
        // Keep the native title bar and window buttons in their OS positions.
        if(Manager.FlowDirection!=dir)
        {
            // Discard recycled row presenters carrying the previous RTL transform.
            Files.ItemsSource=null;
            var template=Files.ItemTemplate;
            Files.ItemTemplate=null;
            Files.ItemTemplate=template;
        }
        Viewport.FlowDirection=Manager.FlowDirection=Status.FlowDirection=Progress.FlowDirection=dir;
        Workspace.FlowDirection=FileCard.FlowDirection=ActionStrip.FlowDirection=dir;
        SelectionPanel.FlowDirection=FileSummary.FlowDirection=dir;
        Files.FlowDirection=NameHeading.FlowDirection=SizeHeading.FlowDirection=dir;
        StatusHeading.FlowDirection=DateHeading.FlowDirection=dir;
        foreach(var label in _labels) label();
        if(AppIdError.Visibility==Visibility.Visible) FieldError(AppId,AppIdError,true);
        if(AppHashError.Visibility==Visibility.Visible) FieldError(AppHash,AppHashError,true);
        WelcomeInfo.Child=FeedbackLink(compact:true);
        UpdateSettingsRow.Children.Clear();
        UpdateSettingsRow.Children.Add(UpdateSettingsControl());
        RenderQueue();
        Status.IsOpen=false;
        if (!App.Smoke && !App.Preview) UpdateSettings();
        if (save && !failed) RepairExplorer();
        LoginNetwork.Text=Network;
        LoginNetwork.Visibility=VisibleIf(Test);
        if (_session != null || App.Preview || App.Smoke) { RebuildPicker(); UpdateAccount(); Filter(); }
        RefreshTray();
        if (failed) Notify(T("Не удалось сохранить язык."),InfoBarSeverity.Warning);
    }
}
