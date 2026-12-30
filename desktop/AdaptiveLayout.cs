using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    // Store normal window dimensions in DIPs, never the monitor position.
    private const int MinimumWidth=624, MinimumHeight=320;
    private static readonly SizeInt32 DefaultSize=new(1000,675);
    private static string WindowPreference => Path.Combine(PreferencesDirectory,"window-size.txt");
    private bool _compact;
    private double _fileRowHeight=40;

    private static SizeInt32 ReadWindowSize(string path)
    {
        try
        {
            if(new FileInfo(path) is { Exists:true, Length:>0 and <=32 } &&
               File.ReadAllText(path).Split('x') is [var w,var h] &&
               int.TryParse(w,out int width) && width is >=MinimumWidth and <=16384 &&
               int.TryParse(h,out int height) && height is >=MinimumHeight and <=16384)
                return new(width,height);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
        return DefaultSize;
    }

    // AppWindow sizes include the resize frame. Mixing them with XAML's
    // usable size would shrink the window a little after every restart.
    private static SizeInt32 FitWindow(SizeInt32 dips,double scale,RectInt32 area,SizeInt32 frame) =>
        new(Math.Min(area.Width,(int)Math.Round(dips.Width*scale)+frame.Width),
            Math.Min(area.Height,(int)Math.Round(dips.Height*scale)+frame.Height));

    private static SizeInt32 ClientDips(SizeInt32 client,double scale) =>
        new((int)Math.Round(client.Width/scale),(int)Math.Round(client.Height/scale));

    private void SetupWindowSize()
    {
        bool remember=!App.Smoke && !App.Preview;
        var normal=remember ? ReadWindowSize(WindowPreference) : DefaultSize;
        var hwnd=WindowNative.GetWindowHandle(this);
        double Scale() => Math.Max(1,GetDpiForWindow(hwnd)/96d);
        RectInt32 WorkArea() => DisplayArea.GetFromWindowId(AppWindow.Id,DisplayAreaFallback.Primary).WorkArea;

        SizeInt32 Frame() => new(Math.Max(0,AppWindow.Size.Width-AppWindow.ClientSize.Width),
            Math.Max(0,AppWindow.Size.Height-AppWindow.ClientSize.Height));
        void SetMinimum()
        {
            if(AppWindow.Presenter is not OverlappedPresenter { State:OverlappedPresenterState.Restored } presenter) return;
            var min=FitWindow(new(MinimumWidth,MinimumHeight),Scale(),WorkArea(),Frame());
            if(presenter.PreferredMinimumWidth!=min.Width) presenter.PreferredMinimumWidth=min.Width;
            if(presenter.PreferredMinimumHeight!=min.Height) presenter.PreferredMinimumHeight=min.Height;
        }
        SetMinimum();
        var area=WorkArea();
        var size=FitWindow(normal,Scale(),remember ? area : new(0,0,32768,32768),Frame());
        AppWindow.MoveAndResize(new(area.X+(area.Width-size.Width)/2,area.Y+(area.Height-size.Height)/2,
            size.Width,size.Height));
        AppWindow.Changed+=(_,e)=>
        {
            if(e.DidPositionChange || e.DidPresenterChange) SetMinimum();
            if(remember && e.DidSizeChange && AppWindow.Presenter is OverlappedPresenter { State:OverlappedPresenterState.Restored })
            {
                var client=ClientDips(AppWindow.ClientSize,Scale());
                if(client.Width>=MinimumWidth && client.Height>=MinimumHeight) normal=client;
            }
        };
        // WinUI can dismiss the old overlay after it has already become the inline sidebar.
        Workspace.PaneClosing+=(_,args)=>{ if(!_compact) args.Cancel=true; };
        // A close already accepted in overlay mode can finish after the breakpoint.
        Workspace.PaneClosed+=(_,_)=>
        {
            if(!_compact && !_visualsClosed && !_quitting && Manager.Visibility==Visibility.Visible &&
               Workspace.DisplayMode==SplitViewDisplayMode.Inline && !Workspace.IsPaneOpen)
                Workspace.IsPaneOpen=true;
        };
        PageRoot.SizeChanged+=(_,e)=>
        {
            double width=e.NewSize.Width, height=e.NewSize.Height;
            if(width<=0 || height<=0) return;
            ArrangeWorkspace(width,height);
        };
        if(!remember) return;
        Closed+=(_,_)=>
        {
            try
            {
                Directory.CreateDirectory(PreferencesDirectory);
                File.WriteAllText(WindowPreference,$"{normal.Width}x{normal.Height}");
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
        };
    }

    private void ArrangeWelcome(double width,double height)
    {
        bool shortWindow=height<475;
        Artwork.Width=Math.Clamp(width-482,142,shortWindow?164:235);
        Artwork.Height=Artwork.Width*.75;
        Artwork.Margin=new Thickness(0,0,width>=860?34:0,0);
        ContentShell.Padding=shortWindow ? new Thickness(20,4,20,8) : new Thickness(28,12,28,24);
        WelcomeTitle.FontSize=shortWindow ? 34 : 48;
        WelcomeTitle.LineHeight=shortWindow ? 42 : 56;
        WelcomeCopy.Spacing=shortWindow ? 8 : 14;
        WelcomeActions.Margin=new Thickness(0,shortWindow ? 6 : 12,0,0);
        WelcomeNotice.Padding=shortWindow ? new Thickness(0,10,0,4) : new Thickness(0,20,0,10);
    }

    private void ArrangeWorkspace(double width,double height)
    {
        bool manager=Manager.Visibility==Visibility.Visible;
        if(!manager) ArrangeWelcome(width,height);
        bool compact=manager && (width<920 || height<500);
        double bar=compact ? (height<360?38:44) : 48;
        if(PageRoot.RowDefinitions[0].Height.Value!=bar)
        {
            PageRoot.RowDefinitions[0].Height=new GridLength(bar);
            var option=compact ? TitleBarHeightOption.Standard : TitleBarHeightOption.Tall;
            if(AppWindow.TitleBar.PreferredHeightOption!=option) AppWindow.TitleBar.PreferredHeightOption=option;
            BrandMark.Width=BrandMark.Height=compact ? (height<360?26:30) : 32;
            DragArea.Padding=compact ? new Thickness(14,0,8,0) : new Thickness(24,0,8,0);
        }
        // A collapsed SplitView has no valid content width. Applying an
        // overlay transition there leaves its RTL footer one pane-width
        // away from the list on first show, especially without animations.
        if(!manager) return;
        bool changed=_compact!=compact;
        double rowHeight=compact ? (height<360?32:36) : 40;
        bool resizeRows=rowHeight!=_fileRowHeight;
        _fileRowHeight=rowHeight;
        _compact=compact;
        if(changed)
        {
            bool find=Search.FocusState!=FocusState.Unfocused || Search.Text.Length>0;
            Workspace.DisplayMode=compact ? SplitViewDisplayMode.Overlay : SplitViewDisplayMode.Inline;
            // Snap the pane and content together on resize. Manual overlay toggles still animate.
            VisualStateManager.GoToState(Workspace,compact ? "Closed" : "OpenInlineLeft",false);
            Workspace.IsPaneOpen=!compact;
            ChatToggle.Visibility=VisibleIf(compact);
            TargetGlyph.Visibility=VisibleIf(!compact);
            Manager.Padding=compact ? new Thickness(8,0,8,8) : new Thickness(12,8,12,12);
            LocalFolderButton.Visibility=RefreshButton.Visibility=VisibleIf(!compact);
            CompactMore.Visibility=TabCount.Visibility=VisibleIf(compact);
            ChatHeader.Margin=compact ? new Thickness(6,2,8,0) : new Thickness(16,10,16,4);
            ChatHeader.ColumnSpacing=compact ? 4 : 0;
            TargetTitle.FontSize=compact ? 19 : 23;
            BrowseBar.Margin=compact ? new Thickness(8,0,6,3) : new Thickness(16,0,16,10);
            BrowseBar.RowSpacing=compact ? 0 : 8;
            Grid.SetRow(FileTools,compact ? 0 : 1);
            Grid.SetColumn(FileTools,compact ? 1 : 0);
            Grid.SetColumnSpan(FileTools,compact ? 1 : 2);
            FileTools.HorizontalAlignment=compact ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
            FileTools.ColumnDefinitions[1].Width=compact ? GridLength.Auto : new(1,GridUnitType.Star);
            FileTools.ColumnDefinitions[2].Width=new GridLength(compact?0:38);
            FileTools.ColumnSpacing=compact ? 4 : 8;
            CompactSearch.Visibility=SearchMark.Visibility=VisibleIf(compact);
            FileTools.Height=Search.Height=CompactSearch.Height=UploadButton.Height=BackupButton.Height=compact ? 32 : 38;
            SendActions.MinWidth=compact?118:154;
            FindBox.Width=compact ? 224 : double.NaN;
            Search.Padding=compact ? new Thickness(34,5,10,5) : new Thickness(10,8,10,6);
            Search.CornerRadius=new CornerRadius(compact?4:8);
            SetFindMode(find);
            ColumnNames.Height=compact ? 28 : 36;
            ColumnNames.BorderThickness=compact ? new Thickness(0,1,0,0) : new Thickness(0,1,0,1);
            StatusHeading.HorizontalAlignment=compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            Files.Margin=compact ? new Thickness(8,0,8,0) : new Thickness(8,4,8,0);
            ArrangeSelection();
            SetQueueLayout(_queueCount>0);
            ShowFolderHint();
        }
        // A mode change also resizes the header. Let it report the final width
        // before configuring rows. Density alone can change without resizing it.
        else if(resizeRows) RefreshColumns();
        // Keep the command area reachable on short displays. Only the chat
        // list scrolls when the pane is tall enough.
        Sidebar.Height=Math.Max(390,height-bar-Manager.Padding.Top-Manager.Padding.Bottom);
        QueueScroll.MaxHeight=Math.Clamp(height-164,80,344);
        TargetRows.MaxHeight=Math.Clamp(height-192,80,240);
    }

    private void ArrangeSelection()
    {
        ActionStrip.MinHeight=_compact ? 0 : 62;
        FileCount.Visibility=VisibleIf(!_compact);
        FileSummary.MinHeight=_compact ? 40 : 0;
        ActionHint.MaxLines=_compact ? 1 : 2;
        SelectionPanel.ColumnDefinitions[0].Width=_compact?GridLength.Auto:new(1,GridUnitType.Star);
        SelectionPanel.ColumnDefinitions[1].Width=_compact?new(1,GridUnitType.Star):GridLength.Auto;
        Grid.SetColumn(ClearSelectionButton,_compact?0:3);
        Grid.SetColumn(SelectionInfo,_compact?1:0);
        Grid.SetColumn(SaveButton,_compact?2:1);
        Grid.SetColumn(OpenButton,_compact?3:2);
        SelectionPanel.Padding=_compact ? new Thickness(10,5,12,5) : new Thickness(20,4,12,4);
        SelectionPanel.BorderThickness=new Thickness(0,_compact?1:0,0,0);
        SelectionPanel.Style=_compact ? null : (Style)Application.Current.Resources["WideSelection"];
        SaveButton.Height=OpenButton.Height=ClearSelectionButton.Width=ClearSelectionButton.Height=_compact?32:38;
        SaveButton.MinWidth=_compact?94:110;
        OpenButton.MinWidth=_compact?92:124;
        OpenButton.Style=(Style)Application.Current.Resources[_compact?"AccentButtonStyle":"ManagerCommand"];
        UpdateFileActions();
    }

    private void SetQueueLayout(bool active)
    {
        TransferSummary.Visibility=VisibleIf(active && !_compact);
        QueueButton.Style=(Style)Application.Current.Resources[_compact && active ? "ActiveQueue" : "SubtleButtonStyle"];
    }

    private static string CompactCount(int shown,int files,bool more)
    {
        var total=files.ToString()+(more?"+":"");
        var label=shown==files ? total : T("{0} из {1}",shown,total);
        return $"({label})";
    }

    private void FileGridChanged(object sender,SizeChangedEventArgs args)
    {
        double width=args.NewSize.Width-ColumnNames.Padding.Left-ColumnNames.Padding.Right;
        var date=VisibleIf(width>=(_compact?756:620));
        if(args.NewSize.Height==args.PreviousSize.Height && DateHeading.Visibility==date) return;
        DateHeading.Visibility=date;
        RefreshColumns();
    }

    private void RefreshColumns()
    {
        ArrangeFileColumns(ColumnNames);
        if(Files.ItemsPanelRoot is {} panel)
            foreach(var child in panel.Children.OfType<ListViewItem>())
                if(child.ContentTemplateRoot is Grid row) ArrangeFileColumns(row);
    }

    private void FileRowLoading(FrameworkElement sender,object args)=>ArrangeFileColumns((Grid)sender);

    private void ArrangeFileColumns(Grid grid)
    {
        bool date=DateHeading.Visibility==Visibility.Visible;
        grid.ColumnDefinitions[1].Width=new GridLength(_compact?60:140);
        grid.ColumnDefinitions[2].Width=new GridLength(date ? 150 : 0);
        grid.ColumnDefinitions[3].Width=new GridLength(_compact?84:90);
        grid.ColumnSpacing=_compact?8:12;
        if(grid==ColumnNames) return;
        ((TextBlock)grid.FindName("RowDate")).Visibility=VisibleIf(date);
        grid.MinHeight=_fileRowHeight;
        ((TextBlock)grid.FindName("RowStatus")).Visibility=VisibleIf(!_compact);
        ((FontIcon)grid.FindName("RowStatusIcon")).Visibility=VisibleIf(_compact);
    }

    private void PrepareCompactMenu(object sender,object args)
    {
        CompactFolder.Text=LocalFolderLabel.Text;
        CompactRefresh.Text=T("Обновить список");
        CompactFolder.FlowDirection=CompactRefresh.FlowDirection=Manager.FlowDirection;
        CompactFolder.IsEnabled=LocalFolderButton.IsEnabled;
        CompactRefresh.IsEnabled=RefreshButton.IsEnabled;
        ToolTipService.SetToolTip(CompactFolder,ToolTipService.GetToolTip(LocalFolderButton));
    }

    private void RefreshFiles(KeyboardAccelerator sender,KeyboardAcceleratorInvokedEventArgs args)
    {
        if(Manager.Visibility!=Visibility.Visible || !RefreshButton.IsEnabled || OpenDialog || _compact && Workspace.IsPaneOpen) return;
        args.Handled=true;
        Refresh(RefreshButton,new RoutedEventArgs());
    }

    private void ToggleChats(object sender,RoutedEventArgs args)
    {
        if(!_compact) return;
        Workspace.IsPaneOpen=!Workspace.IsPaneOpen;
        if(Workspace.IsPaneOpen) TargetPicker.Focus(FocusState.Keyboard);
    }

    private void CloseChats()
    {
        if(!_compact || !Workspace.IsPaneOpen) return;
        Workspace.IsPaneOpen=false;
        ChatToggle.Focus(FocusState.Keyboard);
    }

    private void SetFindMode(bool open)
    {
        bool expanded=_compact && open;
        SendActions.Visibility=VisibleIf(!expanded);
        Search.Visibility=FindBox.Visibility=VisibleIf(!_compact || expanded);
        Grid.SetColumn(CompactSearch,expanded?0:1);
        FindGlyph.Glyph=expanded ? BackIcon.Glyph : "\uE721";
        string text=T(expanded ? "Закрыть поиск" : "Поиск файлов");
        AutomationProperties.SetName(CompactSearch,text);
        ToolTipService.SetToolTip(CompactSearch,text);
    }

    private void FindFiles(KeyboardAccelerator sender,KeyboardAcceleratorInvokedEventArgs args)
    {
        if(Manager.Visibility!=Visibility.Visible || !Search.IsEnabled || _compact && Workspace.IsPaneOpen) return;
        args.Handled=true;
        FocusSearch();
    }

    private void FocusSearch()
    {
        SetFindMode(true);
        Search.Focus(FocusState.Keyboard);
        Search.SelectAll();
    }

    private void ToggleFind(object sender,RoutedEventArgs args)
    {
        if(Search.Visibility!=Visibility.Visible) FocusSearch();
        else CloseSearch();
    }

    private void CloseSearch()
    {
        Search.Text="";
        SetFindMode(false);
        CompactSearch.Focus(FocusState.Keyboard);
    }

    private void ManagerKeys(object sender,KeyRoutedEventArgs args)
    {
        if(!_compact || args.Key!=VirtualKey.Escape) return;
        if(Workspace.IsPaneOpen) CloseChats();
        else if(Search.Visibility==Visibility.Visible && Search.FocusState!=FocusState.Unfocused) CloseSearch();
        else return;
        args.Handled=true;
    }
}
