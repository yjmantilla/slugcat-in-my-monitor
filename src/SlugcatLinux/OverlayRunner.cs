using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using RainWorldDesktopPet.Core;
using RainWorldDesktopPet.Desktop;
using RainWorldDesktopPet.Graphics;
using RainWorldDesktopPet.RainWorld;
using SlugcatLinux.Platform;

namespace SlugcatLinux
{
    /// <summary>
    /// Stage 2 of the Linux port: one pet on a click-through Wayland overlay. Each output keeps its
    /// own two shm buffers; per frame only the rectangle around the pet is cleared, redrawn and
    /// damaged, so idle cost stays small even on a 2560x1600 panel.
    /// </summary>
    internal sealed class OverlayRunner
    {
        private const int BoundsPadding = 48; // logical px around pose.GraphicsBounds

        private sealed class OutputState
        {
            internal WaylandOverlay.OutputInfo Info;
            internal MonitorInfo Monitor;
            internal Rectangle LastDamage;                       // device px, what is on screen now
            internal readonly Dictionary<IntPtr, Rectangle> DrawnInBuffer = new Dictionary<IntPtr, Rectangle>();
        }

        private readonly WaylandOverlay overlay;
        private readonly GameLoop loop;
        private readonly Dictionary<int, OutputState> outputs = new Dictionary<int, OutputState>();
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private volatile bool stopRequested;
        private HyprlandEvents events;
        private long lastLayoutStamp;
        private double refreshBurstUntil;
        private long renderTicks, renderFrames;

        private readonly double framesPerSecond;
        private readonly bool showStats;

        private OverlayRunner(WaylandOverlay overlay, GameLoop loop, double framesPerSecond, bool showStats)
        {
            this.overlay = overlay;
            this.loop = loop;
            this.framesPerSecond = framesPerSecond;
            this.showStats = showStats;
        }

        internal static int Run(RainWorldInstallation installation, RainWorldDesktopPet.Creature.SlugcatId id, bool terrain,
            double framesPerSecond, bool showStats)
        {
            WaylandOverlay overlay = WaylandOverlay.Open("slugcat");
            if (overlay == null)
            {
                Console.Error.WriteLine("Could not open the Wayland overlay (needs a compositor with wlr-layer-shell, e.g. Hyprland).");
                return 1;
            }
            using (overlay)
            {
                // With terrain off the pet only walks the bottom of the screens.
                WindowEnumerator.Enabled = terrain;
                GameLoop loop = new GameLoop(IntPtr.Zero, installation, id, 0, null);
                Console.WriteLine("Assets: " + loop.AssetStatus);
                OverlayRunner runner = new OverlayRunner(overlay, loop, framesPerSecond, showStats);
                Console.CancelKeyPress += (s, e) => { e.Cancel = true; runner.stopRequested = true; };
                using (runner.events = terrain ? HyprlandEvents.Start() : null)
                    return runner.Loop();
            }
        }

        private int Loop()
        {
            RefreshOutputs();
            double tick = 1.0 / framesPerSecond;
            double nextTick = clock.Elapsed.TotalSeconds;
            while (!stopRequested)
            {
                // Sleep in the Wayland poll until the next tick; events wake us early but the
                // simulation and rendering still run at most framesPerSecond times a second.
                int waitMs = (int)Math.Max(0, Math.Ceiling((nextTick - clock.Elapsed.TotalSeconds) * 1000.0));
                int r = overlay.Dispatch(waitMs);
                if (r < 0)
                {
                    Console.Error.WriteLine("Wayland connection closed.");
                    return 1;
                }
                if (r > 0) RefreshOutputs();

                double now = clock.Elapsed.TotalSeconds;
                if (now < nextTick) continue;
                nextTick = Math.Max(nextTick + tick, now);

                if (events != null) TrackWindows(now);
                loop.Advance(IntPtr.Zero);
                SlugcatPose pose = null;
                foreach (OutputState output in outputs.Values)
                {
                    if (pose == null) pose = loop.BuildPose();
                    DrawOutput(output, pose);
                }
            }
            return 0;
        }

