using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private static void CheckWindowSize()
    {
        string path=Path.GetTempFileName();
        try
        {
            foreach(var value in new[]{"","bad","-1x600","200x200","8192x18000","1280x720x0",new string('7',44)})
            {
                File.WriteAllText(path,value);
                if(!ReadWindowSize(path).Equals(DefaultSize)) throw new InvalidDataException("Invalid window size loaded");
            }
            File.WriteAllText(path,"1176x682");
            var size=ReadWindowSize(path);
            if(size.Width!=1176 || size.Height!=682) throw new InvalidDataException("Window size did not round-trip");
            foreach(double scale in new[]{1,1.25,1.5,1.75,2})
            {
                var frame=new SizeInt32((int)(16*scale),(int)(8*scale));
                var fit=FitWindow(size,scale,new RectInt32(-1366,0,1366,688),frame);
                var normal=size;
                for(int launch=0;launch<10;launch++)
                {
                    var outer=FitWindow(normal,scale,new RectInt32(0,0,4096,2160),frame);
                    normal=ClientDips(new(outer.Width-frame.Width,outer.Height-frame.Height),scale);
                }
                if(!normal.Equals(size)) throw new InvalidDataException("Repeated launch changed normal size");
                if(fit.Width>1366 || fit.Height>688 || fit.Width/scale<MinimumWidth || fit.Height/scale<MinimumHeight)
                    throw new InvalidDataException("Window inaccessible on a smaller display");
            }
        }
        finally { File.Delete(path); }
    }

    private void CheckSmallWelcome()
    {
        ShowCredentialSource(false,true);
        try
        {
            PageRoot.Width=MinimumWidth;
            PageRoot.Height=MinimumHeight;
            PageRoot.UpdateLayout();
            var link=RootBounds(WelcomeInfo);
            if(Artwork.Child is not Canvas art || art.Children.OfType<Microsoft.UI.Xaml.Shapes.Ellipse>().Any() ||
                art.Children.OfType<Microsoft.UI.Xaml.Shapes.Path>().Any(p=>p.Fill is Microsoft.UI.Xaml.Media.LinearGradientBrush) ||
                Artwork.ActualWidth>164 || RootBounds(WelcomeNotice).Bottom>MinimumHeight+1 || RootBounds(Configure).Bottom>RootBounds(WelcomeNotice).Top ||
                RootBounds(BrandVersion).Right>=link.Left || link.Right>MinimumWidth-154 ||
                Math.Min(RootBounds(WelcomeCopy).Right,RootBounds(Artwork).Right) > Math.Max(RootBounds(WelcomeCopy).Left,RootBounds(Artwork).Left)+1)
                throw new InvalidDataException($"Clipped compact welcome {PageRoot.Language}, {RootBounds(WelcomeNotice)}");
        }
        finally
        {
            PageRoot.ClearValue(FrameworkElement.WidthProperty);
            PageRoot.ClearValue(FrameworkElement.HeightProperty);
            PageRoot.UpdateLayout();
        }
    }

    // Measure the first layout pass. Waiting for the inline pane to settle hid
    // a one-pane-wide gap at the right edge during a drag.
    private void CheckWorkspaceEdges()
    {
        var card=BoundsOf(FileCard);
        double left=Manager.Padding.Left+(_compact ? 0 : Workspace.OpenPaneLength);
        if(Math.Abs(card.Left-left)>1.1 || Math.Abs(card.Right-Manager.ActualWidth+Manager.Padding.Right)>1.1 ||
           !_compact && Math.Abs(BoundsOf(Sidebar).Left-Manager.Padding.Left)>1.1)
            throw new InvalidDataException($"Workspace lagged resize {PageRoot.Language} {PageRoot.ActualWidth}x{PageRoot.ActualHeight}: expected {left} to {Manager.ActualWidth-Manager.Padding.Right}, got {card}");
    }

    private async Task CheckAdaptiveLayout()
    {
        App.Record($"Workspace {PageRoot.ActualWidth} x {PageRoot.ActualHeight}, client {AppWindow.ClientSize.Width} x {AppWindow.ClientSize.Height}, frame {AppWindow.Size.Width} x {AppWindow.Size.Height}");
        var selected=Selected ?? throw new InvalidDataException("Missing adaptive list sample");
        var target=_destination;
        bool enabled=Search.IsEnabled;
        var title=TargetTitle.Text;
        Search.IsEnabled=true;

        void CheckFullRows(int count)
        {
            var next=_next;
            int first=_files.Count;
            try
            {
                Files.SelectedIndex=-1;
                for(int i=1;i<8;i++)
                    _files.Add(new DriveFile(i+1,i<4?$"Match-{i}.pdf":$"File-{i}.pdf",100+i,100000));
                _next=null;
                Filter();
                PageRoot.UpdateLayout();
                if(ActionStrip.ActualHeight>1 || TabCount.Text!="(8)" ||
                    Files.ContainerFromIndex(count-1) is not ListViewItem last ||
                    BoundsOf(last).Bottom>BoundsOf(Files).Bottom+1)
                    throw new InvalidDataException($"Clipped compact row {count} in {PageRoot.Language}, viewport {Files.ActualHeight}");
                Search.Text="match-";
                Filter();
                if(TabCount.Text!=$"({T("{0} из {1}",3,8)})" || Files.Items.Count!=3)
                    throw new InvalidDataException("A local search lost its denominator");
                _next=next;
                Filter();
                if(!TabCount.Text.Contains('+') || !AutomationProperties.GetHelpText(FilesTab).Contains(FileCount.Text))
                    throw new InvalidDataException("Filtered partial page claims a final count");
            }
            finally
            {
                Search.Text="";
                _files.RemoveRange(first,_files.Count-first);
                _next=next;
                Filter();
                Files.SelectedIndex=0;
                PageRoot.UpdateLayout();
            }
        }

        void At(int w,int h,bool compact)
        {
            PageRoot.Width=w;
            PageRoot.Height=h;
            PageRoot.UpdateLayout();
            CheckWorkspaceEdges();
            void Require(bool good,string reason)
            {
                if(!good) throw new InvalidDataException($"{w}x{h} {PageRoot.Language}: {reason}");
            }
            Require(_compact==compact && Workspace.IsPaneOpen==!compact &&
                ChatToggle.Visibility==VisibleIf(compact) && TargetGlyph.Visibility==VisibleIf(!compact),"chat navigation");
            Require(LocalFolderButton.Visibility==VisibleIf(!compact) && RefreshButton.Visibility==VisibleIf(!compact) &&
                CompactMore.Visibility==VisibleIf(compact) && TabCount.Visibility==VisibleIf(compact),"toolbar mode");
            foreach (var item in new FrameworkElement[] {TargetTitle,QueueButton,compact?CompactMore:LocalFolderButton,BackupsTab,
                compact?CompactSearch:RefreshButton,Files,SaveButton,OpenButton,ClearSelectionButton})
            {
                var rect=RootBounds(item);
                Require(rect.Width>0 && rect.Height>0 && rect.Top>=-1 && rect.Bottom<=h+1 &&
                    rect.Left>=-1 && rect.Right<=w+1,$"clipped {item.Name} {rect}");
            }
            if(compact)
            {
                Require(BoundsOf(TargetTitle).Right<=BoundsOf(QueueButton).Left &&
                    BoundsOf(QueueButton).Right<=BoundsOf(CompactMore).Left,"title actions collided");
                Require(AutomationProperties.GetName(FilesTab)==T("Файлы"),"missing accessible file tab name");
                PrepareCompactMenu(CompactMenu,EventArgs.Empty);
                var items=CompactMenu.Items.OfType<MenuFlyoutItem>().ToArray();
                Require(items.Length==2 && items[0].Text==LocalFolderLabel.Text && items[1].Text==T("Обновить список") &&
                    items[0].IsEnabled==LocalFolderButton.IsEnabled && items[1].IsEnabled==RefreshButton.IsEnabled,
                    "compact menu lost the folder command, refresh or busy guard");
                Require(ActionHint.Visibility==Visibility.Collapsed && ToolTipService.GetToolTip(OpenButton) as string==ActionHint.Text &&
                    AutomationProperties.GetHelpText(SelectedFileName).Contains(selected.DisplayName) &&
                    AutomationProperties.GetHelpText(SelectedFileName).Contains(ActionHint.Text),"compact preview warning lost");
                Require(BoundsOf(ClearSelectionButton).Right<=BoundsOf(SelectedFileName).Left &&
                    BoundsOf(SaveButton).Right<=BoundsOf(OpenButton).Left &&
                    SelectedFileName.Text==T("Выбран 1 файл") && Equals(SaveButton.Content,T("Скачать")),"compact selection");
                Require(TabCount.Text=="(1+)" && !TabCount.IsTextTrimmed,"incomplete list shown as complete");
            }
            else
            {
                Require(BoundsOf(TargetTitle).Right<=BoundsOf(LocalFolderButton).Left &&
                    BoundsOf(LocalFolderButton).Right<=BoundsOf(QueueButton).Left,"title actions collided");
                Require(Equals(SaveButton.Content,T("Скачать")),"inconsistent download label");
                Require(ActionHint.Visibility==Visibility.Visible && !ActionHint.IsTextTrimmed &&
                    ActionHint.Text.Length!=0 && SelectedFileName.Text==selected.DisplayName,"preview warning cut off");
            }
            Require(Selected==selected && _destination==target && Files.ActualHeight>=72,"selection or file viewport lost");
            Require(Math.Abs(BoundsOf(SelectionPanel).Right-BoundsOf(Files).Right-8)<1.1 &&
                Math.Abs(BoundsOf(SelectionPanel).Left-BoundsOf(Files).Left+8)<1.1,"selection moved outside file list");
            if(Files.ContainerFromIndex(0) is not ListViewItem {ContentTemplateRoot: FrameworkElement row})
                throw new InvalidDataException("Missing visible result");
            var name=(TextBlock)row.FindName("RowName");
            var date=(TextBlock)row.FindName("RowDate");
            var status=(TextBlock)row.FindName("RowStatus");
            Require(name.FontSize>=14 && status.FontSize>=13 && name.IsTextTrimmed && name.ActualWidth>160 &&
                name.ActualWidth<selected.DisplayName.Length*10,"unreadable file name");
            Require(date.Visibility==DateHeading.Visibility && AutomationProperties.GetHelpText(name)==selected.FullDate &&
                selected.FileTooltip.Contains(selected.FullDate),"date lost on narrow screen");
            var symbol=(FontIcon)row.FindName("RowStatusIcon");
            Require(status.Visibility==VisibleIf(!compact) && symbol.Visibility==VisibleIf(compact),"status mode");
            if(compact)
            {
                Require(AutomationProperties.GetName(symbol)==selected.StatusDescription &&
                    (string)ToolTipService.GetToolTip(symbol)==selected.StatusDescription &&
                    symbol.Glyph==StatusIconFor("В Telegram"),"inaccessible file status");
                Require(Math.Abs(BoundsOf(StatusHeading).Left+BoundsOf(StatusHeading).Width/2 -
                    BoundsOf(symbol).Left-BoundsOf(symbol).Width/2)<1.1,"misaligned status icon");
            }
            else Require(Math.Abs(BoundsOf(StatusHeading).Left-BoundsOf(status).Left)<1.1,"misaligned status");
            Require(Math.Abs(BoundsOf(SizeHeading).Right-BoundsOf((TextBlock)row.FindName("RowSize")).Right)<1.1,"misaligned columns");
            if(w<=665)
            {
                Require(SectionHint.Visibility==Visibility.Collapsed && ActionHint.MaxLines==1,"overcrowded compact footer");
                Require(date.Visibility==Visibility.Collapsed && BoundsOf(BackupsTab).Right<=BoundsOf(FileTools).Left,
                    "narrow tabs or date");
                Require(Search.Visibility==Visibility.Collapsed && CompactSearch.Visibility==Visibility.Visible &&
                    BoundsOf(UploadButton).Right<=BoundsOf(CompactSearch).Left,"narrow commands");
                ToggleChats(ChatToggle,null!);
                PageRoot.UpdateLayout();
                Require(Workspace.IsPaneOpen && SidebarChats.ActualHeight>=64 &&
                    ChatScroll.ScrollableHeight>0 && ManagerSettings.ActualHeight>=30,"commands outside pane");
                CloseChats();
                FocusSearch();
                PageRoot.UpdateLayout();
                Require(Search.Visibility==Visibility.Visible && Search.ActualWidth>=120 &&
                    SendActions.Visibility==Visibility.Collapsed && BoundsOf(CompactSearch).Right<=BoundsOf(Search).Left &&
                    FindGlyph.Glyph==BackIcon.Glyph,"search or back button cannot open");
                CloseSearch();
            }
            if(!compact) Require(date.Visibility==Visibility.Visible && Search.Visibility==Visibility.Visible,"wide columns");
        }

        try
        {
            TargetTitle.Text=new string('W',200);
            var partHint=Handle.Text;
            Handle.Text=T("до {0} на часть",DriveFile.Bytes(1_990_000_000));
            PageRoot.UpdateLayout();
            if(Handle.IsTextTrimmed) throw new InvalidDataException($"Clipped part limit in {PageRoot.Language}");
            Handle.Text=partHint;
            At(1176,682,false);
            At(665,343,true);
            At(MinimumWidth,MinimumHeight,true);
            CheckFullRows(5);
            bool local=LocalFolderButton.IsEnabled,refresh=RefreshButton.IsEnabled;
            try
            {
                LocalFolderButton.IsEnabled=RefreshButton.IsEnabled=false;
                PrepareCompactMenu(CompactMenu,EventArgs.Empty);
                if(CompactFolder.IsEnabled || CompactRefresh.IsEnabled)
                    throw new InvalidDataException("A busy window exposed a second compact command");
            }
            finally
            {
                LocalFolderButton.IsEnabled=local;
                RefreshButton.IsEnabled=refresh;
                PrepareCompactMenu(CompactMenu,EventArgs.Empty);
            }
            At(736,386,true);
            CheckFullRows(6);
            At(880,650,true);
            At(920,500,false);
            At(919,500,true);
            At(920,500,false);
            At(920,499,true);
            At(920,500,false);
            At(1366,390,true);
            FocusSearch();
            Search.Text="WWW";
            PageRoot.Width=1000;
            PageRoot.Height=675;
            PageRoot.UpdateLayout();
            CheckWorkspaceEdges();
            if(Search.Text!="WWW" || Search.Visibility!=Visibility.Visible || Selected!=selected || _destination!=target)
                throw new InvalidDataException("Resize discarded an active file search");
            Search.Text="";
            App.Record($"Adaptive layout {PageRoot.Language} {PageRoot.ActualTheme}: 624x320 to 1366x390");
        }
        finally
        {
            TargetTitle.Text=title;
            Search.IsEnabled=enabled;
            PageRoot.ClearValue(FrameworkElement.WidthProperty);
            PageRoot.ClearValue(FrameworkElement.HeightProperty);
            PageRoot.UpdateLayout();
        }
        await WaitForPane(overlay:false);
    }

    private void CheckRecycledFileRows()
    {
        var selected=Selected;
        void At(int width,int height,int index,bool date,bool compact,double rowHeight)
        {
            PageRoot.Width=width;
            PageRoot.Height=height;
            PageRoot.UpdateLayout();
            CheckWorkspaceEdges();
            Files.ScrollIntoView(Files.Items[index],ScrollIntoViewAlignment.Leading);
            PageRoot.UpdateLayout();
            if(selected==null || Selected!=selected || _compact!=compact ||
               Files.ContainerFromIndex(index) is not ListViewItem {ContentTemplateRoot: Grid row} ||
               row.MinHeight!=rowHeight || DateHeading.Visibility!=VisibleIf(date) ||
               ((TextBlock)row.FindName("RowDate")).Visibility!=DateHeading.Visibility ||
               ((TextBlock)row.FindName("RowStatus")).Visibility!=VisibleIf(!compact) ||
               ((FontIcon)row.FindName("RowStatusIcon")).Visibility!=VisibleIf(compact) ||
               Math.Abs(BoundsOf(SizeHeading).Right-BoundsOf((TextBlock)row.FindName("RowSize")).Right)>1.1)
                throw new InvalidDataException($"Stale recycled row {index} after resize to {width}x{height} in {PageRoot.Language}");
        }
        try
        {
            At(736,386,0,false,true,36);
            At(880,386,42,true,true,36);
            At(736,386,12,false,true,36);
            At(880,386,31,true,true,36);
            At(880,350,2,true,true,32);
            At(1120,650,40,true,false,40);
        }
        finally
        {
            PageRoot.ClearValue(FrameworkElement.WidthProperty);
            PageRoot.ClearValue(FrameworkElement.HeightProperty);
            PageRoot.UpdateLayout();
        }
    }

    private void LoadResizeSample()
    {
        _files.Clear();
        for(int i=1;i<=50;i++)
        {
            string name=$"Project-{i:D2}.pdf";
            _files.Add(new DriveFile(i,name,1234567*i,1797174400-2400*i){Tree=$"Projects/Documents/{name}"});
        }
        _next=50;
        Filter();
    }

    internal async Task CheckPaneStress()
    {
        if(!App.Smoke) throw new InvalidOperationException();
        LanguagePicker.SelectedIndex=Array.IndexOf(Locale.Codes,"zh-Hans");
        StartPreview();
        PageRoot.UpdateLayout();
        for(int i=0;i<50;i++) await CheckOpenPaneResize();
    }

    private async Task CheckOpenPaneResize()
    {
        // A real window resize also schedules light-dismiss for an open overlay.
        // Changing only PageRoot.Width does not exercise that path.
        var size=AppWindow.Size;
        LoadResizeSample();
        try
        {
            double scale=PageRoot.XamlRoot.RasterizationScale;
            AppWindow.Resize(new(size.Width-(int)Math.Round((PageRoot.ActualWidth-736)*scale),size.Height));
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while(!_compact || Workspace.IsPaneOpen) await Task.Delay(20,timeout.Token);
            ToggleChats(ChatToggle,null!);
            await WaitForPane(overlay:true);
            // The cache fills over several frames after a jump. Sample it only
            // once the pane is open, allowing for partially visible rows.
            var panel=(ItemsStackPanel)Files.ItemsPanelRoot;
            int visible=panel.LastVisibleIndex-panel.FirstVisibleIndex+1;
            int cached=panel.LastCacheIndex-panel.FirstCacheIndex+1;
            if(visible<1 || cached>visible*2+2)
                throw new InvalidDataException($"Resize cached {cached} rows for a {visible}-row viewport");
            App.Record($"Resize viewport {visible}, cached {cached} of {Files.Items.Count}");
        }
        finally { AppWindow.Resize(size); }
        await WaitForPane(overlay:false);
        CheckWorkspaceEdges();
        App.Record("Open chat pane survived a native window resize");
    }

    private async Task WaitForPane(bool overlay)
    {
        // Include compositor updates and any pending light-dismiss after the resize.
        var elapsed=System.Diagnostics.Stopwatch.StartNew();
        int settled=0;
        while(settled<3)
        {
            await Task.Delay(20);
            if(elapsed.ElapsedMilliseconds>=2500)
                throw new InvalidDataException($"Chat panel did not settle on {PageRoot.Language}: {Workspace.DisplayMode}, open={Workspace.IsPaneOpen}, {BoundsOf(Sidebar)}, {BoundsOf(FileCard)}");
            double contentLeft=Manager.Padding.Left+(overlay ? 0 : Workspace.OpenPaneLength);
            settled=_compact==overlay && Workspace.IsPaneOpen &&
                Math.Abs(BoundsOf(Sidebar).Left-Manager.Padding.Left)<1 &&
                Math.Abs(BoundsOf(FileCard).Left-contentLeft)<1 ? settled+1 : 0;
        }
    }
}
