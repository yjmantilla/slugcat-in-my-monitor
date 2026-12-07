using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using RainWorldDesktopPet.AI;
using RainWorldDesktopPet.Core;
using RainWorldDesktopPet.Desktop;
using RainWorldDesktopPet.Graphics;
using RainWorldDesktopPet.Physics;
using RainWorldDesktopPet.RainWorld;
using RainWorldDesktopPet.UI;
using SlugcatLinux.Platform;

namespace SlugcatLinux
{
    /// <summary>
    /// One pet on a click-through Wayland overlay. Each output keeps its own two shm buffers; per
    /// frame only the rectangle around the pet (and the command wheel) is cleared, redrawn and
    /// damaged, so idle cost stays small even on a 2560x1600 panel.
    ///
    /// Input: Wayland has no global mouse hook, so the overlay's input region is kept to a small
    /// rectangle around the pet; everything else stays click-through. While a drag or the command
    /// wheel is active the region grows to the whole output so the overlay sees every motion and
    /// the click that closes the wheel.
    /// </summary>
    internal sealed class OverlayRunner
    {
        private const int BoundsPadding = 48;   // logical px around pose.GraphicsBounds for drawing
        private const int HitInset = 14;        // logical px trimmed off GraphicsBounds for the input region
        private const double InteractiveFramesPerSecond = 60.0;

        private sealed class OutputState
        {
            internal WaylandOverlay.OutputInfo Info;
            internal MonitorInfo Monitor;
            internal Rectangle LastDamage;                       // device px, what is on screen now
            internal readonly Dictionary<IntPtr, Rectangle> DrawnInBuffer = new Dictionary<IntPtr, Rectangle>();
            internal Rectangle InputRegion = new Rectangle(-1, -1, 0, 0); // logical, output-local; sentinel = unset
        }

        private readonly WaylandOverlay overlay;
        private readonly GameLoop loop;
        private readonly Dictionary<int, OutputState> outputs = new Dictionary<int, OutputState>();
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private volatile bool stopRequested;
        private HyprlandEvents events;
        private long lastLayoutStamp, lastContentStamp;
        private double refreshBurstUntil;
        private long renderTicks, renderFrames;

        private readonly RadialCommandMenu commandMenu = new RadialCommandMenu();
        private RadialCommandHitSnapshot commandHit = RadialCommandHitSnapshot.Empty;
        private bool dragging;
        private bool pointerInside;
        private Vec2 pointerDesktop;
        private WaylandOverlay.CursorShape cursorShape = WaylandOverlay.CursorShape.Default;

        private readonly double framesPerSecond;
        private readonly bool showStats;
        // Optional companion creature (rough, see issue #6 for the game-faithful pass).
        private SlugcatLinux.Creatures.Lizard lizard;
        private SlugcatLinux.Creatures.LizardRenderer lizardRenderer;
        private double lastLizardTime;
        // --edges-debug: draw the detected floors.
        private SlugcatLinux.Terrain.WindowEdgeTerrain debugEdges;
        private SlugcatLinux.Terrain.WindowEdgeTerrain edgeTerrain;
        private readonly List<Rectangle> debugFloors = new List<Rectangle>();
        private readonly List<Rectangle> debugWalls = new List<Rectangle>();
        private double nextDebugFloors;
        // --food-quest (issue #8).
        private SlugcatLinux.Navigation.FoodQuest foodQuest;

        private OverlayRunner(WaylandOverlay overlay, GameLoop loop, double framesPerSecond, bool showStats)
        {
            this.overlay = overlay;
            this.loop = loop;
            this.framesPerSecond = framesPerSecond;
            this.showStats = showStats;
        }

