using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Animation;

namespace NoTFS.Setup
{
    public partial class SetupWindow : Window
    {
        private readonly Dictionary<string, string> labels = new Dictionary<string, string>();
        private readonly bool repair;
        private readonly Action begin;
        internal bool ProgressOnly { get; }
        private bool motionAllowed;
        private bool running;
        private bool finished;
        internal volatile bool CancelRequested;
        private volatile TaskCompletionSource<bool> question;
        private bool filesInUse;
        internal Task<bool> Question => question?.Task;
        internal static string ClientPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "NoTFS", "TfsDesktop.exe");

        internal SetupWindow(string version, string arch, bool repair, bool progressOnly, Action begin)
        {
            this.repair = repair;
            ProgressOnly = progressOnly;
            this.begin = begin;
            var assembly = typeof(SetupWindow).Assembly;
            var language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            int column = language == "ru" ? 1 : language == "fa" ? 3 : language == "zh" ? 4 : 2;
            using (var file = new StreamReader(assembly.GetManifestResourceStream("Labels.txt")))
            {
                string line;
                while ((line = file.ReadLine()) != null)
                {
                    var fields = line.Split('|');
                    labels.Add(fields[0], fields[column]);
                }
            }

            InitializeComponent();
            if (language == "fa") FlowDirection = FlowDirection.RightToLeft;
            using (var image = assembly.GetManifestResourceStream("Logo.png"))
                Icon = BitmapFrame.Create(image, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);

            Title = progressOnly ? "NoTFS " + version : labels["Title"];
            VersionText.Text = string.Format(labels["Version"], version, arch);
            Description.Text = labels["Description"];
            Scope.Text = labels["Scope"];
            Primary.Content = labels[repair ? "Repair" : "Install"];
            Secondary.Content = labels["Cancel"];
            AutomationProperties.SetName(CloseButton, labels["Close"]);
            AutomationProperties.SetName(Bar, Title);
            if (progressOnly)
            {
                // Configure the first frame before the window becomes visible.
                Width = 424;
                Height = 282;
                CloseButton.Visibility = Actions.Visibility = Visibility.Collapsed;
                Primary.IsDefault = false;
                StartProgress();
                Loaded += BeginUpdate;
            }
            else Loaded += (s, e) => Primary.Focus();
        }

        private void BeginUpdate(object sender, RoutedEventArgs e)
        {
            Loaded -= BeginUpdate;
            begin();
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var source = (HwndSource)PresentationSource.FromVisual(this);
            source.AddHook(WatchTheme);
            int round = 2;
            DwmSetWindowAttribute(source.Handle, 33, ref round, sizeof(int));
            ApplyTheme();
        }

        private IntPtr WatchTheme(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            // WM_SETTINGCHANGE, WM_THEMECHANGED, WM_SYSCOLORCHANGE
            if (message == 0x1a || message == 0x31a || message == 0x15)
                Dispatcher.InvokeAsync(ApplyTheme);
            return IntPtr.Zero;
        }

