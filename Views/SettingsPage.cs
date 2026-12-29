using Safelight.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using static Safelight.Core.Loc;

namespace Safelight.Views;

/// <summary>The settings, one card for each. What is chosen works at once and is saved.</summary>
sealed partial class SettingsPage : UserControl
{
    readonly MainWindow _win;
    readonly Library _lib;
    readonly StackPanel _list = new() { MaxWidth = 820, Padding = new(32, 16, 32, 40), Spacing = 4 };

    static Settings S => Settings.Current;

    public SettingsPage(MainWindow win, Library lib)
    {
        _win = win;
        _lib = lib;
        Content = _list;
    }

    /// <summary>Shows everything as it is now.</summary>
    public void Fill()
    {
        _list.Children.Clear();
        _list.Children.Add(new TextBlock { Text = Tr("Settings"), Style = App.Look("TitleTextBlockStyle") });

        Head(Tr("Gallery folders"));
        foreach (var folder in S.EffectiveSources)
            _ = NoteIfGone(folder, Card(folder, Tr("The folder is not available"), Button(Tr("Remove"), () => SetSources(S.EffectiveSources.Where(x => x != folder))))!);
        Card(Tr("Add a folder"), Tr("Photos and videos from it and all its subfolders will appear in the gallery"), Button(Tr("Choose…"), async () =>
        {
            if (await _win.PickFolder() is { } folder && !S.EffectiveSources.Contains(folder, StringComparer.OrdinalIgnoreCase))
                SetSources(S.EffectiveSources.Append(folder));
        }));

        Head(Tr("Viewing"));
        Choice(Tr("Language"), null, ["English", "Русский"], S.Language == "ru" ? 1 : 0, i =>
        {
            S.Language = i == 1 ? "ru" : "en";
            Loc.Set(S.Language);
            DispatcherQueue.TryEnqueue(_win.ReloadShell);
        });
        string[] themes = ["System", "Light", "Dark"];
        Choice(Tr("Theme"), null, [Tr("Same as Windows"), Tr("Light"), Tr("Dark")], Math.Max(0, Array.IndexOf(themes, S.Theme)), i =>
        {
            S.Theme = themes[i];
            _win.ApplyTheme();
        });
        Choice(Tr("Mouse wheel"), Tr("Over the picture. Hold Ctrl for the other action. Over the bar below it the wheel always goes to the next or previous file. While you hold the left button on a picture, it goes to the next or previous file and the zoom stays. With Shift it changes the zoom"),
            [Tr("Next / previous"), Tr("Zoom")], S.WheelFlips ? 0 : 1, i => S.WheelFlips = i == 0);
        Switch(Tr("Show filmstrip"), Tr("Thumbnails of the other files at the bottom of the viewer. Press F to toggle"), S.ShowFilmstrip, on => S.ShowFilmstrip = on);
        Choice(Tr("Sidebar of the viewer"), Tr("To the left of the picture. Click a folder to look through it. Press B to show or hide the sidebar"),
            [Tr("Only folders"), Tr("Files inside the folders"), Tr("Folders above, files below")], (int)S.SideShows, i => S.SideShows = (SideShows)i);
        Switch(Tr("Play videos automatically"), null, S.AutoplayVideo, on => S.AutoplayVideo = on);
        Switch(Tr("Decode videos on the graphics card"), Tr("Faster and saves power. If Safelight crashes during a video, it switches this off itself at the next start"), S.VideoOnCard, on => S.VideoOnCard = on);
        Switch(Tr("Ask before deleting"), Tr("Files go to the Recycle Bin. Where there is none, Safelight always asks first"), S.ConfirmDelete, on => S.ConfirmDelete = on);
        Switch(Tr("Own folder instead of the Recycle Bin"), Tr("Deleted files are moved to the folder “{0}” in the root of the same drive, with the same subfolders. There you can look at them like any others. To restore everything, move the contents of that folder back to the root. It never empties itself: the space is free only after you delete the files there", Trash.Name), S.OwnTrash, on => S.OwnTrash = on);

        Head("Windows");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(Button(Shell.Registered ? Tr("Choose formats…") : Tr("Turn on…"), () =>
        {
            Shell.Register();
            Shell.OpenUri("ms-settings:defaultapps?registeredAppUser=Safelight");
            Fill();
        }));
        if (Shell.RegisteredExe != null)
            buttons.Children.Add(Button(Tr("Remove"), () =>
            {
                Shell.Unregister();
                Fill();
            }));
        Card(Tr("Open photos and videos in Safelight by default"), Tr("Adds Safelight to the Windows app list (registry entries of the current user) and opens Windows Settings, where you confirm the choice. “Remove” deletes these entries."), buttons);
        if (Thumbnails.Available)
            Switch(Tr("Picture previews in Explorer"), Tr("Files that open in Safelight by default show the picture itself instead of the app icon, also in the table view. Windows makes the thumbnails, Safelight adds the formats it does not know. Only the registry entries of Safelight are used; turning it off deletes them."), Thumbnails.Enabled, Thumbnails.Set);

        Head(Tr("Storage"));
        Card(Tr("Thumbnail cache"), $"{ViewerView.SizeText(Cache.Bytes)}  ·  {Paths.Data}", Button(Tr("Clear"), async () =>
        {
            await Task.Run(Cache.Clear);
            ThumbService.Reset();
            Fill();
            _lib.Rescan();
        }));
        Card($"Safelight {typeof(App).Assembly.GetName().Version?.ToString(3)}", Tr("Portable: settings and cache are kept in the Data folder next to the app"), Button(Tr("Open folder"), () => Shell.OpenFolder(Paths.App)));
    }

