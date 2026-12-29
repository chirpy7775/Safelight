using Safelight.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Safelight.Core.Loc;

namespace Safelight.Views;

/// <summary>What can be done with the chosen files, and the buttons for it.</summary>
public sealed partial class ShellView
{
    void Say(string text, InfoBarSeverity kind = InfoBarSeverity.Informational)
    {
        Note.Severity = kind;
        Note.Message = text;
        Note.IsOpen = true;
        _note.Start();
    }

    /// <summary>A command from a button, a menu or a key.</summary>
    async Task Do(string command)
    {
        try
        {
            var grid = ActiveGrid;
            switch (command)
            {
                case "clear":
                    grid.ClearSelection();
                    return;
                case "refresh":
                    ReadAgain();
                    return;
                case "up":
                    Up();
                    return;
                case "batch":
                    await BatchRename(grid);
                    return;
                case "paste":
                    await Paste();
                    return;
            }
            var items = grid.Targets;
            if (items.Count == 0)
                return;
            List<string> paths = [.. items.Select(m => m.Path)];
            switch (command)
            {
                case "openwith":
                    Shell.OpenWith(paths[0]);
                    break;
                case "reveal":
                    Shell.Reveal(paths[0]);
                    break;
                case "properties":
                    Shell.Properties(_win.Hwnd, paths[0]);
                    break;
                case "copy":
                    Say(Tr("Copied: {0}", await Shell.CopyToClipboard(paths)));
                    break;
                case "cut":
                    Say(Tr("Cut: {0}", await Shell.CopyToClipboard(paths, true)));
                    break;
                case "copyto" or "moveto":
                    if (await _win.PickFolder() is { } folder && await Transfer(paths, folder, command == "moveto"))
                        Say(Tr("Done"));
                    break;
                case "favorite":
                    ToggleFavorites([.. items.Where(m => !m.IsFolder)]);
                    break;
                case "delete":
                    await Delete(items, paths);
                    break;
                case "rename":
                    await Rename(items[0]);
                    break;
            }
        }
        catch (Exception e)
        {
            Paths.LogError(command, e);
            Say(e.Message, InfoBarSeverity.Error);
        }
    }

    void ReadAgain()
    {
        if (_page != "Folders")
        {
            ThumbService.Reset();
            _lib.Rescan();
            return;
        }
        _ = Tree.CheckDrives();
        if (_listed != null)
            _ = LoadFolder(false);
        else if (_folder != null)
            Navigate(_folder, false);
    }

    async Task Paste()
    {
        if (_page != "Folders" || _folder is not { } folder)
            return;
        var (files, move) = await Shell.Clipped();
        if (files.Count > 0)
            await Transfer(files, folder, move);
    }

    void ToggleFavorites(List<MediaItem> files)
    {
        if (files.All(m => S.Favorites.Contains(m.Path)))
            S.Favorites.ExceptWith(files.Select(m => m.Path));
        else
            S.Favorites.UnionWith(files.Select(m => m.Path));
        S.Save();
        if (_page == "Favorites")
            FillGallery(false);
        else
            ActiveGrid.Repaint();
    }

    async Task Delete(IReadOnlyList<MediaItem> items, List<string> paths)
    {
        var question = items.Count == 1 ? Tr("Delete “{0}”?", items[0].Name) : Tr("Delete selected items ({0})?", items.Count);
        var what = Trash.Instead(paths[0]) is { } trash ? Tr("The files will be moved to “{0}”.", trash) : Tr("The files will be moved to the Recycle Bin.");
        if (S.ConfirmDelete && !await _win.Confirm(question, what, Tr("Delete")))
            return;
        var left = await _win.DeleteFiles(paths);
        OnFilesGone([.. paths.Where(p => !Exists(p))]);
        if (left.Count > 0)
            Say(Tr("Could not be moved to “{0}” and is still in its place: {1}", Trash.Name, left.Count == 1 ? Path.GetFileName(left[0]) : left.Count), InfoBarSeverity.Error);
        ActiveGrid.FocusGrid();
    }

