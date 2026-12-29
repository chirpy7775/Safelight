using Safelight.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Safelight.Core.Loc;

namespace Safelight.Views;

/// <summary>What can be done with the file, and the buttons and menus for it.</summary>
public sealed partial class ViewerView
{
    bool _movingSlider;

    void OnZoom()
    {
        ZoomText.Text = $"{Canvas.Zoom * 100:0}%";
        _movingSlider = true;
        ZoomSlider.Value = Math.Log2(Math.Max(0.01, Canvas.Zoom));
        _movingSlider = false;
    }

    async Task Rotate(bool right)
    {
        if (Current is not { } m || !Canvas.HasImage || !RotRBtn.IsEnabled)
            return;
        Canvas.Rotate(right);
        var path = m.Path;
        var done = await Task.Run(() => JpegRotate.Rotate(path, right));
        if (done != Turned.Saved)
        {
            Say(done switch
            {
                Turned.Format => Tr("Rotated on screen only: this format can’t be saved without quality loss"),
                Turned.ReadOnly => Tr("Rotated on screen only: the file is read-only"),
                Turned.NoPlace => Tr("Rotated on screen only: the rotation tag can’t be written into this file"),
                _ => Tr("Rotated on screen only: the file could not be written")
            });
            return;
        }
        if (MediaItem.FromFile(path) is not { } file)
            return;
        (m.Size, m.Modified) = (file.Size, file.Modified);
        (m.Width, m.Height) = (m.Height, m.Width);
        if (Current == m)
            Status();
        Strip.Changed(m);
        _side?.Changed(m);
    }

    async Task Delete()
    {
        if (Current is not { } m)
            return;
        var what = Trash.Instead(m.Path) is { } trash ? Tr("“{0}” will be moved to “{1}”.", m.Name, trash) : Tr("“{0}” will be moved to the Recycle Bin.", m.Name);
        if (Settings.Current.ConfirmDelete && !await _win.Confirm(Tr("Delete this file?"), what, Tr("Delete")))
        {
            Focus(FocusState.Programmatic);
            return;
        }
        var playing = Playing;
        if (playing)
        {
            _video?.Stop();
            await Task.Delay(150);
        }
        try
        {
            await _win.DeleteFiles([m.Path]);
        }
        catch (Exception e) { Paths.LogError("delete", e); }
        Focus(FocusState.Programmatic);
        // The folder may have been read again meanwhile, so look for the path, not for the object.
        var i = IndexOf(_list, m);
        if (File.Exists(m.Path))
        {
            Say(Tr("The file was not deleted"));
            if (playing && Current == m)
                await ShowAsync(_index, 1);
            return;
        }
        if (i < 0)
            return;
        _list = [.. _list];
        _list.RemoveAt(i);
        _deleted.Add(m.Path);
        Deleted?.Invoke([m.Path]);
        _side?.Gone(m.Path);
        if (_list.Count == 0)
        {
            if (Side && (_order != null || Deep))
                ShowNothing(Deep ? Folder! : FolderOf(m), false);
            else
                BackRequested?.Invoke();
            return;
        }
        ListChanged();
        await ShowAsync(Math.Min(i, _list.Count - 1), 1);
    }

    /// <summary>The batch rename for the folder of this file.</summary>
    async Task Rename()
    {
        if (Current is not { } m)
            return;
        _slides.Stop();
        var dir = FolderOf(m);
        var all = _list;
        if (_order == null || _list.Any(x => !Same(FolderOf(x), dir)))
        {
            all = (await Task.Run(() => FolderReader.Read(dir))).files;
            MediaItem.Keep(all, _list);
            if (_closed || Current != m)
                return;
        }
        var again = false;
        List<(string, IReadOnlyList<MediaItem>)> scopes = [];
        if (all.Count > 1)
            scopes.Add((Tr("All files in the folder ({0:N0})", all.Count), all));
        if (Deep && _list.Count > all.Count)
            scopes.Add((Tr("With all subfolders ({0:N0})", _list.Count), _list));
        scopes.Add((all.Count > 1 ? Tr("Only this file") : m.Name, [m]));
        await _win.BatchRename(scopes, async () =>
        {
            // What is open cannot be renamed
            var playing = Playing;
            again |= playing || _animation != null;
            if (playing)
                _video?.Stop();
            StopAnimation();
            await Task.WhenAny(_pictures.Finished(), Task.Delay(3000));
            if (again)
                await Task.Delay(150);
        });
        if (_closed)
            return;
        Focus(FocusState.Programmatic);
        if (again && Current != null)
            await ShowAsync(_index, 1);
    }

    /// <param name="now">The files under their new names, by the old paths.</param>
    public void OnRenamed(IReadOnlyDictionary<string, MediaItem> now)
    {
        var cur = Current is { } c ? now.GetValueOrDefault(c.Path, c) : null;
        _list = [.. _list.Select(m => now.GetValueOrDefault(m.Path, m))];
        if (_order is { by: SortBy.Name or SortBy.Type } o)
            FileScan.Sort(_list, o.by, o.desc);
        else if (Deep)
            _list = FolderReader.Order(_list, _sorts);
        _side?.Renamed(now);
        if (cur == null)
            return;
        _index = _list.IndexOf(cur);
        NameText.Text = _win.Title = cur.Name;
        ListChanged();
        _ = FillInfo(cur, _open.Token);
        if (Deep && _reading)
            _ = OpenFolder(Folder!);   // the old names have been read already
    }

