using Safelight.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Safelight.Core.Loc;

namespace Safelight.Views;

public sealed partial class RenameRow(string from, string to, string note)
{
    public string From { get; } = from;
    public string To { get; } = to;
    public string Note { get; } = note;
    public double Arrow { get; } = to.Length > 0 ? 0.6 : 0;
}

/// <summary>New names for many files after a template, by the date of the photo in the first place. All of them can be seen before anything happens and taken back after that.</summary>
public sealed partial class BatchRenameDialog : ContentDialog
{
    static Settings S => Settings.Current;
    static readonly string[] Templates = [BatchRename.ByDate, "$Y-$M-$D $H-$N-$S", "$Y$M$D_###", "*_###", "$P_###"];

    readonly List<(string text, IReadOnlyList<MediaItem> files)> _scopes;
    readonly Func<Task>? _before;
    readonly Delay _typing;
    Dictionary<string, HashSet<string>> _there = [];
    List<NewName> _plan = [];
    List<(string from, string to)> _undo = [];
    CancellationTokenSource _read = new();
    int _planning;
    bool _known, _busy, _done;

    /// <summary>The files under their new names, by the old paths.</summary>
    public event Action<IReadOnlyDictionary<string, MediaItem>>? Renamed;

    IReadOnlyList<MediaItem> Files => _scopes[Math.Max(0, Scope.SelectedIndex)].files;

    /// <param name="before">Is waited for before the files are touched.</param>
    public BatchRenameDialog(IReadOnlyList<(string text, IReadOnlyList<MediaItem> files)> scopes, Func<Task>? before)
    {
        _typing = new(120, () => _ = Plan());   // the boxes report their first texts at once
        InitializeComponent();
        _scopes = [.. scopes];
        _before = before;
        Scope.ItemsSource = scopes.Select(s => s.text).ToList();
        Scope.SelectedIndex = 0;
        Scope.IsEnabled = scopes.Count > 1;
        Extension.ItemsSource = new[] { Tr("No change"), Tr("lower case"), Tr("UPPER CASE") };
        Extension.SelectedIndex = (int)S.RenameExtension;
        NameBox.Text = S.RenameTemplate;
        Signs.Text = Tr("$Y $M $D: year, month, day   ·   $H $N $S: hour, minute, second") + "\n" + Tr("*: old name   ·   #: number, a sign for each digit   ·   $P: name of the folder");
        FillExamples();
        Examples.Opening += (_, _) => FillExamples();
        Scope.SelectionChanged += (_, _) => _ = Load();
        PrimaryButtonClick += (x, e) =>
        {
            e.Cancel = true;
            if (Ready)
                _ = Rename();
        };
        SecondaryButtonClick += (x, e) =>
        {
            e.Cancel = true;
            if (!_busy && _done)
                _ = Undo();
        };
        Closing += (_, e) =>
        {
            if (_busy)
                e.Cancel = true;
            else
            {
                _read.Cancel();
                _typing.Stop();
                if (XamlRoot is { } x)
                    x.Changed -= Resized;
            }
        };
        Opened += (_, _) =>
        {
            XamlRoot.Changed += Resized;
            NameBox.Focus(FocusState.Programmatic);
            NameBox.SelectAll();
        };
        Loaded += (_, _) =>
        {
            Fit();
            _ = Load();
        };
    }

    void Resized(XamlRoot s, XamlRootChangedEventArgs e) => Fit();

    void Fit()
    {
        Root.Width = Math.Clamp(XamlRoot.Size.Width - 112, 300, 860);
        Root.Height = Math.Clamp(XamlRoot.Size.Height - 220, 200, 560);
    }

    string Text => NameBox.Text.Trim();
    NewExtension Ext => (NewExtension)Math.Max(0, Extension.SelectedIndex);
    long Start => double.IsNaN(First.Value) ? 1 : (long)First.Value;

    void Changed(object s, TextChangedEventArgs e) => Again();
    void First_Changed(NumberBox s, NumberBoxValueChangedEventArgs e) => Again();
    void Extension_Changed(object s, SelectionChangedEventArgs e) => Again();

    void Again()
    {
        _planning++;
        Allow(false);
        _typing.Start();
    }

    void FillExamples()
    {
        Examples.Items.Clear();
        foreach (var t in Templates)
        {
            var sample = Files.Count > 0 ? Path.GetFileNameWithoutExtension(BatchRename.Plan([Files[0]], t, 1, NewExtension.Same, _there)[0].To) : "";
            var i = new MenuFlyoutItem { Text = t, KeyboardAcceleratorTextOverride = sample };
            i.Click += (_, _) =>
            {
                NameBox.Text = t;
                NameBox.Focus(FocusState.Programmatic);
            };
            Examples.Items.Add(i);
        }
    }

    // ---- what comes out ----

    bool Ready => !_busy && !_done && IsPrimaryButtonEnabled;

    void Allow(bool on, int n = 0)
    {
        IsPrimaryButtonEnabled = on;
        if (!_done)
            PrimaryButtonText = n > 0 ? Tr("Rename ({0:N0})", n) : Tr("Rename");
    }

