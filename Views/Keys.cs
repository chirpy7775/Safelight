using Microsoft.UI.Input;
using Windows.System;
using Windows.UI.Core;

namespace Safelight.Views;

static class Keys
{
    static bool Down(VirtualKey k) => InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(CoreVirtualKeyStates.Down);

    public static bool Ctrl => Down(VirtualKey.Control);
    public static bool Shift => Down(VirtualKey.Shift);
    public static bool Alt => Down(VirtualKey.Menu);
}
