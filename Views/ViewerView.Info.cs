using Safelight.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Safelight.Core.Loc;

namespace Safelight.Views;

/// <summary>What is written about the file.</summary>
public sealed partial class ViewerView
{
    void Status()
    {
        if (Current is not { } m)
        {
            StatusText.Text = "";
            return;
        }
        var s = new List<string>();
        if (m.Width > 0)
            s.Add($"{m.Width} × {m.Height}");
        s.Add(SizeText(m.Size));
        if (_list.Count > 1)
            s.Add(Tr("{0} of {1}", _index + 1, _list.Count));
        StatusText.Text = string.Join("   |   ", s);
    }

    public static string SizeText(long bytes) => bytes switch
    {
        < 1 << 10 => $"{bytes} {Tr("B")}",
        < 1 << 20 => $"{bytes / 1024.0:0} {Tr("KB")}",
        < 1 << 30 => $"{bytes / 1048576.0:0.0} {Tr("MB")}",
        _ => $"{bytes / 1073741824.0:0.00} {Tr("GB")}"
    };

    /// <summary>The file that the pane tells about.</summary>
    MediaItem? _told;
    bool Info => InfoPane.Visibility == Visibility.Visible;

    void InfoVisible()
    {
        InfoPane.Visibility = InfoBtn.IsChecked == true && !_full ? Visibility.Visible : Visibility.Collapsed;
        if (!Info || Current is not { } m)
            return;
        if (_told != m)
            WriteInfo(m, []);
        _ = FillInfo(m, _open.Token);
    }

    /// <summary>What is known without opening the file. When another file was open, its details stay for a moment: mostly the new ones come at once, and nothing flickers.</summary>
    async Task BeginInfo(MediaItem m, CancellationToken ct)
    {
        if (_told != null)
            await Task.Delay(250);
        if (Info && !ct.IsCancellationRequested && _told != m)
            WriteInfo(m, []);
    }

    async Task FillInfo(MediaItem m, CancellationToken ct)
    {
        if (!Info)
            return;
        var more = await Task.Run(() =>
        {
            try
            {
                if (!m.Read && !m.Offline)
                    MetaReader.Fill(m);
                return MetaReader.Details(m.Path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        });
        if (ct.IsCancellationRequested || Current != m)
            return;
        WriteInfo(m, more);
        if (!m.IsVideo || _video is not { } video)
            return;
        // The rest is known when the video plays
        await video.Shown;
        await Task.Delay(400);
        if (ct.IsCancellationRequested || Current != m || video.Path != m.Path)
            return;
        var inside = await video.Details();
        if (ct.IsCancellationRequested || Current != m || inside.Count == 0)
            return;
        more.InsertRange(0, inside);
        WriteInfo(m, more);
    }

    /// <param name="more">What is written inside the file.</param>
    void WriteInfo(MediaItem m, List<(string, string)> more)
    {
        _told = m;
        InfoList.Children.Clear();
        Add(Tr("File name"), m.Name);
        if (m.Taken is { } taken)
            AddDate(Tr("Date taken"), taken);
        AddDate(Tr("Date created"), m.Created);
        AddDate(Tr("Date modified"), m.Modified);
        if (m.Width > 0)
            Add(Tr("Size"), $"{m.Width} × {m.Height}  ·  {(double)m.Width * m.Height / 1e6:0.0} {Tr("MP")}  ·  {SizeText(m.Size)}");
        else
            Add(Tr("Size"), SizeText(m.Size));
        foreach (var (label, value) in more)
            Add(label, value, label == Tr("Location") ? () => ShowOnMap(value) : null);
        Add(Tr("Folder"), FolderOf(m), () => Shell.Reveal(m.Path));
        Status();

        static void ShowOnMap(string place) =>
            Shell.OpenUri("https://www.openstreetmap.org/?mlat=" + place.Replace(", ", "&mlon=") + "#map=15/" + place.Replace(", ", "/"));

        void Add(string label, string value, Action? click = null)
        {
            var p = new StackPanel { Spacing = 2 };
            p.Children.Add(new TextBlock { Text = label, Style = App.Look("Label") });
            if (click == null)
                p.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            else
            {
                var b = new HyperlinkButton { Content = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap }, Padding = new(0) };
                b.Click += (_, _) => click();
                p.Children.Add(b);
            }
            InfoList.Children.Add(p);
        }

        void AddDate(string label, DateTime d)
        {
            if (MediaItem.Known(d))
                Add(label, d.ToString("d MMMM yyyy, HH:mm", Culture));
        }
    }
}
