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

    private void ArrangeWorkspace(double width,double height)
    {
        Artwork.Width=Math.Clamp(width-468,140,352);
        Artwork.Height=Artwork.Width*258/352;
        bool shortWindow=height<475;
        ContentShell.Padding=shortWindow ? new Thickness(20,4,20,8) : new Thickness(28,12,28,24);
        WelcomeTitle.FontSize=shortWindow ? 38 : 51;
        WelcomeTitle.LineHeight=shortWindow ? 46 : 61;
        WelcomeCopy.Spacing=shortWindow ? 8 : 14;
        WelcomeActions.Margin=new Thickness(0,shortWindow ? 6 : 17,0,0);
        WelcomeNotice.Padding=shortWindow ? new Thickness(0,10,0,4) : new Thickness(0,20,0,10);
        // A collapsed SplitView has no valid content width. Applying an
        // overlay transition there leaves its RTL footer one pane-width
        // away from the list on first show, especially without animations.
        if(Manager.Visibility!=Visibility.Visible) return;
        bool compact=width<920 || height<500;
        bool changed=_compact!=compact;
        _compact=compact;
        if(changed)
        {
            bool find=Search.FocusState!=FocusState.Unfocused || Search.Text.Length>0;
            Workspace.DisplayMode=compact ? SplitViewDisplayMode.Overlay : SplitViewDisplayMode.Inline;
            Workspace.IsPaneOpen=!compact;
            ChatToggle.Visibility=VisibleIf(compact);
            TargetGlyph.Visibility=VisibleIf(!compact);
            Manager.Padding=compact ? new Thickness(8,0,8,8) : new Thickness(12,8,12,12);
            ChatHeader.Margin=compact ? new Thickness(6,2,12,0) : new Thickness(16,10,16,4);
            ChatHeader.ColumnSpacing=compact ? 4 : 10;
            TargetTitle.FontSize=compact ? 19 : 23;
            BrowseBar.Margin=compact ? new Thickness(6,0,12,0) : new Thickness(16,0,16,10);
            BrowseBar.RowSpacing=compact ? 0 : 8;
            Grid.SetRow(FileTools,compact ? 0 : 1);
            Grid.SetColumn(FileTools,compact ? 1 : 0);
            Grid.SetColumnSpan(FileTools,compact ? 1 : 2);
            FileTools.ColumnDefinitions[0].Width=compact ? new(1,GridUnitType.Star) : GridLength.Auto;
            FileTools.ColumnDefinitions[1].Width=compact ? GridLength.Auto : new(1,GridUnitType.Star);
            Grid.SetColumn(Search,compact ? 0 : 1);
            CompactSearch.Visibility=VisibleIf(compact);
            SetFindMode(find);
            ColumnNames.Height=compact ? 32 : 36;
            ActionStrip.MinHeight=compact ? 40 : 62;
            ActionHint.MaxLines=compact ? 1 : 2;
            ShowFolderHint();
        }
        // Keep the command area reachable on short displays. Only the chat
        // list scrolls when the pane is tall enough.
        Sidebar.Height=Math.Max(390,height-48-Manager.Padding.Top-Manager.Padding.Bottom);
        QueueScroll.MaxHeight=Math.Clamp(height-164,80,344);
        TargetRows.MaxHeight=Math.Clamp(height-192,80,240);
    }

    private void FileGridChanged(object sender,SizeChangedEventArgs args)
    {
        var grid=(Grid)sender;
        bool date=args.NewSize.Width-grid.Padding.Left-grid.Padding.Right>=620;
        grid.ColumnDefinitions[2].Width=new GridLength(date ? 150 : 0);
        var label=grid==ColumnNames ? DateHeading : (TextBlock)grid.FindName("RowDate");
        label.Visibility=VisibleIf(date);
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
        Search.Visibility=VisibleIf(!_compact || expanded);
        FindGlyph.Glyph=expanded ? "\uE711" : "\uE721";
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