        internal static int Run(RainWorldInstallation installation, RainWorldDesktopPet.Creature.SlugcatId id, bool terrain,
            double framesPerSecond, bool showStats, SlugcatLinux.Creatures.LizardBreed lizardBreed, bool edges, bool edgesDebug, bool foodQuest)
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
                if (lizardBreed != null) runner.CreateLizard(installation, lizardBreed);
                // Exact pointer from Wayland while it is over the overlay, Hyprland IPC otherwise.
                MouseTracker.CursorSource = () => runner.pointerInside ? runner.pointerDesktop : MouseTracker.QueryHyprland();
                Console.CancelKeyPress += (s, e) => { e.Cancel = true; runner.stopRequested = true; };
                // Experimental floors inside windows (issue #2).
                SlugcatLinux.Terrain.WindowEdgeTerrain edgeTerrain = terrain && edges
                    ? SlugcatLinux.Terrain.WindowEdgeTerrain.Start(showStats) : null;
                if (terrain && edges)
                    Console.WriteLine(edgeTerrain != null ? "Edge terrain: on (floors inside windows)."
                        : "Edge terrain: unavailable (needs Hyprland window export).");
                if (edgeTerrain != null) DesktopCollisionWorld.InnerTerrainProvider = edgeTerrain.TerrainFor;
                runner.edgeTerrain = edgeTerrain;
                if (edgesDebug) runner.debugEdges = edgeTerrain;
                if (foodQuest)
                {
                    runner.foodQuest = SlugcatLinux.Navigation.FoodQuest.Start(id, true);
                    Console.WriteLine("Food quest: on (a fruit appears somewhere; the slugcat goes for it).");
                }
                try
                {
                    using (runner.events = terrain ? HyprlandEvents.Start() : null)
                        return runner.Loop();
                }
                finally
                {
                    DesktopCollisionWorld.InnerTerrainProvider = null;
                    if (runner.foodQuest != null) runner.foodQuest.Stop();
                    if (edgeTerrain != null) edgeTerrain.Dispose();
                    if (runner.lizardRenderer != null) runner.lizardRenderer.Dispose();
                }
            }
        }

        private void CreateLizard(RainWorldInstallation installation, SlugcatLinux.Creatures.LizardBreed breed)
        {
            RainWorldAtlasSet atlas = new RainWorldAssetLoader(installation).TryLoadPlayerAtlas();
            if (atlas == null)
            {
                Console.Error.WriteLine("Lizard disabled: could not load the game's sprite atlas.");
                return;
            }
            // Drop it in from the upper part of the primary screen, away from the slugcat.
            Vec2 pet = DesktopWorldTransform.ToDesktop(loop.Slugcat.Center);
            IList<MonitorInfo> monitors = MonitorManager.GetMonitors();
            if (monitors.Count == 0) return;
            Rectangle screen = monitors[0].Bounds;
            foreach (MonitorInfo m in monitors)
                if (m.Bounds.Contains((int)pet.X, (int)pet.Y)) screen = m.Bounds;
            double x = pet.X < screen.X + screen.Width * 0.5 ? screen.X + screen.Width * 0.75 : screen.X + screen.Width * 0.25;
            lizard = new SlugcatLinux.Creatures.Lizard(breed,
                DesktopWorldTransform.ToSimulation(new Vec2(x, screen.Y + screen.Height * 0.3)), Environment.TickCount);
            lizardRenderer = new SlugcatLinux.Creatures.LizardRenderer(atlas);
            lastLizardTime = clock.Elapsed.TotalSeconds;
        }

        private int Loop()
        {
            RefreshOutputs();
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
                HandlePointerEvents();

                double now = clock.Elapsed.TotalSeconds;
                if (now < nextTick) continue;
                // Smoother while the user is interacting; the idle rate is the battery setting.
                double tick = 1.0 / (dragging || commandMenu.IsVisible
                    ? Math.Max(framesPerSecond, InteractiveFramesPerSecond) : framesPerSecond);
                nextTick = Math.Max(nextTick + tick, now);

                if (events != null) TrackWindows(now);
                if (edgeTerrain != null)
                {
                    // Inner floors carry bits above the window id; re-check that window often.
                    long support = loop.Slugcat.PrimarySupportingSurfaceId;
                    long window = DesktopCollisionWorld.WindowIdOf(support);
                    edgeTerrain.PriorityWindow = support != window ? window : 0;
                }
                if (debugEdges != null && now >= nextDebugFloors)
                {
                    debugEdges.CollectAll(debugFloors, debugWalls);
                    nextDebugFloors = now + 0.5;
                }
                if (foodQuest != null) foodQuest.Update(loop, now);
                loop.Advance(IntPtr.Zero);
                if (lizard != null)
                {
                    lizard.Advance(Math.Min(0.25, now - lastLizardTime), loop.World, loop.Slugcat.Center);
                    lastLizardTime = now;
                }
                UpdateCommandMenu();
                SlugcatPose pose = loop.BuildPose();
                foreach (OutputState output in outputs.Values)
                {
                    DrawOutput(output, pose);
                    UpdateInputRegion(output, pose);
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
            long content = events.ContentStamp;
            if (content != lastContentStamp)
            {
                lastContentStamp = content;
                if (edgeTerrain != null) edgeTerrain.RequestRecapture();
            }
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

        // ---- input ----

        private void HandlePointerEvents()
        {
            WaylandOverlay.PointerEvent e;
            while (overlay.TryNextEvent(out e))
            {
                OutputState output;
                if (e.Output >= 0 && outputs.TryGetValue(e.Output, out output))
                    pointerDesktop = new Vec2(output.Monitor.Bounds.X + e.X, output.Monitor.Bounds.Y + e.Y);
                switch (e.Type)
                {
                    case WaylandOverlay.PointerEventType.Enter:
                        pointerInside = true;
                        UpdateHoverCursor();
                        break;
                    case WaylandOverlay.PointerEventType.Leave:
                        pointerInside = false;
                        cursorShape = WaylandOverlay.CursorShape.Default;
                        break;
                    case WaylandOverlay.PointerEventType.Motion:
                        UpdateHoverCursor();
                        break;
                    case WaylandOverlay.PointerEventType.Button:
                        if (e.Button == WaylandOverlay.ButtonLeft) OnLeftButton(e.Pressed);
                        else if (e.Button == WaylandOverlay.ButtonRight && e.Pressed) OnRightPress();
                        break;
                }
            }
        }

        private void OnLeftButton(bool pressed)
        {
            MouseTracker.ReportLeftButton(pressed);
            if (!pressed)
            {
                if (dragging)
                {
                    dragging = false;
                    loop.EndGrab();
                }
                UpdateHoverCursor();
                return;
            }

            if (commandMenu.Target != null)
            {
                DesktopPetCommand command;
                if (commandHit.TryHit(pointerDesktop, out command)) loop.SetCommand(command);
                CloseCommandMenu(false); // any click closes the wheel; outside it the click is swallowed
                return;
            }

            if (loop.HitTest(pointerDesktop) && loop.BeginGrab(pointerDesktop))
            {
                dragging = true;
                SetCursor(WaylandOverlay.CursorShape.Grabbing);
            }
        }

        private void OnRightPress()
        {
            if (commandMenu.Target != null)
            {
                CloseCommandMenu(false);
                return;
            }
            if (!loop.HitTest(pointerDesktop)) return;
            if (dragging)
            {
                dragging = false;
                loop.EndGrab();
            }
            Vec2 center = loop.ToRenderedScreen(loop.Slugcat.Center);
            MonitorInfo monitor = MonitorManager.FindNearest(new Point((int)Math.Round(center.X), (int)Math.Round(center.Y)));
            CloseCommandMenu(true);
            loop.SetCommandSelectionPending(true);
            commandMenu.Open(loop, center, monitor.WorkArea);
            commandHit = RadialCommandHitSnapshot.Empty;
            SetCursor(WaylandOverlay.CursorShape.Default);
        }

        private void CloseCommandMenu(bool immediately)
        {
            if (commandMenu.Target != null) loop.SetCommandSelectionPending(false);
            if (immediately) commandMenu.CloseImmediately();
            else commandMenu.Close();
            commandHit = RadialCommandHitSnapshot.Empty;
        }

        private void UpdateCommandMenu()
        {
            if (commandMenu.Target == null)
            {
                commandHit = RadialCommandHitSnapshot.Empty;
                return;
            }
            Vec2 center = loop.ToRenderedScreen(loop.Slugcat.Center);
            MonitorInfo monitor = MonitorManager.FindNearest(new Point((int)Math.Round(center.X), (int)Math.Round(center.Y)));
            Vec2? cursor = MouseTracker.QueryDesktopCursor();
            commandMenu.Update(center, monitor.WorkArea, cursor ?? pointerDesktop);
            commandHit = commandMenu.CreateHitSnapshot();
        }

        private void UpdateHoverCursor()
        {
            if (dragging) SetCursor(WaylandOverlay.CursorShape.Grabbing);
            else if (commandMenu.Target != null)
                SetCursor(commandHit.Contains(pointerDesktop) ? WaylandOverlay.CursorShape.Pointer : WaylandOverlay.CursorShape.Default);
            else SetCursor(loop.HitTest(pointerDesktop) ? WaylandOverlay.CursorShape.Grab : WaylandOverlay.CursorShape.Default);
        }

        private void SetCursor(WaylandOverlay.CursorShape shape)
        {
            if (shape == cursorShape) return;
            cursorShape = shape;
            overlay.SetCursor(shape);
        }

        // Keep the clickable area to the pet (or the whole output while dragging / choosing a command).
        private void UpdateInputRegion(OutputState output, SlugcatPose pose)
        {
            Rectangle monitorBounds = output.Monitor.Bounds;
            Rectangle region;
            if (dragging || commandMenu.Target != null)
            {
                region = new Rectangle(0, 0, output.Info.LogicalWidth, output.Info.LogicalHeight);
            }
            else
            {
                RectangleF hit = pose.GraphicsBounds;
                hit.Inflate(-HitInset, -HitInset);
                hit.Intersect(monitorBounds);
                region = hit.Width > 0 && hit.Height > 0
                    ? Rectangle.FromLTRB((int)Math.Floor(hit.Left) - monitorBounds.X, (int)Math.Floor(hit.Top) - monitorBounds.Y,
                        (int)Math.Ceiling(hit.Right) - monitorBounds.X, (int)Math.Ceiling(hit.Bottom) - monitorBounds.Y)
                    : Rectangle.Empty;
            }
            // Small jitter is not worth a commit; the region only needs to roughly follow the pet.
            Rectangle previous = output.InputRegion;
            bool unchanged = previous.Width >= 0 && previous.X >= -1 &&
                Math.Abs(previous.X - region.X) <= 2 && Math.Abs(previous.Y - region.Y) <= 2 &&
                Math.Abs(previous.Right - region.Right) <= 2 && Math.Abs(previous.Bottom - region.Bottom) <= 2 &&
                previous.IsEmpty == region.IsEmpty && !(previous.X == -1 && previous.Y == -1);
            if (unchanged) return;
            output.InputRegion = region;
            overlay.SetInputRects(output.Info.Index, region.IsEmpty ? null
                : new[] { region.X, region.Y, region.Width, region.Height });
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
            if (commandMenu.IsVisible) content = RectangleF.Union(content, commandMenu.GetRenderBounds());
            foreach (Rectangle floor in debugFloors)
                if (floor.IntersectsWith(monitorBounds))
                    content = RectangleF.Union(content, RectangleF.FromLTRB(floor.Left, floor.Top - 2, floor.Right, floor.Bottom + 2));
            foreach (Rectangle wall in debugWalls)
                if (wall.IntersectsWith(monitorBounds))
                    content = RectangleF.Union(content, RectangleF.FromLTRB(wall.Left - 2, wall.Top, wall.Right + 2, wall.Bottom));
            foreach (DesktopFood food in loop.Foods.Foods)
            {
                if (!food.IsActive) continue;
                Vec2 at = DesktopWorldTransform.ToDesktop(food.Chunk.Position);
                RectangleF foodBounds = new RectangleF((float)at.X - 40, (float)at.Y - 40, 80, 80);
                if (foodBounds.IntersectsWith(monitorBounds)) content = RectangleF.Union(content, foodBounds);
            }
            if (lizard != null)
            {
                RectangleF lizardBounds = lizard.DesktopBounds();
                if (lizardBounds.IntersectsWith(monitorBounds)) content = RectangleF.Union(content, lizardBounds);
            }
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
                    if (debugFloors.Count > 0)
                        using (Pen pen = new Pen(Color.FromArgb(220, 255, 60, 60), 2f))
                            foreach (Rectangle floor in debugFloors)
                                g.DrawLine(pen, floor.Left - monitorBounds.X, floor.Top - monitorBounds.Y,
                                    floor.Right - monitorBounds.X, floor.Top - monitorBounds.Y);
                    if (debugWalls.Count > 0)
                        using (Pen pen = new Pen(Color.FromArgb(220, 60, 230, 255), 2f))
                            foreach (Rectangle wall in debugWalls)
                                g.DrawLine(pen, wall.Left - monitorBounds.X, wall.Top - monitorBounds.Y,
                                    wall.Left - monitorBounds.X, wall.Bottom - monitorBounds.Y);
                    // The lizard walks behind the slugcat.
                    if (lizard != null) lizardRenderer.Render(g, lizard, monitorBounds.Location);
                    RenderSpace space = new RenderSpace(monitorBounds);
                    // Food lying around goes behind the slugcat, food in its hand in front.
                    loop.Renderer.RenderFoods(g, loop.Foods, space, pose, false);
                    loop.Renderer.Render(g, pose, space, false, loop.World,
                        loop.Slugcat, loop.AI, loop.AssetStatus, loop.SelectedSlugcat);
                    loop.Renderer.RenderFoods(g, loop.Foods, space, pose, true);
                    renderTicks += Stopwatch.GetTimestamp() - t0;
                    if (commandMenu.IsVisible) commandMenu.Render(g, monitorBounds);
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