    void Say(string text, bool wait = false)
    {
        StatusText.Text = text;
        Ring.IsActive = wait;
        Ring.Visibility = wait ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Dates that nobody has asked for yet are read from the files, and that takes time.</summary>
    async Task Load()
    {
        _read.Cancel();
        var ct = (_read = new()).Token;
        var files = Files;
        _known = false;
        _planning++;
        Allow(false);
        List.ItemsSource = null;
        Say(Tr("Reading the dates…"), true);
        try
        {
            var there = await Task.Run(() => BatchRename.Names(files), ct);
            var n = 0;
            foreach (var part in files.Where(m => !m.Read && !m.Offline).Chunk(200))
            {
                await Task.Run(() => FolderReader.ReadDates(part, ct), ct);
                if (ct.IsCancellationRequested)
                    return;
                Say(Tr("Reading the dates…") + $"  {n += part.Length:N0}", true);
            }
            if (ct.IsCancellationRequested)
                return;
            _there = there;
            _known = true;
            await Plan();
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Paths.LogError("batch rename", e);
            Say(e.Message);
        }
    }

    async Task Plan()
    {
        if (!_known || _busy || _done)
            return;
        First.IsEnabled = BatchRename.HasNumber(Text);
        var ticket = ++_planning;
        var (files, template, start, ext, there) = (Files, Text, Start, Ext, _there);
        var wrong = template.Length == 0 ? Tr("Type a new name") : !BatchRename.Allowed(template) ? Tr("The name contains characters that are not allowed") : null;
        if (wrong != null)
        {
            List.ItemsSource = null;
            Allow(false);
            Say(wrong);
            return;
        }
        var dated = BatchRename.HasDate(template);
        var (plan, rows) = await Task.Run(() =>
        {
            var p = BatchRename.Plan(files, template, start, ext, there);
            return (p, p.Select(x => new RenameRow(Path.GetFileName(x.From), Path.GetFileName(x.To), x.From == x.To ? Tr("no change")
                : !dated || x.Date == DateFrom.Picture ? "" : x.Date == DateFrom.Name ? Tr("date from the old name") : Tr("date of the file"))).ToList());
        });
        if (ticket != _planning || _busy || _done)
            return;
        _plan = plan;
        List.ItemsSource = rows;
        var n = plan.Count(x => x.From != x.To);
        var old = dated ? plan.Count(x => x.From != x.To && x.Date == DateFrom.File) : 0;
        Say(n == 0 ? Tr("All files are called so already") : old == 0 ? "" : Tr("No date taken: {0:N0}. The date of the file is used for them", old));
        Allow(n > 0, n);
    }

    // ---- doing it ----

    async Task Rename()
    {
        S.RenameTemplate = Text;
        S.RenameExtension = Ext;
        S.Save();
        var failed = await Move([.. _plan.Where(x => x.From != x.To).Select(x => (x.From, x.To))]);
        _done = true;
        DefaultButton = ContentDialogButton.Close;
        PrimaryButtonText = "";
        CloseButtonText = Tr("Close");
        SecondaryButtonText = _undo.Count > 0 ? Tr("Undo") : "";
        List.ItemsSource = failed.Concat(_undo.Select(x => new RenameRow(Path.GetFileName(x.to), Path.GetFileName(x.from), ""))).ToList();
        Say(Tr("Renamed: {0:N0}", _undo.Count) + (failed.Count > 0 ? "   ·   " + Tr("Not renamed: {0:N0}", failed.Count) : ""));
    }

    async Task Undo()
    {
        var failed = await Move(_undo);
        var n = _undo.Count;
        _done = false;
        SecondaryButtonText = "";
        CloseButtonText = Tr("Cancel");
        DefaultButton = ContentDialogButton.Primary;
        NameBox.IsEnabled = ExamplesBtn.IsEnabled = Extension.IsEnabled = true;
        Scope.IsEnabled = _scopes.Count > 1;
        NameBox.Focus(FocusState.Programmatic);   // the button that had it is gone, and without it Enter does nothing
        await Load();
        Say(Tr("The old names are back: {0:N0}", n) + (failed.Count > 0 ? "   ·   " + Tr("Not renamed: {0:N0}", failed.Count) : ""));
    }

    static string Why(Exception e) => e switch
    {
        UnauthorizedAccessException => Tr("no access"),
        FileNotFoundException => Tr("the file is gone"),
        _ => (e.HResult & 0xFFFF) switch { 32 or 33 => Tr("in use by another app"), 80 or 183 => Tr("this name is taken"), _ => e.Message }
    };

    /// <summary>What was renamed can be taken back with the names in <see cref="_undo"/>.</summary>
    /// <returns>What was not, and why.</returns>
    async Task<List<RenameRow>> Move(List<(string from, string to)> names)
    {
        _busy = true;
        _planning++;
        Allow(false);
        IsSecondaryButtonEnabled = false;
        Scope.IsEnabled = NameBox.IsEnabled = ExamplesBtn.IsEnabled = First.IsEnabled = Extension.IsEnabled = false;
        Say(Tr("Renaming…"), true);
        _undo = [];
        try
        {
            if (_before != null)
                await _before();
            var items = _scopes.SelectMany(s => s.files).DistinctBy(m => m.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(m => m.Path, StringComparer.OrdinalIgnoreCase);
            var (done, failed, now) = await Task.Run(() =>
            {
                var (d, f) = BatchRename.Run(names);
                var n = d.ToDictionary(x => x.from, x => items[x.from].At(x.to), StringComparer.OrdinalIgnoreCase);
                Cache.Renamed([.. n.Select(x => (items[x.Key], x.Value))]);
                return (d, f, n);
            });
            for (var i = 0; i < _scopes.Count; i++)
                _scopes[i] = (_scopes[i].text, [.. _scopes[i].files.Select(m => now.GetValueOrDefault(m.Path, m))]);
            _undo = [.. done.Select(x => (x.to, x.from))];
            if (now.Count > 0)
                Renamed?.Invoke(now);
            return [.. failed.Select(x => new RenameRow(Path.GetFileName(x.path), "", Why(x.why)))];
        }
        catch (Exception e)
        {
            Paths.LogError("batch rename", e);
            return [new RenameRow("", "", e.Message)];
        }
        finally
        {
            _busy = false;
            IsSecondaryButtonEnabled = true;
        }
    }
}
