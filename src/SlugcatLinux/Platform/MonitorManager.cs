using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text.Json;
using SlugcatLinux.Platform;

namespace RainWorldDesktopPet.Desktop
{
    /// <summary>
    /// Linux replacement for the Windows Forms Screen based MonitorManager (same public API).
    /// Coordinates are Hyprland logical pixels; the work area excludes Hyprland's reserved
    /// space (bars), which plays the role of the Windows taskbar.
    /// </summary>
    public static class MonitorManager
    {
        private static readonly object Sync = new object();
        private static IList<MonitorInfo> cached;
        private static long cachedAtTicks;
        private const long CacheTicks = TimeSpan.TicksPerSecond;

        /// <summary>Fixed monitor list for headless use (e.g. --render-still); null = ask Hyprland.</summary>
        public static IList<MonitorInfo> Override { get; set; }

        public static IList<MonitorInfo> GetMonitors()
        {
            if (Override != null) return Override;
            lock (Sync)
            {
                long now = DateTime.UtcNow.Ticks;
                if (cached == null || now - cachedAtTicks > CacheTicks)
                {
                    IList<MonitorInfo> fresh = QueryHyprland();
                    if (fresh.Count > 0 || cached == null) cached = fresh;
                    cachedAtTicks = now;
                }
                return cached;
            }
        }

        public static Rectangle GetVirtualBounds()
        {
            IList<MonitorInfo> monitors = GetMonitors();
            if (monitors.Count == 0) return new Rectangle(0, 0, 1920, 1080);
            Rectangle union = monitors[0].Bounds;
            for (int i = 1; i < monitors.Count; i++) union = Rectangle.Union(union, monitors[i].Bounds);
            return union;
        }

        public static MonitorInfo FindNearest(Point point)
        {
            IList<MonitorInfo> monitors = GetMonitors();
            if (monitors.Count == 0)
            {
                Rectangle fallback = new Rectangle(0, 0, 1920, 1080);
                return new MonitorInfo("fallback", fallback, fallback, true);
            }
            return FindNearest(monitors, point);
        }

        public static MonitorInfo FindNearest(IList<MonitorInfo> monitors, Point point)
        {
            if (monitors == null || monitors.Count == 0) return FindNearest(point);
            MonitorInfo best = monitors[0];
            long bestDistance = DistanceSquared(best.Bounds, point);
            for (int i = 0; i < monitors.Count; i++)
            {
                if (monitors[i].Bounds.Contains(point)) return monitors[i];
                long distance = DistanceSquared(monitors[i].Bounds, point);
                if (distance < bestDistance)
                {
                    best = monitors[i];
                    bestDistance = distance;
                }
            }
            return best;
        }

        private static IList<MonitorInfo> QueryHyprland()
        {
            List<MonitorInfo> result = new List<MonitorInfo>();
            using (JsonDocument doc = HyprlandIpc.RequestJson("monitors"))
            {
                if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Array) return result;
                bool first = true;
                foreach (JsonElement m in doc.RootElement.EnumerateArray())
                {
                    if (m.TryGetProperty("disabled", out JsonElement disabled) && disabled.ValueKind == JsonValueKind.True)
                        continue;
                    double scale = m.TryGetProperty("scale", out JsonElement s) ? s.GetDouble() : 1.0;
                    if (scale <= 0) scale = 1.0;
                    int transform = m.TryGetProperty("transform", out JsonElement t) ? t.GetInt32() : 0;
                    int pixelWidth = m.GetProperty("width").GetInt32();
                    int pixelHeight = m.GetProperty("height").GetInt32();
                    if (transform % 2 == 1) { int swap = pixelWidth; pixelWidth = pixelHeight; pixelHeight = swap; }
                    Rectangle bounds = new Rectangle(m.GetProperty("x").GetInt32(), m.GetProperty("y").GetInt32(),
                        (int)Math.Round(pixelWidth / scale), (int)Math.Round(pixelHeight / scale));
                    Rectangle work = bounds;
                    if (m.TryGetProperty("reserved", out JsonElement r) && r.GetArrayLength() == 4)
                    {
                        // Hyprland order: left, top, right, bottom.
                        int left = r[0].GetInt32(), top = r[1].GetInt32(), right = r[2].GetInt32(), bottom = r[3].GetInt32();
                        work = Rectangle.FromLTRB(bounds.Left + left, bounds.Top + top,
                            bounds.Right - right, bounds.Bottom - bottom);
                    }
                    bool focused = m.TryGetProperty("focused", out JsonElement f) && f.ValueKind == JsonValueKind.True;
                    result.Add(new MonitorInfo(m.GetProperty("name").GetString(), bounds, work, first || focused && result.Count == 0));
                    first = false;
                }
            }
            return result;
        }

        private static long DistanceSquared(Rectangle rectangle, Point point)
        {
            int x = point.X < rectangle.Left ? rectangle.Left :
                (point.X >= rectangle.Right ? rectangle.Right - 1 : point.X);
            int y = point.Y < rectangle.Top ? rectangle.Top :
                (point.Y >= rectangle.Bottom ? rectangle.Bottom - 1 : point.Y);
            long dx = (long)point.X - x;
            long dy = (long)point.Y - y;
            return dx * dx + dy * dy;
        }
    }
}
