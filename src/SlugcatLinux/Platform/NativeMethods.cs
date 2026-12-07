using System;

namespace RainWorldDesktopPet.Desktop
{
    /// <summary>The few user32 calls the shared code makes, answered from Hyprland instead.</summary>
    internal static class NativeMethods
    {
        internal const int VK_LBUTTON = 0x01;

        internal struct Point
        {
            internal int X;
            internal int Y;
        }

        internal static bool GetCursorPos(out Point point)
        {
            point = new Point();
            var cursor = MouseTracker.QueryDesktopCursor();
            if (!cursor.HasValue) return false;
            point.X = (int)Math.Round(cursor.Value.X);
            point.Y = (int)Math.Round(cursor.Value.Y);
            return true;
        }

        // Win32 semantics: high bit set while the key is down.
        internal static short GetAsyncKeyState(int virtualKey)
            => virtualKey == VK_LBUTTON && MouseTracker.LeftButtonDown ? unchecked((short)0x8000) : (short)0;
    }
}
