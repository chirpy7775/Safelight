using System.Runtime.InteropServices;
using Safelight.Core;
using Safelight.Views;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using static Safelight.Core.Loc;

namespace Safelight;

public sealed partial class MainWindow : Window
{
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint h);

    ShellView? _shell;
    ViewerView? _viewer;
    FrameworkElement[] _pass = [];
    MonitorColours? _colours;
    readonly DriveWatch _drives;
    bool _noColours;
    bool _full;

    public nint Hwnd { get; }
    public bool HasShell => _shell != null;

    /// <summary>For the pictures in this window. Asked for after the first one is on the screen: it must not wait for this.</summary>
    public MonitorColours? Colours
    {
        get
        {
            if (_colours == null && !_noColours)
                try
                {
                    _colours = new(Hwnd, AppWindow);
                }
                catch (Exception e)
                {
                    _noColours = true;
                    Paths.LogError("monitor", e);
                }
            return _colours;
        }
    }

    public MainWindow(string? path)
    {
        InitializeComponent();
        Hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _drives = new(Hwnd);
        _drives.Changed += (path, there) => DispatcherQueue.TryEnqueue(() =>
        {
            _viewer?.DriveChanged(path, there);
            _shell?.DriveChanged(path, there);
        });
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        try
        {
            AppWindow.SetIcon(Path.Combine(Paths.App, "Assets", "Safelight.ico"));
        }
        catch { }
        Root.ActualThemeChanged += (_, _) => ApplyTheme();
        Root.Loaded += (_, _) => ApplyTheme();
        Restore();
        Root.SizeChanged += (_, _) => UpdatePassthrough();
        Closed += (_, _) =>
        {
            _drives.Dispose();
            SavePlacement();
            _viewer?.Close();
            _shell?.Close();
            _colours?.Dispose();
            _noColours = true;
        };

        if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
            ShowShell(path);
        else if (!string.IsNullOrEmpty(path))
            View(null, 0, path);
        else
            ShowShell();
    }

    // ---- views ----

    void View(List<MediaItem>? list, int index, string? file, Sorting? order = null, string? whole = null)
    {
        _viewer?.Close();
        ViewerHost.Children.Clear();
        _shell?.Pause();
        var v = _viewer = new ViewerView(this, file);
        v.BackRequested += () =>
        {
            if (v.Standalone && _shell == null)
                Close();
            else
                CloseViewer();
        };
        // A little later: the click is still being worked on
        v.Left += () => DispatcherQueue.TryEnqueue(() =>
        {
            if (v != _viewer)
                return;
            if (_shell == null)
                ShowShell(v.Back);
            else
                CloseViewer(true);
        });
        v.Deleted += p => _shell?.OnFilesGone(p);
        ViewerHost.Children.Add(v);
        ShellHost.Visibility = Visibility.Collapsed;
        SetTitleBar(v.TitleBar);
        if (file != null)
            v.OpenFile(file);
        else
            v.OpenList(list!, index, order, whole);
    }

    /// <param name="order">When the list is a whole folder: how it is sorted.</param>
    /// <param name="whole">The files come from this folder and all its subfolders.</param>
    public void OpenViewer(List<MediaItem> list, int index, Sorting? order, string? whole) => View(list, index, null, order, whole);

    /// <param name="toFolder">Also from the gallery to the folder that was chosen in the sidebar.</param>
    void CloseViewer(bool toFolder = false)
    {
        if (_viewer == null)
            return;
        if (_full)
            ToggleFullScreen();
        var (last, folder, deep) = (_viewer.Current?.Path, _viewer.Folder, _viewer.Deep);
        _viewer.Close();
        _viewer = null;
        ViewerHost.Children.Clear();
        ShellHost.Visibility = Visibility.Visible;
        Title = "Safelight";
        SetTitleBar(_shell!.TitleBar);
        _shell.Returned(last, folder, deep, toFolder);
    }

    /// <param name="folder">Open the folder view here; null shows the start page.</param>
    public void ShowShell(string? folder = null)
    {
        if (_shell == null)
        {
            _shell = new ShellView(this, folder ?? _viewer?.Back, folder != null, null, _viewer?.Current?.Path, _viewer?.Deep == true);
            ShellHost.Children.Add(_shell);
        }
        if (_viewer != null)
            CloseViewer();
        else
            SetTitleBar(_shell.TitleBar);
        Title = "Safelight";
    }

    /// <summary>The language has changed: build the interface again.</summary>
    public void ReloadShell()
    {
        _shell?.Close();
        ShellHost.Children.Clear();
        _shell = new ShellView(this, null, false, "Settings");
        ShellHost.Children.Add(_shell);
        SetTitleBar(_shell.TitleBar);
    }

    public void BringForward()
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p)
            p.Restore();
        SetForegroundWindow(Hwnd);
    }

    // ---- title bar ----

    /// <summary>Buttons inside the title bar must get clicks instead of dragging the window.</summary>
    public void Passthrough(params FrameworkElement[] e)
    {
        _pass = e;
        UpdatePassthrough();
    }

    void UpdatePassthrough() => DispatcherQueue.TryEnqueue(() =>
    {
        try
        {
            var src = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            if (_full || Root.XamlRoot == null)
            {
                src.ClearRegionRects(NonClientRegionKind.Passthrough);
                return;
            }
            var k = Root.XamlRoot.RasterizationScale;
            src.SetRegionRects(NonClientRegionKind.Passthrough, _pass.Where(e => e.IsLoaded && e.ActualWidth > 0).Select(e =>
            {
                var r = e.TransformToVisual(null).TransformBounds(new(0, 0, e.ActualWidth, e.ActualHeight));
                return new RectInt32((int)(r.X * k), (int)(r.Y * k), (int)Math.Ceiling(r.Width * k), (int)Math.Ceiling(r.Height * k));
            }).ToArray());
        }
        catch { }
    });

    public void ApplyTheme()
    {
        Root.RequestedTheme = Settings.Current.Theme switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            // The theme that the app was started with. If that one was chosen in Settings, the theme of Windows has to be asked for
            _ when !App.ThemeChosen => ElementTheme.Default,
            _ => new UISettings().GetColorValue(UIColorType.Background).R < 128 ? ElementTheme.Dark : ElementTheme.Light
        };
        var dark = Root.ActualTheme == ElementTheme.Dark;
        var b = AppWindow.TitleBar;
        b.PreferredTheme = dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        // Set explicitly: Windows picks these by the taskbar theme, which can differ from the app theme.
        static Windows.UI.Color C(byte a, byte v) => Windows.UI.Color.FromArgb(a, v, v, v);
        byte ink = (byte)(dark ? 255 : 0);
        b.ButtonBackgroundColor = b.ButtonInactiveBackgroundColor = C(0, ink);
        b.ButtonForegroundColor = b.ButtonHoverForegroundColor = b.ButtonPressedForegroundColor = C(255, ink);
        b.ButtonInactiveForegroundColor = C(255, 140);
        b.ButtonHoverBackgroundColor = C(24, ink);
        b.ButtonPressedBackgroundColor = C(14, ink);
    }

    public void ToggleFullScreen()
    {
        if (_viewer == null)
            return;
        _full = !_full;
        // With a custom title bar WinUI leaves a white line at the top of the full screen.
        if (_full)
            ExtendsContentIntoTitleBar = false;
        AppWindow.SetPresenter(_full ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
        if (!_full)
        {
            ExtendsContentIntoTitleBar = true;
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
            ApplyTheme();
            SetTitleBar(_viewer.TitleBar);
        }
        _viewer.SetFull(_full);
        UpdatePassthrough();
    }

    // ---- placement ----

    void Restore()
    {
        var s = Settings.Current;
        if (s.Window is [var x, var y, var w, var h] && w > 300 && h > 200)
        {
            var area = DisplayArea.GetFromRect(new(x, y, w, h), DisplayAreaFallback.Nearest).WorkArea;
            w = Math.Min(w, area.Width);
            h = Math.Min(h, area.Height);
            AppWindow.MoveAndResize(new(Math.Clamp(x, area.X, area.X + area.Width - w), Math.Clamp(y, area.Y, area.Y + area.Height - h), w, h));
        }
        else
        {
            var a = DisplayArea.Primary.WorkArea;
            int w2 = (int)(a.Width * 0.72), h2 = (int)(a.Height * 0.82);
            AppWindow.MoveAndResize(new(a.X + (a.Width - w2) / 2, a.Y + (a.Height - h2) / 2, w2, h2));
        }
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.PreferredMinimumWidth = 640;
            p.PreferredMinimumHeight = 460;
            if (s.Maximized)
                p.Maximize();
        }
    }

    void SavePlacement()
    {
        if (AppWindow.Presenter is not OverlappedPresenter p || p.State == OverlappedPresenterState.Minimized)
            return;
        Settings.Current.Maximized = p.State == OverlappedPresenterState.Maximized;
        if (!Settings.Current.Maximized)
            Settings.Current.Window = [AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height];
    }

    // ---- dialogs ----

    /// <summary>To the Recycle Bin; where there is none, asks before deleting for good. Or to the folder that the user wants instead.</summary>
    /// <returns>What could not be moved to that folder.</returns>
    public async Task<List<string>> DeleteFiles(IReadOnlyList<string> paths)
    {
        var own = paths.ToLookup(p => Trash.Instead(p));
        var left = await Task.Run(() => Trash.Move(own.Where(g => g.Key != null).SelectMany(g => g)));
        foreach (var g in own)
            if (g.Key != null && g.Except(left).Any())
                _shell?.Trashed(g.Key);
        if (own[null].Any())
            await Recycle([.. own[null]]);
        return left;
    }

    async Task Recycle(IReadOnlyList<string> paths)
    {
        var stuck = await Shell.Recycle(Hwnd, paths);
        if (stuck.Count == 0)
            return;
        var title = stuck.Count == 1 ? Tr("Delete “{0}” permanently?", Path.GetFileName(stuck[0])) : Tr("Delete permanently ({0})?", stuck.Count);
        if (await Confirm(title, Tr("There is no Recycle Bin for this location, or it is too small. You will not be able to restore the files."), Tr("Delete permanently"), false))
            await Shell.DeleteForever(Hwnd, stuck);
    }

    public async Task<bool> Confirm(string title, string text, string ok, bool enter = true)
    {
        var dialog = Dialog(title, new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, ok);
        dialog.DefaultButton = enter ? ContentDialogButton.Primary : ContentDialogButton.Close;
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    ContentDialog Dialog(string title, UIElement content, string ok) => new()
    {
        XamlRoot = Root.XamlRoot,
        RequestedTheme = Root.ActualTheme,
        Title = title,
        Content = content,
        PrimaryButtonText = ok,
        CloseButtonText = Tr("Cancel"),
        DefaultButton = ContentDialogButton.Primary
    };

    public async Task<string?> Ask(string title, string value, string ok)
    {
        var box = new TextBox { Text = value };
        box.Loaded += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            var dot = value.LastIndexOf('.');
            box.Select(0, dot > 0 ? dot : value.Length);
        };
        return await Dialog(title, box, ok).ShowAsync() == ContentDialogResult.Primary ? box.Text.Trim() : null;
    }

    /// <param name="scopes">What can be renamed: the first one is suggested.</param>
    /// <param name="before">Lets go of the files.</param>
    public async Task BatchRename(IReadOnlyList<(string text, IReadOnlyList<MediaItem> files)> scopes, Func<Task>? before = null)
    {
        var d = new BatchRenameDialog(scopes, before) { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme };
        d.Renamed += now =>
        {
            if (Settings.Current.MoveFavorites(now.ToDictionary(x => x.Key, x => x.Value.Path, StringComparer.OrdinalIgnoreCase)))
                Settings.Current.Save();
            _viewer?.OnRenamed(now);
            _shell?.OnRenamed(now);
        };
        await d.ShowAsync();
    }

    public async Task<string?> PickFolder()
    {
        var p = new Microsoft.Windows.Storage.Pickers.FolderPicker(AppWindow.Id);
        return (await p.PickSingleFolderAsync())?.Path;
    }
}
