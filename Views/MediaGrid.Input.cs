using Safelight.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using static Safelight.Core.Loc;

namespace Safelight.Views;

/// <summary>The mouse, the keys, the menu, and files dragged in and out.</summary>
public sealed partial class MediaGrid
{
    void OnTapped(MediaCell c)
    {
        if (c.Item is not { } m)
            return;
        if (_slim)
        {
            Opened?.Invoke(m);
            return;
        }
        FocusGrid();
        if (Keys.Shift)
        {
            if (!Keys.Ctrl)
                _selected.Clear();
            Range(_anchor < 0 ? c.Index : _anchor, c.Index);
            SetCurrent(c.Index, false);
            Marks();
            return;
        }
        _anchor = c.Index;
        if (Keys.Ctrl)
        {
            if (!_selected.Remove(m.Path))
                _selected.Add(m.Path);
            SetCurrent(c.Index, false);
            Marks();
            return;
        }
        SetCurrent(c.Index, false);
        _selected.Clear();
        _selected.Add(m.Path);
        Marks();
    }

    void OnRightTapped(MediaCell c, RightTappedRoutedEventArgs e)
    {
        if (c.Item is not { } m)
            return;
        if (_slim)
        {
            e.Handled = true;
            MenuAsked?.Invoke(m, c.Root, e.GetPosition(c.Root));
            return;
        }
        FocusGrid();
        if (!_selected.Contains(m.Path))
        {
            _selected.Clear();
            _selected.Add(m.Path);
        }
        SetCurrent(c.Index, false);
        Marks();
        Menu(m).ShowAt(c.Root, e.GetPosition(c.Root));
        e.Handled = true;
    }

