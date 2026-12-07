using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text.Json;
using SlugcatLinux.Platform;

namespace RainWorldDesktopPet.Desktop
{
    /// <summary>
    /// Linux replacement for the EnumWindows/DWM WindowEnumerator (same public API), fed by
    /// Hyprland's "clients" query. Only windows on a workspace that some monitor currently shows
    /// are returned, ordered roughly top-most first (floating before tiled, then most recently
    /// focused), mirroring EnumWindows' z-order. Handle = the Hyprland window address.
    /// </summary>
    public sealed class WindowEnumerator
    {
        private readonly int currentProcessId = Process.GetCurrentProcess().Id;

        public bool LastEnumerationSucceeded { get; private set; }

        /// <summary>Set false to ignore real windows (offline rendering on a virtual floor).</summary>
        public static bool Enabled { get; set; } = true;

        public IList<DesktopWindowSnapshot> Enumerate(IntPtr overlayHandle)
        {
            List<DesktopWindowSnapshot> result = new List<DesktopWindowSnapshot>(32);
            if (!Enabled)
            {
                LastEnumerationSucceeded = true;
                return result;
            }
            HashSet<long> visibleWorkspaces = VisibleWorkspaces();
            using (JsonDocument doc = HyprlandIpc.RequestJson("clients"))
            {
                LastEnumerationSucceeded = doc != null && doc.RootElement.ValueKind == JsonValueKind.Array;
                if (!LastEnumerationSucceeded) return result;
                List<(DesktopWindowSnapshot snapshot, bool floating, int focusOrder)> candidates =
                    new List<(DesktopWindowSnapshot, bool, int)>();
                foreach (JsonElement c in doc.RootElement.EnumerateArray())
                {
                    if (!Bool(c, "mapped") || Bool(c, "hidden")) continue;
                    if (c.TryGetProperty("pid", out JsonElement pid) && pid.GetInt32() == currentProcessId) continue;
                    long workspace = c.GetProperty("workspace").GetProperty("id").GetInt64();
                    if (!Bool(c, "pinned") && !visibleWorkspaces.Contains(workspace)) continue;
                    DesktopWindowSnapshot snapshot = new DesktopWindowSnapshot
                    {
                        Handle = ParseAddress(c.GetProperty("address").GetString()),
                        Bounds = ReadBounds(c),
                        Title = c.TryGetProperty("title", out JsonElement title) ? title.GetString() : string.Empty,
                        ClassName = c.TryGetProperty("class", out JsonElement cls) ? cls.GetString() : string.Empty
                    };
                    if (snapshot.Handle == overlayHandle || snapshot.Bounds.Width <= 0 || snapshot.Bounds.Height <= 0) continue;
                    int focusOrder = c.TryGetProperty("focusHistoryID", out JsonElement fh) ? fh.GetInt32() : int.MaxValue;
                    candidates.Add((snapshot, Bool(c, "floating"), focusOrder < 0 ? int.MaxValue : focusOrder));
                }
                candidates.Sort((a, b) => a.floating != b.floating ? (a.floating ? -1 : 1) : a.focusOrder.CompareTo(b.focusOrder));
                foreach (var candidate in candidates) result.Add(candidate.snapshot);
            }
            return result;
        }

        public bool IsWindowAlive(IntPtr handle)
        {
            Rectangle bounds;
            return TryGetWindowBounds(handle, out bounds);
        }

        internal bool TryGetWindowBounds(IntPtr handle, out Rectangle bounds)
        {
            bounds = Rectangle.Empty;
            IList<DesktopWindowSnapshot> windows = Enumerate(IntPtr.Zero);
            for (int i = 0; i < windows.Count; i++)
            {
                if (windows[i].Handle != handle) continue;
                bounds = windows[i].Bounds;
                return true;
            }
            return false;
        }

        private static HashSet<long> VisibleWorkspaces()
        {
            HashSet<long> result = new HashSet<long>();
            using (JsonDocument doc = HyprlandIpc.RequestJson("monitors"))
            {
                if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Array) return result;
                foreach (JsonElement m in doc.RootElement.EnumerateArray())
                {
                    if (m.TryGetProperty("activeWorkspace", out JsonElement ws)) result.Add(ws.GetProperty("id").GetInt64());
                    if (m.TryGetProperty("specialWorkspace", out JsonElement sp) && sp.GetProperty("id").GetInt64() != 0)
                        result.Add(sp.GetProperty("id").GetInt64());
                }
            }
            return result;
        }

        private static Rectangle ReadBounds(JsonElement c)
        {
            JsonElement at = c.GetProperty("at");
            JsonElement size = c.GetProperty("size");
            return new Rectangle(at[0].GetInt32(), at[1].GetInt32(), size[0].GetInt32(), size[1].GetInt32());
        }

        private static bool Bool(JsonElement element, string name)
        {
            return element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;
        }

        private static IntPtr ParseAddress(string address)
        {
            if (string.IsNullOrEmpty(address)) return IntPtr.Zero;
            if (address.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) address = address.Substring(2);
            long value;
            return long.TryParse(address, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)
                ? new IntPtr(value) : IntPtr.Zero;
        }
    }
}
