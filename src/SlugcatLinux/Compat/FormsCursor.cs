using System.Drawing;
using RainWorldDesktopPet.Desktop;

namespace System.Windows.Forms
{
    /// <summary>Only Cursor.Position is used by the shared code.</summary>
    public static class Cursor
    {
        public static Point Position
        {
            get
            {
                NativeMethods.Point p;
                return NativeMethods.GetCursorPos(out p) ? new Point(p.X, p.Y) : Point.Empty;
            }
        }
    }
}
