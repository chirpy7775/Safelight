using Safelight.Core;

namespace Safelight.Views;

/// <summary>The current tile and the selected ones.</summary>
public sealed partial class MediaGrid
{
    public MediaItem? Current => _current >= 0 && _current < _items.Count ? _items[_current] as MediaItem : null;
    public List<MediaItem> Selected => _items.OfType<MediaItem>().Where(m => _selected.Contains(m.Path)).ToList();

    /// <summary>What a command applies to: the selection, or the current tile.</summary>
    public List<MediaItem> Targets => _selected.Count > 0 ? Selected : Current is { } c ? [c] : [];

    public int SelectedCount => _selected.Count;

    public void ClearSelection()
    {
        if (_selected.Count == 0)
            return;
        _selected.Clear();
        Repaint();
    }

    public void SelectAll()
    {
        foreach (var m in _items.OfType<MediaItem>())
            _selected.Add(m.Path);
        Repaint();
    }

    void Range(int a, int b)
    {
        for (int i = Math.Min(a, b), e = Math.Max(a, b); i <= e; i++)
            if (i >= 0 && i < _items.Count && _items[i] is MediaItem m)
                _selected.Add(m.Path);
    }

    void SetCurrent(int i, bool scroll)
    {
        if (i < 0 || i >= _items.Count)
            return;
        _current = i;
        if (scroll)
        {
            var r = _layout.RectOf(i);
            double top = Top, h = Scroll.ViewportHeight;
            if (r.Y < top + 8)
                JumpTo(r.Y - (i <= 1 ? MediaLayout.HeaderHeight : 8));
            else if (r.Bottom + 8 > top + h)
                JumpTo(r.Bottom + 8 - h);
        }
        CurrentChanged?.Invoke(Current);
    }

    /// <summary>After returning from the viewer: show the photo that was open last.</summary>
    public void Reveal(string path)
    {
        var i = _items.FindIndex(o => o is MediaItem m && string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase));
        if (i < 0)
            return;
        SetCurrent(i, true);
        _selected.Clear();
        _selected.Add(path);
        _anchor = i;
        Marks();
        FocusGrid();
    }

    /// <summary>Marks the file that is open in the viewer.</summary>
    public void Point(int i)
    {
        _current = i;
        _selected.Clear();
        if (Current is { } m)
            _selected.Add(m.Path);
        Marks();
        DispatcherQueue.TryEnqueue(ToMiddle);   // the new rows are measured first
    }

    /// <summary>The marked file comes into the middle when it is out of sight.</summary>
    void ToMiddle()
    {
        if (Current == null)
            return;
        Scroll.UpdateLayout();
        if (Scroll.ViewportHeight <= 0 || InSight)
            return;
        var r = _layout.RectOf(_current);
        JumpTo(r.Y + r.Height / 2 - Scroll.ViewportHeight / 2);
    }

    bool InSight => Current != null && _layout.RectOf(_current) is var r && r.Y >= Top && r.Bottom <= Top + Scroll.ViewportHeight;

    void Marks()
    {
        foreach (var (i, c) in _live)
            if (c.Item is { } m)
                c.Mark(_selected.Contains(m.Path), i == _current);
        Ask();
        SelectionChanged?.Invoke();
    }
}