        // GameLoop already re-reads all windows every SimulationConstants.WindowRefreshSeconds
        // (0.25 s). On top of that:
        // - any layout event (open/close/move/workspace/floating/fullscreen) triggers refreshes for
        //   the next half second, which also covers workspace-switch and window animations;
        // - Hyprland sends no events while a floating window is dragged or resized, so the focused
        //   window is polled every tick while it is floating and its moves are applied as live
        //   translations, which carry the pet along (the Windows build does this from WinEvents).
        private void TrackWindows(double now)
        {
            long stamp = events.LayoutStamp;
            if (stamp != lastLayoutStamp)
            {
                lastLayoutStamp = stamp;
                refreshBurstUntil = now + 0.5;
            }
            bool needsRefresh = now < refreshBurstUntil;

            IntPtr active = events.ActiveWindow;
            if (active != IntPtr.Zero)
            {
                using (System.Text.Json.JsonDocument doc = HyprlandIpc.RequestJson("activewindow"))
                {
                    if (doc != null && doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("address", out System.Text.Json.JsonElement address) &&
                        WindowEnumerator.ParseAddress(address.GetString()) == active &&
                        WindowEnumerator.Bool(doc.RootElement, "floating"))
                    {
                        Rectangle bounds = WindowEnumerator.ReadBounds(doc.RootElement);
                        loop.World.BeginLiveWindowTranslationBatch();
                        if (loop.World.ApplyLiveWindowTranslation(active, bounds) ==
                            RainWorldDesktopPet.Physics.LiveWindowTranslationResult.RequiresFullRefresh)
                            needsRefresh = true;
                    }
                }
            }
            // RequestRefresh ignores calls while one is already in flight.
            if (needsRefresh) loop.World.RequestRefresh(IntPtr.Zero);
        }

        private void RefreshOutputs()
        {
            IList<MonitorInfo> monitors = MonitorManager.GetMonitors();
            Dictionary<int, OutputState> previous = new Dictionary<int, OutputState>(outputs);
            outputs.Clear();
            for (int i = 0; i < overlay.OutputSlots; i++)
            {
                WaylandOverlay.OutputInfo info;
                if (!overlay.TryGetOutput(i, out info)) continue;
                MonitorInfo monitor = null;
                foreach (MonitorInfo m in monitors)
                    if (m.Name == info.Name) monitor = m;
                if (monitor == null) continue;
                OutputState state;
                if (!previous.TryGetValue(i, out state) || state.Info.LogicalWidth != info.LogicalWidth ||
                    state.Info.LogicalHeight != info.LogicalHeight || state.Info.Scale != info.Scale)
                    state = new OutputState();
                state.Info = info;
                state.Monitor = monitor;
                outputs[i] = state;
                Console.WriteLine("Output " + info.Name + ": " + info.LogicalWidth + "x" + info.LogicalHeight +
                    " @" + info.Scale.ToString("0.##") + " at " + monitor.Bounds.Location);
            }
        }

        // Returns true when a frame was committed for this output.
        private bool DrawOutput(OutputState output, SlugcatPose pose)
        {
            Rectangle monitorBounds = output.Monitor.Bounds;
            RectangleF content = pose.GraphicsBounds;
            content.Inflate(BoundsPadding, BoundsPadding);
            RectangleF local = RectangleF.Intersect(content, monitorBounds);
            bool visible = local.Width > 0 && local.Height > 0;
            if (!visible && output.LastDamage.IsEmpty) return false; // nothing to draw or erase

            WaylandOverlay.FrameBuffer frame;
            if (!overlay.TryBeginFrame(output.Info.Index, out frame)) return false;
            float scale = frame.Width / (float)output.Info.LogicalWidth;

            Rectangle device = Rectangle.Empty;
            if (visible)
            {
                local.Offset(-monitorBounds.X, -monitorBounds.Y);
                device = Rectangle.FromLTRB(
                    (int)Math.Floor(local.Left * scale), (int)Math.Floor(local.Top * scale),
                    (int)Math.Ceiling(local.Right * scale), (int)Math.Ceiling(local.Bottom * scale));
                device.Intersect(new Rectangle(0, 0, frame.Width, frame.Height));
            }

            using (Bitmap target = Bitmap.FromPixels(frame.Data, frame.Width, frame.Height, frame.Stride))
            using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(target))
            {
                Rectangle stale;
                if (!frame.Fresh && output.DrawnInBuffer.TryGetValue(frame.Data, out stale))
                    g.ClearDeviceRect(stale);
                g.ClearDeviceRect(device);
                if (visible)
                {
                    g.ClipDevice(device);
                    g.SetBaseTransform(scale);
                    long t0 = Stopwatch.GetTimestamp();
                    loop.Renderer.Render(g, pose, new RenderSpace(monitorBounds), false, loop.World,
                        loop.Slugcat, loop.AI, loop.AssetStatus, loop.SelectedSlugcat);
                    renderTicks += Stopwatch.GetTimestamp() - t0;
                    if (showStats && ++renderFrames % 600 == 0)
                        Console.WriteLine($"render {renderTicks * 1000.0 / Stopwatch.Frequency / renderFrames:0.00} ms/frame avg, last rect {device.Size}");
                }
            }
            output.DrawnInBuffer[frame.Data] = device;

            Rectangle damage = output.LastDamage.IsEmpty ? device
                : device.IsEmpty ? output.LastDamage
                : Rectangle.Union(output.LastDamage, device);
            if (frame.Fresh) damage = new Rectangle(0, 0, frame.Width, frame.Height);
            if (damage.IsEmpty) damage = new Rectangle(0, 0, 1, 1);
            overlay.EndFrame(output.Info.Index, damage);
            output.LastDamage = device;
            return true;
        }
    }
}
