using System;
using System.Runtime.InteropServices;

namespace SlugcatLinux.Platform
{
    /// <summary>
    /// Copies one window's contents (without the overlay or anything on top of it) through
    /// Hyprland's toplevel export protocol, on its own Wayland connection. Not thread-safe:
    /// use one instance from one thread.
    /// </summary>
    internal sealed class WindowCapture : IDisposable
    {
        private const string Lib = "slugoverlay";
        [DllImport(Lib)] private static extern IntPtr sc_open();
        [DllImport(Lib)] private static extern void sc_close(IntPtr ctx);
        [DllImport(Lib)] private static extern int sc_capture(IntPtr ctx, uint handle, int timeoutMs, out IntPtr data,
            out int width, out int height, out int stride, out uint format, out uint flags);

        private const uint ShmArgb8888 = 0, ShmXrgb8888 = 1;
        private const uint ShmAbgr8888 = 0x34324241, ShmXbgr8888 = 0x34324258;
        private const uint FlagYInvert = 1;

        private IntPtr ctx;

        private WindowCapture(IntPtr ctx) { this.ctx = ctx; }

        /// <summary>Null when the compositor offers no window export (not Hyprland).</summary>
        internal static WindowCapture Open()
        {
            try
            {
                IntPtr ctx = sc_open();
                return ctx == IntPtr.Zero ? null : new WindowCapture(ctx);
            }
            catch (DllNotFoundException) { return null; }
            catch (EntryPointNotFoundException) { return null; }
        }

        /// <summary>A captured frame as tightly packed BGRA rows, top row first.</summary>
        internal sealed class Frame
        {
            internal byte[] Pixels = new byte[0];
            internal int Width, Height;
            internal int Stride { get { return Width * 4; } }
        }

        /// <summary>
        /// Captures the window at this Hyprland address into <paramref name="frame"/> (its
        /// array is reused). False when the window could not be captured.
        /// </summary>
        internal bool TryCapture(IntPtr address, Frame frame, int timeoutMs = 250)
        {
            if (ctx == IntPtr.Zero) return false;
            IntPtr data;
            int width, height, stride;
            uint format, flags;
            int r = sc_capture(ctx, unchecked((uint)address.ToInt64()), timeoutMs, out data, out width, out height,
                out stride, out format, out flags);
            if (r < 0) { Dispose(); return false; }
            if (r == 0 || width <= 0 || height <= 0) return false;
            bool swapRedBlue = format == ShmAbgr8888 || format == ShmXbgr8888;
            if (!swapRedBlue && format != ShmArgb8888 && format != ShmXrgb8888) return false;

            int rowBytes = width * 4;
            if (frame.Pixels.Length < rowBytes * height) frame.Pixels = new byte[rowBytes * height];
            frame.Width = width;
            frame.Height = height;
            bool invert = (flags & FlagYInvert) != 0;
            for (int y = 0; y < height; y++)
            {
                int sourceRow = invert ? height - 1 - y : y;
                Marshal.Copy(IntPtr.Add(data, sourceRow * stride), frame.Pixels, y * rowBytes, rowBytes);
            }
            if (swapRedBlue)
            {
                byte[] p = frame.Pixels;
                for (int i = 0; i < rowBytes * height; i += 4) { byte t = p[i]; p[i] = p[i + 2]; p[i + 2] = t; }
            }
            return true;
        }

        /// <summary>False after a connection error (the capture then has to be reopened).</summary>
        internal bool IsOpen { get { return ctx != IntPtr.Zero; } }

        public void Dispose()
        {
            if (ctx != IntPtr.Zero) sc_close(ctx);
            ctx = IntPtr.Zero;
        }
    }
}