    async Task Rename(MediaItem m)
    {
        if (await _win.Ask(Tr("Rename"), m.Name, Tr("Rename")) is not { Length: > 0 } name || name == m.Name)
            return;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            Say(Tr("The name contains characters that are not allowed"), InfoBarSeverity.Error);
            return;
        }
        var to = Path.Combine(Path.GetDirectoryName(m.Path)!, name);
        if (!string.Equals(to, m.Path, StringComparison.OrdinalIgnoreCase) && Exists(to))
        {
            Say(Tr("A file with this name already exists"), InfoBarSeverity.Error);
            return;
        }
        if (m.IsFolder)
            Directory.Move(m.Path, to);
        else
            File.Move(m.Path, to);
        if (S.MoveFavorites(m.Path, to))
            S.Save();
        if (_page == "Folders")
        {
            await LoadFolder(false);
            FolderGrid.Reveal(to);
        }
        else
            _lib.Rescan();
    }

    async Task BatchRename(MediaGrid g)
    {
        var chosen = g.Targets.Where(m => !m.IsFolder).ToList();
        var scopes = new List<(string, IReadOnlyList<MediaItem>)>();
        if (g.SelectedCount > 1 && chosen.Count > 0)
            scopes.Add((Tr("Selected ({0:N0})", chosen.Count), chosen));
        if (g == FolderGrid && g.Media.ToList() is { Count: > 0 } all)
            scopes.Add((Tr("All files shown ({0:N0})", all.Count), all));
        if (g.SelectedCount <= 1 && chosen.Count == 1)
            scopes.Add((Tr("Only “{0}”", chosen[0].Name), chosen));
        if (scopes.Count == 0)
        {
            Say(g == FolderGrid ? Tr("No photos or videos here") : Tr("Select photos or videos first"));
            return;
        }
        await _win.BatchRename(scopes);
        g.FocusGrid();
    }

    static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);

    /// <summary>Copies or moves files into a folder. Windows shows the progress and asks about files that are there already.</summary>
    async Task<bool> Transfer(IReadOnlyList<string> files, string dir, bool move)
    {
        var ok = move ? await Shell.MoveTo(_win.Hwnd, files, dir) : await Shell.CopyTo(_win.Hwnd, files, dir);
        if (move)
        {
            var gone = await Task.Run(() => files.Where(p => !Exists(p)).ToList());
            var hearts = false;
            foreach (var p in gone)
                if (Path.Combine(dir, Path.GetFileName(p.TrimEnd('\\'))) is var to && Exists(to))
                    hearts |= S.MoveFavorites(p, to);
            if (hearts)
                S.Save();
            OnFilesGone(gone);
        }
        if (_page == "Folders")
            await LoadFolder(false);
        if (!ok)
            Say(Tr(move ? "Not everything has been moved" : "Not everything has been copied"), InfoBarSeverity.Warning);
        return ok;
    }

    // ---- buttons ----

    void SelectionBar()
    {
        var n = ActiveGrid.SelectedCount;
        var on = n > 1;
        SelTools.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        ViewTools.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        SelText.Text = Tr("Selected: {0}", n);
    }

    void SaveTile(double v)
    {
        if (_page == "Folders")
            S.FolderTile = v;
        else
            S.GalleryTile = v;
        MoveSlider(v);
    }

    void MoveSlider(double tile)
    {
        _movingSlider = true;
        TileSlider.Value = tile;
        _movingSlider = false;
    }

    void Cmd_Click(object s, RoutedEventArgs e) => _ = Do((string)((FrameworkElement)s).Tag);
    void Back_Click(object s, RoutedEventArgs e) => Back();
    void Up_Click(object s, RoutedEventArgs e) => Up();
    void Search_TextChanged(AutoSuggestBox s, AutoSuggestBoxTextChangedEventArgs e) => _search.Start();

    void Deep_Click(object s, RoutedEventArgs e)
    {
        _deep = DeepBtn.IsChecked == true;
        _ = LoadFolder(true);
    }

    void Mosaic_Click(object s, RoutedEventArgs e)
    {
        S.Mosaic = Gallery.Mosaic = MosaicBtn.IsChecked == true;
        Gallery.Relayout();
    }

    void List_Click(object s, RoutedEventArgs e)
    {
        S.FolderList = ListBtn.IsChecked == true;
        TileSlider.IsEnabled = !S.FolderList;
        FolderGrid.Dated = _deep && !S.FolderList && MediaItem.IsDate(Order.by);
        FolderGrid.Lines = S.FolderList;
        _ = LoadFolder(false);
        FolderGrid.FocusGrid();
    }

    void Preview_Click(object s, RoutedEventArgs e)
    {
        S.FolderPreview = PreviewBtn.IsChecked == true;
        Preview.Visibility = S.FolderPreview ? Visibility.Visible : Visibility.Collapsed;
        _ = ShowPreview(FolderGrid.Current);
    }

    void Filter_Click(object s, RoutedEventArgs e)
    {
        var i = (MenuFlyoutItem)s;
        _filter = int.Parse((string)i.Tag);
        FilterBtn.Content = i.Text;
        if (_page == "Folders")
            ShowFiles(true);
        else
            Refill(true);
    }

    void Crumbs_ItemClicked(BreadcrumbBar s, BreadcrumbBarItemClickedEventArgs e)
    {
        var d = new DirectoryInfo(_folder!);
        for (var n = ((List<string>)Crumbs.ItemsSource).Count - 1 - e.Index; n > 0 && d.Parent != null; n--)
            d = d.Parent;
        Navigate(d.FullName, true);
    }

    void Sort_Click(object s, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        void Add(string text, string group, bool on, Action choose)
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = group, IsChecked = on };
            item.Click += (_, _) =>
            {
                choose();
                _ = LoadFolder(true);
            };
            menu.Items.Add(item);
        }
        foreach (var (by, text) in new[] { (SortBy.Name, Tr("Name")), (SortBy.Date, Tr("Date taken")), (SortBy.Created, Tr("Date created")),
            (SortBy.Modified, Tr("Date modified")), (SortBy.Size, Tr("Size")), (SortBy.Type, Tr("Type")) })
            Add(text, "by", Order.by == by, () => Order = (by, Order.desc));
        menu.Items.Add(new MenuFlyoutSeparator());
        Add(Tr("Ascending"), "dir", !Order.desc, () => Order = (Order.by, false));
        Add(Tr("Descending"), "dir", Order.desc, () => Order = (Order.by, true));
        menu.ShowAt(SortBtn);
    }

    async void NewFolder_Click(object s, RoutedEventArgs e)
    {
        try
        {
            if (_folder == null || await _win.Ask(Tr("New folder"), Tr("New folder"), Tr("Create")) is not { Length: > 0 } n)
                return;
            var p = Path.Combine(_folder, n);
            Directory.CreateDirectory(p);
            await LoadFolder(false);
            FolderGrid.Reveal(p);
        }
        catch (Exception x) { Say(x.Message, InfoBarSeverity.Error); }
    }
}
