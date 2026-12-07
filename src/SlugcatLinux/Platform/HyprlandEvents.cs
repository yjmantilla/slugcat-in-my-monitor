using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using RainWorldDesktopPet.Desktop;

namespace SlugcatLinux.Platform
{
    /// <summary>
    /// Listens on Hyprland's event socket (socket2) and raises a "layout changed" stamp whenever a
    /// window opens, closes, moves between workspaces, changes floating/fullscreen state, or the
    /// visible workspaces change. The overlay polls the stamp; nothing runs on this thread except
    /// reading lines.
    /// </summary>
    internal sealed class HyprlandEvents : IDisposable
    {
        private static readonly string[] LayoutEvents =
        {
            "openwindow", "closewindow", "movewindow", "movewindowv2", "changefloatingmode",
            "fullscreen", "workspace", "workspacev2", "focusedmon", "focusedmonv2",
            "activespecial", "activespecialv2", "moveworkspace", "moveworkspacev2",
            "monitoradded", "monitoraddedv2", "monitorremoved", "monitorremovedv2",
            "minimized", "pin", "togglegroup", "moveintogroup", "moveoutofgroup"
        };

        private readonly Thread thread;
        private volatile bool disposed;
        private Socket socket;
        private long layoutStamp;
        private long activeWindow;

        /// <summary>Increments on every layout-relevant event.</summary>
        internal long LayoutStamp => Interlocked.Read(ref layoutStamp);

        /// <summary>
        /// Bumped on layout changes and window title changes: a hint that what windows show has
        /// changed (a terminal switching sessions, a browser changing page).
        /// </summary>
        internal long ContentStamp => Interlocked.Read(ref contentStamp);
        private long contentStamp;

        /// <summary>Address of the focused window (activewindowv2), 0 when none.</summary>
        internal IntPtr ActiveWindow => new IntPtr(Interlocked.Read(ref activeWindow));

        private HyprlandEvents()
        {
            thread = new Thread(Run) { IsBackground = true, Name = "hyprland-events" };
            thread.Start();
        }

        internal static HyprlandEvents Start()
            => HyprlandIpc.EventSocketPath == null ? null : new HyprlandEvents();

        private void Run()
        {
            while (!disposed)
            {
                try
                {
                    using (Socket s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
                    {
                        socket = s;
                        s.Connect(new UnixDomainSocketEndPoint(HyprlandIpc.EventSocketPath));
                        Interlocked.Increment(ref layoutStamp); // (re)connected: assume we missed something
                        using (NetworkStream stream = new NetworkStream(s))
                        using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                        {
                            string line;
                            while (!disposed && (line = reader.ReadLine()) != null) Handle(line);
                        }
                    }
                }
                catch (Exception) when (!disposed)
                {
                }
                catch (Exception)
                {
                    return;
                }
                if (!disposed) Thread.Sleep(1000);
            }
        }

        private void Handle(string line)
        {
            int split = line.IndexOf(">>", StringComparison.Ordinal);
            if (split <= 0) return;
            string name = line.Substring(0, split);
            if (name == "activewindowv2")
            {
                IntPtr address = WindowEnumerator.ParseAddress(line.Substring(split + 2).Trim());
                Interlocked.Exchange(ref activeWindow, address.ToInt64());
                return;
            }
            if (Array.IndexOf(LayoutEvents, name) >= 0)
            {
                Interlocked.Increment(ref layoutStamp);
                Interlocked.Increment(ref contentStamp);
            }
            else if (name == "windowtitlev2") Interlocked.Increment(ref contentStamp);
        }

        public void Dispose()
        {
            disposed = true;
            try { socket?.Shutdown(SocketShutdown.Both); } catch (Exception) { }
            try { socket?.Dispose(); } catch (Exception) { }
        }
    }
}