        private void ApplyTheme()
        {
            const string key = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
            bool dark = Equals(Registry.GetValue(key, "AppsUseLightTheme", 1), 0);
            int flag = dark ? 1 : 0;
            DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref flag, sizeof(int));
            ApplyPalette(dark, SystemParameters.HighContrast);
        }

        private void ApplyPalette(bool dark, bool highContrast)
        {
            void SetBrush(string name, string color, Brush systemBrush)
            {
                Resources[name] = highContrast ? systemBrush :
                    new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            }
            SetBrush("Page", dark ? "#202020" : "#F3F3F3", SystemColors.WindowBrush);
            SetBrush("Panel", dark ? "#292929" : "#FFFFFF", SystemColors.WindowBrush);
            SetBrush("Ink", dark ? "#FAFAFA" : "#1A1A1A", SystemColors.WindowTextBrush);
            SetBrush("Subtle", dark ? "#C6C6C6" : "#565656", SystemColors.WindowTextBrush);
            SetBrush("Button", dark ? "#393939" : "#FFFFFF", SystemColors.WindowBrush);
            SetBrush("Edge", dark ? "#404040" : "#D4D4D4", SystemColors.WindowTextBrush);
            SetBrush("Accent", dark ? "#75CAFF" : "#005FB8", SystemColors.HighlightBrush);
            SetBrush("OnAccent", dark ? "#101010" : "#FFFFFF", SystemColors.HighlightTextBrush);
            SetBrush("Error", dark ? "#FF99A4" : "#C42B1C", SystemColors.HighlightBrush);
            SetBrush("Green", dark ? "#75DC97" : "#107C41", SystemColors.HighlightBrush);
            SetBrush("FolderFill", "#2563D9", SystemColors.HighlightBrush);
            SetBrush("Arrow", "#FFFFFF", SystemColors.HighlightTextBrush);
            SetBrush("Paper", "#ECECED", SystemColors.WindowTextBrush);
            motionAllowed = SystemParameters.ClientAreaAnimation && !highContrast;
            UpdateMotion();
        }

        private void UpdateMotion()
        {
            bool animate = motionAllowed && running && !CancelRequested && question == null;
            if (Sheet.HasAnimatedProperties == animate) return;
            DoubleAnimation Travel(double distance) => !animate ? null : new DoubleAnimation(0, distance,
                TimeSpan.FromMilliseconds(900))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            Sheet.BeginAnimation(TranslateTransform.YProperty, Travel(-23));
            Outgoing.BeginAnimation(TranslateTransform.XProperty, Travel(9));
            Incoming.BeginAnimation(TranslateTransform.XProperty, Travel(-9));
        }

        private void PrimaryClick(object sender, RoutedEventArgs e)
        {
            if (question != null) { Answer(true); return; }
            if (running || Primary.Visibility != Visibility.Visible) return;
            if (finished)
            {
                var exe = ClientPath;
                try
                {
                    Process.Start(new ProcessStartInfo(exe)
                    {
                        WorkingDirectory = Path.GetDirectoryName(exe),
                        UseShellExecute = false
                    });
                    Close();
                }
                catch (Win32Exception) { Detail.Text = labels["LaunchError"]; }
                return;
            }

            StartProgress();
            begin();
        }

        private void StartProgress()
        {
            running = true;
            Welcome.Visibility = Visibility.Collapsed;
            Status.Visibility = Visibility.Visible;
            ShowProgress();
            UpdateProgress(0, "Prepare");
        }

        private void ShowProgress()
        {
            Heading.Text = labels[ProgressOnly ? "Updating" : repair ? "Repairing" : "Title"];
            StatusIcon.Visibility = Visibility.Collapsed;
            FolderArt.Visibility = Visibility.Visible;
            UpdateMotion();
            Owners.Visibility = Visibility.Collapsed;
            Detail.Text = "";
            Meter.Visibility = Visibility.Visible;
            Secondary.Content = labels["Cancel"];
            CenterSecondary();
        }

        private void CenterSecondary()
        {
            Primary.Visibility = Visibility.Collapsed;
            Grid.SetColumn(Secondary, 0);
            Grid.SetColumnSpan(Secondary, 3);
            Secondary.Width = 222;
        }

        internal void UpdateProgress(int percent, string action)
        {
            if (finished || CancelRequested) return;
            Bar.Value = percent;
            Percent.Text = percent + " %";
            ActionText.Text = labels[action];
        }

        private void ShowActions(string primary)
        {
            Grid.SetColumn(Secondary, 2);
            Grid.SetColumnSpan(Secondary, 1);
            Secondary.Width = double.NaN;
            Primary.Content = labels[primary];
            Primary.Visibility = Visibility.Visible;
        }

        internal void Complete(bool success, bool canceled, bool newer)
        {
            running = false;
            finished = true;
            UpdateMotion();
            if (ProgressOnly)
            {
                Close();
                return;
            }
            FolderArt.Visibility = Visibility.Collapsed;
            StatusIcon.Visibility = Visibility.Visible;
            question?.TrySetResult(false);
            question = null;
            Meter.Visibility = Owners.Visibility = Visibility.Collapsed;
            Detail.Text = "";
            Check.Visibility = success ? Visibility.Visible : Visibility.Collapsed;
            Problem.Visibility = !success && !canceled && !newer ? Visibility.Visible : Visibility.Collapsed;
            Secondary.IsEnabled = true;
            Secondary.Content = labels["Close"];
            if (success)
            {
                Heading.Text = labels[repair ? "Repaired" : "Done"];
                ShowActions("Open");
            }
            else
            {
                Heading.Text = labels[newer ? "Newer" : canceled ? "Canceled" : "Failed"];
                CenterSecondary();
            }
            Secondary.Focus();
            AnnounceHeading();
        }

        private void AnnounceHeading()
        {
            if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                UIElementAutomationPeer.CreatePeerForElement(Heading)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        internal Task<bool> AskRetry(string[] names)
        {
            if (ProgressOnly || finished || CancelRequested) return Task.FromResult(false);
            if (question != null) return question.Task;
            bool tray = Array.IndexOf(names, "NoTFS") >= 0;
            Owners.Text = string.Join(", ", names);
            Owners.Visibility = names.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            Detail.Text = labels[tray ? "Tray" : names.Length > 0 ? "Other" : "Unknown"];
            return Ask(true);
        }

        private Task<bool> Ask(bool retry)
        {
            filesInUse = retry;
            question = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            UpdateMotion();
            FolderArt.Visibility = Visibility.Collapsed;
            StatusIcon.Visibility = Visibility.Visible;
            Heading.Text = labels[retry ? "InUse" : "Confirm"];
            Meter.Visibility = Visibility.Collapsed;
            ShowActions(retry ? "Retry" : "Continue");
            Secondary.Content = labels[retry ? "Cancel" : "Stop"];
            Primary.Focus();
            AnnounceHeading();
            return question.Task;
        }

        private void Answer(bool proceed)
        {
            var pending = question;
            if (!proceed) CancelRequested = true;
            question = null;
            ShowProgress();
            if (proceed) Secondary.Focus();
            else
            {
                Secondary.IsEnabled = false;
                Heading.Text = labels["Stopping"];
                ActionText.Text = "";
            }
            pending.TrySetResult(proceed);
        }

        private void CloseClick(object sender, RoutedEventArgs e)
        {
            if (sender == Secondary && question != null) Answer(false);
            else Close();
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
            base.OnPreviewKeyDown(e);
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (running)
            {
                e.Cancel = true;
                if (!ProgressOnly && !CancelRequested)
                {
                    if (question == null) Ask(false);
                    else Answer(!filesInUse);
                }
            }
            base.OnClosing(e);
        }
    }
}