    void SetSources(IEnumerable<string> folders)
    {
        S.Sources = [.. folders];
        S.Save();
        if (_lib.Opened)
            _lib.Open(S.EffectiveSources);
        Fill();
    }

    static async Task NoteIfGone(string folder, TextBlock note)
    {
        note.Visibility = Visibility.Collapsed;
        if (!await Task.Run(() => Directory.Exists(folder)))
            note.Visibility = Visibility.Visible;
    }

    // ---- what the page is made of ----

    void Head(string text) => _list.Children.Add(new TextBlock { Text = text, Style = App.Look("BodyStrongTextBlockStyle"), Margin = new(0, 20, 0, 6) });

    /// <returns>The small text.</returns>
    TextBlock? Card(string title, string? note, FrameworkElement control)
    {
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
        var small = note == null ? null : new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.7 };
        if (small != null)
            texts.Children.Add(small);
        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        var card = new Grid { ColumnSpacing = 16 };
        card.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        card.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        card.Children.Add(texts);
        card.Children.Add(control);
        _list.Children.Add(new Border { Child = card, Style = App.Look("Card") });
        return small;
    }

    static Button Button(string text, Action click)
    {
        var b = new Button { Content = text };
        b.Click += (_, _) => click();
        return b;
    }

    void Switch(string title, string? note, bool on, Action<bool> set)
    {
        var s = new ToggleSwitch { IsOn = on, OnContent = "", OffContent = "", MinWidth = 0 };
        AutomationProperties.SetName(s, title);
        s.Toggled += (_, _) =>
        {
            set(s.IsOn);
            S.Save();
        };
        Card(title, note, s);
    }

    void Choice(string title, string? note, string[] items, int selected, Action<int> set)
    {
        // While its list is open, a box without a width of its own gets small, and the list opens beside its place
        var widest = items.Max(x =>
        {
            var text = new TextBlock { Text = x };
            text.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
            return text.DesiredSize.Width;
        });
        const double Arrow = 52;
        var box = new ComboBox { ItemsSource = items, SelectedIndex = selected, MinWidth = Math.Ceiling(widest) + Arrow };
        AutomationProperties.SetName(box, title);
        box.SelectionChanged += (_, _) =>
        {
            set(box.SelectedIndex);
            S.Save();
        };
        Card(title, note, box);
    }
}
