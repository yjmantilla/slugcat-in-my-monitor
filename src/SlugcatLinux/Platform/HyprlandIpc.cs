using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SlugcatLinux.Platform
{
    /// <summary>
    /// Minimal Hyprland request socket client ($XDG_RUNTIME_DIR/hypr/$HYPRLAND_INSTANCE_SIGNATURE/.socket.sock).
    /// One short-lived connection per request, the same as hyprctl, but without spawning a process
    /// (the simulation samples the cursor at 40 Hz and windows at 4 Hz).
    /// </summary>
    internal static class HyprlandIpc
    {
        private static readonly string SocketPath = ResolveSocketPath();

        internal static bool Available => SocketPath != null;

        /// <summary>Hyprland's event socket (socket2), next to the request socket.</summary>
        internal static string EventSocketPath =>
            SocketPath == null ? null : Path.Combine(Path.GetDirectoryName(SocketPath), ".socket2.sock");

        private static string ResolveSocketPath()
        {
            string signature = Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE");
            if (string.IsNullOrEmpty(signature)) return null;
            string runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            if (string.IsNullOrEmpty(runtime)) runtime = "/run/user/" + GetUid();
            string path = Path.Combine(runtime, "hypr", signature, ".socket.sock");
            return File.Exists(path) ? path : null;
        }

        private static string GetUid()
        {
            try { return File.ReadAllText("/proc/self/loginuid").Trim(); }
            catch (Exception) { return "1000"; }
        }

        /// <summary>Sends "j/&lt;command&gt;" and parses the JSON reply; null when Hyprland is unreachable.</summary>
        internal static JsonDocument RequestJson(string command)
        {
            string reply = Request("j/" + command);
            if (string.IsNullOrEmpty(reply)) return null;
            try { return JsonDocument.Parse(reply); }
            catch (JsonException) { return null; }
        }

        internal static string Request(string command)
        {
            if (SocketPath == null) return null;
            try
            {
                using (Socket socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
                {
                    socket.ReceiveTimeout = 200;
                    socket.SendTimeout = 200;
                    socket.Connect(new UnixDomainSocketEndPoint(SocketPath));
                    socket.Send(Encoding.UTF8.GetBytes(command));
                    using (MemoryStream buffer = new MemoryStream())
                    {
                        byte[] chunk = new byte[8192];
                        int read;
                        while ((read = socket.Receive(chunk)) > 0) buffer.Write(chunk, 0, read);
                        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
                    }
                }
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