    MenuFlyout Menu(MediaItem m)
    {
        var f = new MenuFlyout();
        void Add(string text, string glyph, string action, string? key = null)
        {
            var i = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, KeyboardAcceleratorTextOverride = key ?? "" };
            i.Click += (_, _) =>
            {
                if (action == "open")
                    Opened?.Invoke(m);
                else
                    Action?.Invoke(action);
            };
            f.Items.Add(i);
        }
        Add(Tr("Open"), "\uE8E5", "open", "Enter");
        if (!m.IsFolder)
        {
            Add(Tr("Open with…"), "\uE7AC", "openwith");
            Add(Settings.Current.Favorites.Contains(m.Path) ? Tr("Remove from favorites") : Tr("Add to favorites"), "\uEB51", "favorite");
        }
        f.Items.Add(new MenuFlyoutSeparator());
        Add(Tr("Copy"), "\uE8C8", "copy", "Ctrl+C");
        Add(Tr("Cut"), "\uE8C6", "cut", "Ctrl+X");
        Add(Tr("Copy to folder…"), "\uF413", "copyto");
        Add(Tr("Move to folder…"), "\uE8DE", "moveto");
        Add(Tr("Rename"), "\uE8AC", "rename", "F2");
        Add(Tr("Batch rename…"), "\uE8AC", "batch", "Shift+F2");
        Add(Tr("Delete"), "\uE74D", "delete", "Del");
        f.Items.Add(new MenuFlyoutSeparator());
        Add(Tr("Show in File Explorer"), "\uE8B7", "reveal");
        Add(Tr("Properties"), "\uE946", "properties");
        return f;
    }

    void OnWheel(object s, PointerRoutedEventArgs e)
    {
        if (!Keys.Ctrl)
        {
            if (!e.Handled)
                e.Handled = _wheel.Turn(e.GetCurrentPoint(Root), Scroll.ViewportHeight, Lines ? MediaLayout.LineHeight : 48);
            return;
        }
        e.Handled = true;
        if (Lines)
            return;
        Tile *= e.GetCurrentPoint(Root).Properties.MouseWheelDelta > 0 ? 1.15 : 1 / 1.15;
        TileChanged?.Invoke(_tile);
    }

    void OnKey(object s, KeyRoutedEventArgs e)
    {
        if (_slim)
            return;
        int dx = 0, dy = 0;
        var page = Math.Max(1, (int)(Scroll.ViewportHeight / (Lines ? MediaLayout.LineHeight : _tile + 4)) - 1);
        switch (e.Key)
        {
            case VirtualKey.Left:
                dx = -1;
                break;
            case VirtualKey.Right:
                dx = 1;
                break;
            case VirtualKey.Up:
                dy = -1;
                break;
            case VirtualKey.Down:
                dy = 1;
                break;
            case VirtualKey.PageUp:
                dy = -page;
                break;
            case VirtualKey.PageDown:
                dy = page;
                break;
            case VirtualKey.Home or VirtualKey.End:
                Go(e.Key == VirtualKey.Home ? _layout.Move(-1, 0, 1) : _items.Count - 1);
                e.Handled = true;
                return;
            case VirtualKey.Enter:
                if (Current is { } c)
                {
                    e.Handled = true;
                    Opened?.Invoke(c);
                }
                return;
            case VirtualKey.Space:
                if (Current is { } c2)
                {
                    if (!_selected.Remove(c2.Path))
                        _selected.Add(c2.Path);
                    Marks();
                    e.Handled = true;
                }
                return;
            case VirtualKey.Escape:
                if (_selected.Count > 0)
                {
                    ClearSelection();
                    e.Handled = true;
                }
                return;
            case VirtualKey.A when Keys.Ctrl:
                SelectAll();
                e.Handled = true;
                return;
            case VirtualKey.C when Keys.Ctrl:
                Action?.Invoke("copy");
                e.Handled = true;
                return;
            case VirtualKey.X when Keys.Ctrl:
                Action?.Invoke("cut");
                e.Handled = true;
                return;
            case VirtualKey.V when Keys.Ctrl:
                Action?.Invoke("paste");
                e.Handled = true;
                return;
            case VirtualKey.Delete:
                Action?.Invoke("delete");
                e.Handled = true;
                return;
            case VirtualKey.F2:
                Action?.Invoke("rename");
                e.Handled = true;
                return;
            case VirtualKey.F5:
                Action?.Invoke("refresh");
                e.Handled = true;
                return;
            case VirtualKey.Back:
                Action?.Invoke("up");
                e.Handled = true;
                return;
            default:
                return;
        }
        if (Keys.Alt)
            return;
        e.Handled = true;
        Go(_layout.Move(_current, dx, dy));
    }

    void Go(int i)
    {
        if (i < 0 || i >= _items.Count)
            return;
        SetCurrent(i, true);
        if (Keys.Shift)
        {
            if (_anchor < 0)
                _anchor = i;
            _selected.Clear();
            Range(_anchor, i);
        }
        else
        {
            _selected.Clear();
            _selected.Add(Current!.Path);
            _anchor = i;
        }
        Marks();
    }

    void AcceptFiles()
    {
        Root.DragOver += (_, e) =>
        {
            if (FilesDropped == null || !e.DataView.Contains(StandardDataFormats.StorageItems))
                return;
            e.AcceptedOperation = Keys.Shift ? DataPackageOperation.Move : DataPackageOperation.Copy;
        };
        Root.Drop += async (_, e) =>
        {
            if (FilesDropped == null || !e.DataView.Contains(StandardDataFormats.StorageItems))
                return;
            var move = Keys.Shift;
            var files = (await e.DataView.GetStorageItemsAsync()).Select(i => i.Path).Where(p => p.Length > 0).ToList();
            if (files.Count > 0)
                FilesDropped(files, move);
        };
    }

    void OnDragStarting(MediaCell c, DragStartingEventArgs e) =>
        Carry(e, c.Item is not { } m ? [] : _selected.Contains(m.Path) ? [.. Selected.Select(x => x.Path)] : [m.Path]);

    /// <summary>Files are dragged out of the window.</summary>
    internal static async void Carry(DragStartingEventArgs e, List<string> paths)
    {
        if (paths.Count == 0)
        {
            e.Cancel = true;
            return;
        }
        var d = e.GetDeferral();
        try
        {
            var items = await Shell.Items(paths);
            if (items.Count == 0)
            {
                e.Cancel = true;
                return;
            }
            e.Data.SetStorageItems(items);
            e.Data.RequestedOperation = DataPackageOperation.Copy | DataPackageOperation.Move;
        }
        catch (Exception x)
        {
            Paths.LogError("drag", x);
            e.Cancel = true;
        }
        finally { d.Complete(); }
    }
}
