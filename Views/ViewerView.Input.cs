using Safelight.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace Safelight.Views;

/// <summary>The mouse, the wheel and the keys.</summary>
public sealed partial class ViewerView
{
    int _turned;                        // the wheel, since the last file
    Windows.Foundation.Point _pointer;  // hiding the bars also raises "moved" without any movement

    void ListenToInput()
    {
        Canvas.Swiped += step => Go(step);
        Canvas.DoubleClicked += () => Left?.Invoke();
        Canvas.TripleClicked += () => _win.ToggleFullScreen();
        Canvas.ZoomChanged += OnZoom;
        ZoomSlider.ValueChanged += (_, e) => { if (!_movingSlider) Canvas.ZoomTo(Math.Pow(2, e.NewValue)); };
        Stage.PointerWheelChanged += OnWheel;
        Stage.PointerMoved += (_, e) => ShowArrows(e);
        Stage.PointerExited += (_, _) => PrevBtn.Opacity = NextBtn.Opacity = 0;
        Stage.RightTapped += (_, e) =>
        {
            MoreMenu.ShowAt(Stage, new FlyoutShowOptions { Position = e.GetPosition(Stage) });
            e.Handled = true;
        };
        Bottom.Background = new SolidColorBrush(Colors.Transparent);   // without it the wheel passes through the empty places
        Bottom.PointerWheelChanged += (_, e) =>
        {
            Flip(e.GetCurrentPoint(Bottom).Properties.MouseWheelDelta);
            e.Handled = true;
        };
        Root.PointerMoved += (_, e) =>
        {
            var p = e.GetCurrentPoint(Root).Position;
            if (_full && !Canvas.Held && Math.Abs(p.X - _pointer.X) + Math.Abs(p.Y - _pointer.Y) > 2)
                WakeBars(p.Y);
            _pointer = p;
        };
        PointerPressed += OnSideButtons;
        PreviewKeyDown += OnKey;
        // A click on the picture or a closed menu leaves nothing focused, and then no key reaches the viewer.
        AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => KeepFocus()), true);
        LostFocus += (_, _) => KeepFocus();
        MoreMenu.Closed += (_, _) => KeepFocus();
    }

    void KeepFocus() => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
    {
        if (!IsLoaded || XamlRoot == null || VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Any(p => p.Child is not ToolTip))
            return;
        for (var e = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject; e != null; e = VisualTreeHelper.GetParent(e))
            if (e == this)
                return;
        Focus(FocusState.Programmatic);
    });

    /// <summary>"Back" and "forward" of the mouse.</summary>
    void OnSideButtons(object s, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(this).Properties;
        if (!p.IsXButton1Pressed && !p.IsXButton2Pressed)
            return;
        Go(p.IsXButton1Pressed ? -1 : 1);
        e.Handled = true;
    }

    void OnWheel(object s, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(Canvas);
        var d = p.Properties.MouseWheelDelta;
        e.Handled = true;
        if (d == 0)
            return;
        // Through the magnifier the same place of the next picture is seen
        if (Canvas.Held)
        {
            if (Keys.Shift)
                Canvas.MagnifyBy(Math.Pow(1.25, d / 120.0));
            else
                Flip(d);
        }
        else if (Settings.Current.WheelFlips != Keys.Ctrl)
            Flip(d);
        else if (Playing)
            _video?.VolumeBy(d > 0 ? 5 : -5);
        else
            Canvas.ZoomBy(Math.Pow(1.25, d / 120.0), p.Position);
    }

    /// <summary>A file for a click of the wheel. A touchpad sends many small parts of a click.</summary>
    void Flip(int delta)
    {
        if (Math.Sign(delta) != Math.Sign(_turned))
            _turned = 0;
        for (_turned += delta; Math.Abs(_turned) >= 120; _turned -= 120 * Math.Sign(_turned))
            Go(_turned > 0 ? -1 : 1);
    }

    /// <summary>The arrows appear at the sides of the picture, when the mouse is near.</summary>
    void ShowArrows(PointerRoutedEventArgs e)
    {
        if (Canvas.Held)
        {
            PrevBtn.Opacity = NextBtn.Opacity = 0;
            return;
        }
        var x = e.GetCurrentPoint(Stage).Position.X;
        var w = Stage.ActualWidth;
        var zone = Math.Min(180, w / 3);
        PrevBtn.Opacity = x < zone && PrevBtn.IsEnabled ? 1 : 0;
        NextBtn.Opacity = x > w - zone && NextBtn.IsEnabled ? 1 : 0;
    }

    void UpdateArrows()
    {
        PrevBtn.IsEnabled = _index > 0;
        NextBtn.IsEnabled = _index < _list.Count - 1;
        if (!PrevBtn.IsEnabled)
            PrevBtn.Opacity = 0;
        if (!NextBtn.IsEnabled)
            NextBtn.Opacity = 0;
    }

    void OnKey(object s, KeyRoutedEventArgs e)
    {
        bool ctrl = Keys.Ctrl, shift = Keys.Shift, video = Playing;
        if (Keys.Alt && e.Key != VirtualKey.Enter)
            return;
        e.Handled = true;
        switch (e.Key)
        {
            case VirtualKey.Left when ctrl && video:
                _video?.SeekBy(-5);
                break;
            case VirtualKey.Right when ctrl && video:
                _video?.SeekBy(5);
                break;
            case VirtualKey.Left or VirtualKey.PageUp:
                Go(-1);
                break;
            case VirtualKey.Right or VirtualKey.PageDown:
                Go(1);
                break;
            case VirtualKey.Up when video:
                _video?.VolumeBy(5);
                break;
            case VirtualKey.Down when video:
                _video?.VolumeBy(-5);
                break;
            case VirtualKey.Up:
                Canvas.ZoomBy(1.25);
                break;
            case VirtualKey.Down:
                Canvas.ZoomBy(0.8);
                break;
            case VirtualKey.Home:
                if (_list.Count > 0)
                    Go(-_index);
                break;
            case VirtualKey.End:
                if (_list.Count > 0)
                    Go(_list.Count - 1 - _index);
                break;
            case VirtualKey.Space:
                if (video)
                    _video?.TogglePlay();
                else
                    Go(1);
                break;
            case VirtualKey.M when video:
                _video?.ToggleMute();
                break;
            case VirtualKey.Escape:
                if (_full)
                    _win.ToggleFullScreen();
                else
                    BackRequested?.Invoke();
                break;
            case VirtualKey.F11 or VirtualKey.Enter:
                _win.ToggleFullScreen();
                break;
            case VirtualKey.F5:
                SlideShow();
                break;
            case VirtualKey.Delete:
                _ = Delete();
                break;
            case VirtualKey.C when ctrl:
                _ = Copy();
                break;
            case VirtualKey.P when ctrl:
                Command("print");
                break;
            case VirtualKey.R when ctrl:
                _ = Rotate(!shift);
                break;
            case VirtualKey.Number0 or VirtualKey.NumberPad0 when ctrl:
                Canvas.Fit();
                break;
            case VirtualKey.Number1 or VirtualKey.NumberPad1 when ctrl:
                Canvas.ZoomTo(1);
                break;
            case VirtualKey.Add or (VirtualKey)187:
                Canvas.ZoomBy(1.25);
                break;
            case VirtualKey.Subtract or (VirtualKey)189:
                Canvas.ZoomBy(0.8);
                break;
            case VirtualKey.F when !ctrl:
                ShowStrip(StripBtn.IsChecked != true);
                break;
            case VirtualKey.B when !ctrl:
                ShowSide(SideBtn.IsChecked != true);
                break;
            case VirtualKey.F2 when shift:
                _ = Rename();
                break;
            case VirtualKey.I:
                ShowInfo(InfoBtn.IsChecked != true);
                break;
            default:
                e.Handled = false;
                break;
        }
    }
}
