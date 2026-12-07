using System;
using System.Runtime.InteropServices;
using System.Text;

namespace SlugcatLinux.Platform
{
    /// <summary>P/Invoke surface of native/slugoverlay.c (one layer-shell surface per output).</summary>
    internal sealed class WaylandOverlay : IDisposable
    {
        private const string Lib = "slugoverlay";
        private IntPtr ctx;

        [DllImport(Lib)] private static extern IntPtr so_open(string ns);
        [DllImport(Lib)] private static extern void so_close(IntPtr ctx);
        [DllImport(Lib)] private static extern int so_dispatch(IntPtr ctx, int timeoutMs);
        [DllImport(Lib)] private static extern int so_output_count(IntPtr ctx);
        [DllImport(Lib)] private static extern int so_output_info(IntPtr ctx, int index, byte[] name, int nameLen,
            out int logicalW, out int logicalH, out int scale120);
        [DllImport(Lib)] private static extern int so_begin_frame(IntPtr ctx, int index, out IntPtr data,
            out int stride, out int width, out int height);
        [DllImport(Lib)] private static extern void so_end_frame(IntPtr ctx, int index, int x, int y, int w, int h);
        [DllImport(Lib)] private static extern void so_set_input_rects(IntPtr ctx, int index, int[] rects, int count);
        [DllImport(Lib)] private static extern int so_next_event(IntPtr ctx, out int type, out int output,
            out double x, out double y, out uint button, out int pressed);
        [DllImport(Lib)] private static extern void so_set_cursor(IntPtr ctx, uint shape);

        internal enum PointerEventType { Enter = 1, Leave = 2, Motion = 3, Button = 4 }

        internal const uint ButtonLeft = 0x110;
        internal const uint ButtonRight = 0x111;

        /// <summary>wp_cursor_shape_device_v1 shapes used by the overlay.</summary>
        internal enum CursorShape : uint { Default = 1, Pointer = 4, Grab = 16, Grabbing = 17 }

        internal struct PointerEvent
        {
            internal PointerEventType Type;
            internal int Output;      // output index, -1 if unknown
            internal double X, Y;     // surface-local logical pixels
            internal uint Button;
            internal bool Pressed;
        }

        internal bool TryNextEvent(out PointerEvent e)
        {
            e = new PointerEvent();
            if (so_next_event(ctx, out int type, out e.Output, out e.X, out e.Y, out e.Button, out int pressed) == 0)
                return false;
            e.Type = (PointerEventType)type;
            e.Pressed = pressed != 0;
            return true;
        }

        internal void SetCursor(CursorShape shape) => so_set_cursor(ctx, (uint)shape);

        internal struct OutputInfo
        {
            internal int Index;
            internal string Name;
            internal int LogicalWidth, LogicalHeight;
            internal double Scale;
        }

        internal struct FrameBuffer
        {
            internal IntPtr Data;
            internal int Stride, Width, Height;
            internal bool Fresh;
        }

        private WaylandOverlay(IntPtr ctx) { this.ctx = ctx; }

        internal static WaylandOverlay Open(string ns)
        {
            IntPtr ctx = so_open(ns);
            return ctx == IntPtr.Zero ? null : new WaylandOverlay(ctx);
        }

        /// <summary>-1: disconnected; 1: outputs changed; 0: nothing notable.</summary>
        internal int Dispatch(int timeoutMs) => so_dispatch(ctx, timeoutMs);

        internal int OutputSlots => so_output_count(ctx);

        internal bool TryGetOutput(int index, out OutputInfo info)
        {
            byte[] name = new byte[64];
            info = new OutputInfo { Index = index };
            if (so_output_info(ctx, index, name, name.Length, out info.LogicalWidth, out info.LogicalHeight, out int scale120) == 0)
                return false;
            int end = Array.IndexOf(name, (byte)0);
            info.Name = Encoding.UTF8.GetString(name, 0, end < 0 ? name.Length : end);
            info.Scale = scale120 / 120.0;
            return true;
        }

        internal bool TryBeginFrame(int index, out FrameBuffer frame)
        {
            frame = new FrameBuffer();
            int r = so_begin_frame(ctx, index, out frame.Data, out frame.Stride, out frame.Width, out frame.Height);
            frame.Fresh = r == 2;
            return r != 0;
        }

        internal void EndFrame(int index, System.Drawing.Rectangle damage)
            => so_end_frame(ctx, index, damage.X, damage.Y, damage.Width, damage.Height);

        internal void SetInputRects(int index, int[] rects)
            => so_set_input_rects(ctx, index, rects, rects == null ? 0 : rects.Length / 4);

        public void Dispose()
        {
            if (ctx != IntPtr.Zero) so_close(ctx);
            ctx = IntPtr.Zero;
        }
    }
}