    public void Say(string s)
    {
        ToastText.Text = s;
        Toast.Opacity = 1;
        _toast.Start();
    }

    void SlideShow()
    {
        if (_slides.IsEnabled)
        {
            _slides.Stop();
            if (_full)
                _win.ToggleFullScreen();
            return;
        }
        if (_list.Count == 0)
            return;
        if (!_full)
            _win.ToggleFullScreen();
        _slides.Start();
        if (Current?.IsVideo == true)
            _video?.PlayOnce();
    }

    async void Command(string c)
    {
        if (Current is not { } m)
            return;
        switch (c)
        {
            case "openwith":
                Shell.OpenWith(m.Path);
                break;
            case "reveal":
                Shell.Reveal(m.Path);
                break;
            case "path":
                var d = new Windows.ApplicationModel.DataTransfer.DataPackage();
                d.SetText(m.Path);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(d);
                Say(Tr("Path copied"));
                break;
            case "slideshow":
                SlideShow();
                break;
            case "batch":
                await Rename();
                break;
            case "print":
                if (!Shell.Verb(m.Path, "print"))
                    Say(Tr("Windows can’t print this format"));
                break;
            case "properties":
                Shell.Properties(_win.Hwnd, m.Path);
                break;
            case "wallpaper":
                // Windows accepts only common formats, so others are saved as JPEG in our folder.
                var ext = Path.GetExtension(m.Path).ToLowerInvariant();
                var p = m.Path;
                if (ext is not (".jpg" or ".jpeg" or ".png" or ".bmp"))
                {
                    p = Path.Combine(Paths.Data, "wallpaper.jpg");
                    await Task.Run(() =>
                    {
                        var i = ImageLoader.Load(m.Path);
                        File.WriteAllBytes(p, ImageLoader.Encode(i.Pixels, i.Width, i.Height));
                    });
                }
                Say(Shell.SetWallpaper(p) ? Tr("Desktop background changed") : Tr("Windows did not change the desktop background"));
                break;
        }
    }

    void ShowStrip(bool on)
    {
        StripBtn.IsChecked = Settings.Current.ShowFilmstrip = on;
        StripVisible();
    }

    void ShowSide(bool on)
    {
        SideBtn.IsChecked = Settings.Current.ShowSidebar = on;
        SideVisible();
    }

    void ShowInfo(bool on)
    {
        InfoBtn.IsChecked = Settings.Current.ShowInfo = on;
        InfoVisible();
        FitSide();
    }

    async Task Copy()
    {
        if (Current is not { } m)
            return;
        try
        {
            await Shell.CopyToClipboard([m.Path]);
            Say(Tr("Copied"));
        }
        catch { Say(Tr("The clipboard is in use by another app")); }
    }

    // ---- buttons and menus ----

    void Menu_Click(object s, RoutedEventArgs e) => Command((string)((FrameworkElement)s).Tag);

    void ZoomMenu_Click(object s, RoutedEventArgs e)
    {
        var z = double.Parse((string)((FrameworkElement)s).Tag, System.Globalization.CultureInfo.InvariantCulture);
        if (z == 0)
            Canvas.Fit();
        else
            Canvas.ZoomTo(z);
    }

    void Prev_Click(object s, RoutedEventArgs e) => Go(-1);
    void Next_Click(object s, RoutedEventArgs e) => Go(1);
    void RotateL_Click(object s, RoutedEventArgs e) => _ = Rotate(false);
    void RotateR_Click(object s, RoutedEventArgs e) => _ = Rotate(true);
    void Delete_Click(object s, RoutedEventArgs e) => _ = Delete();
    void Fit_Click(object s, RoutedEventArgs e) => Canvas.Fit();
    void ZoomIn_Click(object s, RoutedEventArgs e) => Canvas.ZoomBy(1.25);
    void ZoomOut_Click(object s, RoutedEventArgs e) => Canvas.ZoomBy(0.8);
    void Copy_Click(object s, RoutedEventArgs e) => _ = Copy();
    void Full_Click(object s, RoutedEventArgs e) => _win.ToggleFullScreen();

    void StripMenu_Click(object s, RoutedEventArgs e) => ShowStrip(StripItemMenu.IsChecked);
    void Strip_Click(object s, RoutedEventArgs e) => ShowStrip(StripBtn.IsChecked == true);
    void SideMenu_Click(object s, RoutedEventArgs e) => ShowSide(SideItemMenu.IsChecked);
    void Side_Click(object s, RoutedEventArgs e) => ShowSide(SideBtn.IsChecked == true);
    void Info_Click(object s, RoutedEventArgs e) => ShowInfo(InfoBtn.IsChecked == true);
    void InfoClose_Click(object s, RoutedEventArgs e) => ShowInfo(false);

    void Gallery_Click(object s, RoutedEventArgs e)
    {
        if (Standalone)
            _win.ShowShell();
        else
            BackRequested?.Invoke();
    }

    void Fav_Click(object s, RoutedEventArgs e)
    {
        if (Current is not { } m)
            return;
        var f = Settings.Current.Favorites;
        if (!f.Remove(m.Path))
            f.Add(m.Path);
        ShowFavorite(f.Contains(m.Path));
        Settings.Current.Save();
        _side?.Changed(m);
    }
}
