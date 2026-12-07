using System;
using System.Text.Json;
using RainWorldDesktopPet.Core;
using SlugcatLinux.Platform;

namespace RainWorldDesktopPet.Desktop
{
    /// <summary>
    /// Linux replacement for the GetCursorPos/GetAsyncKeyState MouseTracker (same public API).
    /// Position comes from Hyprland's cursorpos (logical pixels). Button state is reported by the
    /// overlay surface's own pointer events (stage 4); until then <see cref="ReportButtons"/> is
    /// how a platform layer feeds clicks in.
    /// </summary>
    public sealed class MouseTracker
    {
        private Vec2 lastPosition;
        private Vec2 velocity;
        private bool initialized;
        private bool leftDown;
        private bool clickPending;
        private int seenPressSerial;
        private static int pressSerial;

        /// <summary>Optional cursor source (desktop/logical pixels); null = ask Hyprland.</summary>
        public static Func<Vec2?> CursorSource { get; set; }

        /// <summary>Last left-button state reported by the window backend (shared with NativeMethods).</summary>
        internal static volatile bool LeftButtonDown;

        /// <summary>Current cursor in desktop pixels, or null when unknown.</summary>
        internal static Vec2? QueryDesktopCursor() => CursorSource != null ? CursorSource() : QueryHyprland();

        public Vec2 Position { get; private set; }
        public Vec2 Velocity { get { return velocity; } }

        public bool ConsumeClick()
        {
            bool result = clickPending;
            clickPending = false;
            return result;
        }

        public void ReportButtons(bool left)
        {
            if (left && !leftDown) clickPending = true;
            leftDown = left;
            LeftButtonDown = left;
        }

        /// <summary>
        /// Left-button state from the overlay. On Wayland only presses on our own surfaces are
        /// visible (the Windows build sees every click on the desktop).
        /// </summary>
        internal static void ReportLeftButton(bool down)
        {
            if (down && !LeftButtonDown) System.Threading.Interlocked.Increment(ref pressSerial);
            LeftButtonDown = down;
        }

        public void Sample(double elapsedSeconds)
        {
            int serial = System.Threading.Volatile.Read(ref pressSerial);
            if (serial != seenPressSerial)
            {
                seenPressSerial = serial;
                clickPending = true;
            }
            Vec2? desktop = QueryDesktopCursor();
            if (!desktop.HasValue) return;
            Position = DesktopWorldTransform.ToSimulation(desktop.Value);
            if (!initialized)
            {
                initialized = true;
                lastPosition = Position;
                return;
            }
            if (elapsedSeconds > 0.0001)
            {
                Vec2 instantaneous = (Position - lastPosition) / elapsedSeconds;
                velocity = Vec2.Lerp(velocity, instantaneous, 0.35);
            }
            lastPosition = Position;
        }

        internal static Vec2? QueryHyprland()
        {
            using (JsonDocument doc = HyprlandIpc.RequestJson("cursorpos"))
            {
                if (doc == null) return null;
                return new Vec2(doc.RootElement.GetProperty("x").GetDouble(), doc.RootElement.GetProperty("y").GetDouble());
            }
        }
    }
}
