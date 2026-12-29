using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NoTFS.Setup
{
    public partial class SetupWindow : Window
    {
        private readonly Dictionary<string, string> labels = new Dictionary<string, string>();
        private readonly bool repair;
        private readonly Action begin;
        private bool running;
        private bool finished;
        internal volatile bool CancelRequested;
        internal string InUse => labels["InUse"];

        internal SetupWindow(string version, string arch, bool repair, Action begin)
        {
            this.repair = repair;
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

            Title = labels["Title"];
            VersionText.Text = string.Format(labels["Version"], version, arch);
            Description.Text = labels["Description"];
            Scope.Text = labels["Scope"];
            Primary.Content = labels[repair ? "Repair" : "Install"];
            Secondary.Content = labels["Cancel"];
            AutomationProperties.SetName(CloseButton, labels["Close"]);
            AutomationProperties.SetName(Bar, Title);
            Loaded += (s, e) => Primary.Focus();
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
            ApplyPalette(dark);
        }

        private void ApplyPalette(bool dark)
        {
            SetBrush("Page", dark ? "#202020" : "#F3F3F3", SystemColors.WindowBrush);
            SetBrush("Panel", dark ? "#292929" : "#FFFFFF", SystemColors.WindowBrush);
            SetBrush("Ink", dark ? "#FAFAFA" : "#1A1A1A", SystemColors.WindowTextBrush);
            SetBrush("Subtle", dark ? "#C6C6C6" : "#565656", SystemColors.WindowTextBrush);
            SetBrush("Button", dark ? "#393939" : "#FFFFFF", SystemColors.WindowBrush);
            SetBrush("Edge", dark ? "#404040" : "#D4D4D4", SystemColors.WindowTextBrush);
            SetBrush("Accent", dark ? "#75CAFF" : "#005FB8", SystemColors.HighlightBrush);
            SetBrush("OnAccent", dark ? "#101010" : "#FFFFFF", SystemColors.HighlightTextBrush);
            SetBrush("Green", dark ? "#75DC97" : "#107C41", SystemColors.HighlightBrush);
        }

        private void SetBrush(string name, string color, Brush highContrast)
        {
            Resources[name] = SystemParameters.HighContrast ? highContrast :
                new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        }

        private void PrimaryClick(object sender, RoutedEventArgs e)
        {
            if (finished)
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                          "Programs", "NoTFS");
                try
                {
                    Process.Start(new ProcessStartInfo(Path.Combine(folder, "TfsDesktop.exe"))
                    {
                        WorkingDirectory = folder,
                        UseShellExecute = false
                    });
                    Close();
                }
                catch (Win32Exception) { Detail.Text = labels["LaunchError"]; }
                return;
            }

            running = true;
            Welcome.Visibility = Visibility.Collapsed;
            Status.Visibility = Visibility.Visible;
            Heading.Text = labels[repair ? "Repairing" : "Title"];
            CenterSecondary();
            UpdateProgress(0, "Prepare");
            begin();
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

        internal void Complete(bool success, bool canceled)
        {
            running = false;
            finished = true;
            Meter.Visibility = Visibility.Collapsed;
            Secondary.IsEnabled = true;
            Secondary.Content = labels["Close"];
            if (success)
            {
                Heading.Text = labels[repair ? "Repaired" : "Done"];
                Detail.Text = labels["Start"];
                Check.Visibility = Visibility.Visible;
                Grid.SetColumn(Secondary, 2);
                Grid.SetColumnSpan(Secondary, 1);
                Secondary.Width = double.NaN;
                Primary.Content = labels["Open"];
                Primary.Visibility = Visibility.Visible;
            }
            else
            {
                Heading.Text = labels[canceled ? "Canceled" : "Failed"];
                Detail.Text = canceled ? "" : labels["Retry"];
            }
            Secondary.Focus();
        }

        private void CloseClick(object sender, RoutedEventArgs e) => Close();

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
                CancelRequested = true;
                Secondary.IsEnabled = false;
                Heading.Text = labels["Stopping"];
                ActionText.Text = "";
            }
            base.OnClosing(e);
        }
    }
}
