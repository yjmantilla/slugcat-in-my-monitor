using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using RainWorldDesktopPet.Core;
using RainWorldDesktopPet.Creature;
using RainWorldDesktopPet.Desktop;
using RainWorldDesktopPet.Graphics;
using RainWorldDesktopPet.Physics;
using RainWorldDesktopPet.RainWorld;
using SlugcatLinux.Creatures;

namespace SlugcatLinux
{
    internal static class Cli
    {
        internal static int Run(string[] args)
        {
            string still = null, slugcatName = "white", gamePath = null;
            bool terrain = true, stats = false;
            string lizardName = "green";
            double fps = 30.0;
            double seconds = 3.0;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--render-still": still = Next(args, ref i); break;
                    case "--slugcat": slugcatName = Next(args, ref i); break;
                    case "--seconds": seconds = double.Parse(Next(args, ref i), System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--game": gamePath = Next(args, ref i); break;
                    case "--no-terrain": terrain = false; break;
                    case "--lizard": lizardName = Next(args, ref i); break;
                    case "--fps": fps = Math.Clamp(double.Parse(Next(args, ref i), System.Globalization.CultureInfo.InvariantCulture), 10.0, 240.0); break;
                    case "--stats": stats = true; break;
                    case "--list-windows": return ListWindows();
                    case "--list-sprites": return ListSprites(i + 1 < args.Length ? args[i + 1] : "", gamePath);
                    case "--sprite-sheet": return SpriteSheet(Next(args, ref i), Next(args, ref i), gamePath);
                    case "--lizard-poses": return LizardPoses(Next(args, ref i), gamePath);
                    case "--lizard-climb-preview": return LizardClimbPreview(Next(args, ref i), gamePath);
                    case "--lizard-selftest": return LizardSelfTest();
                    default:
                        Console.Error.WriteLine("usage: slugcat-linux [--slugcat white|yellow|red|...] [--game <Rain World dir>] [--no-terrain] [--lizard green|pink|blue|white|none] [--fps 30] [--stats] [--list-windows] [--list-sprites [filter]] [--sprite-sheet <filter> <out.png>] [--lizard-poses <out.png>] [--lizard-climb-preview <out.png>] [--lizard-selftest] [--render-still <out.png> [--seconds 3]]");
                        return 2;
                }
            }
            SlugcatLinux.Creatures.LizardBreed breed = null;
            if (!string.Equals(lizardName, "none", StringComparison.OrdinalIgnoreCase) &&
                !SlugcatLinux.Creatures.LizardBreed.TryParse(lizardName, out breed))
            {
                Console.Error.WriteLine("Unknown lizard: " + lizardName + " (green, pink, blue, white or none)");
                return 2;
            }
            if (still != null) return RenderStill(still, slugcatName, seconds, gamePath, breed);

            RainWorldInstallation installation = new RainWorldLocator().Locate(gamePath);
            if (installation == null)
            {
                Console.Error.WriteLine("Rain World not found. Pass --game or set RAIN_WORLD_PATH.");
                return 1;
            }
            SlugcatId overlayId;
            if (!SlugcatProfiles.TryParse(slugcatName, out overlayId))
            {
                Console.Error.WriteLine("Unknown slugcat: " + slugcatName);
                return 2;
            }
            return OverlayRunner.Run(installation, overlayId, terrain, fps, stats, breed);
        }

        // Names of the atlas elements loaded from the game, optionally filtered (case-insensitive substring).
        private static int ListSprites(string filter, string gamePath)
        {
            RainWorldInstallation installation = new RainWorldLocator().Locate(gamePath);
            if (installation == null) { Console.Error.WriteLine("Rain World not found."); return 1; }
            RainWorldAtlasSet atlases = new RainWorldAssetLoader(installation).TryLoadPlayerAtlas();
            if (atlases == null) { Console.Error.WriteLine("No atlas loaded."); return 1; }
            List<string> names = new List<string>(atlases.SpriteNames);
            names.Sort(StringComparer.Ordinal);
            foreach (string name in names)
            {
                if (filter.Length > 0 && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                AtlasSprite sprite;
                atlases.TryGet(name, out sprite);
                AtlasElement e = sprite.Element;
                Console.WriteLine(name + "  frame " + e.Frame.Width + "x" + e.Frame.Height + " trim@" + e.SpriteSource.X + "," +
                    e.SpriteSource.Y + " source " + e.SourceSize.Width + "x" + e.SourceSize.Height);
            }
            return 0;
        }

        // Dev aid: draw every atlas element whose name contains the filter into a labelled grid (white on dark).
        private static int SpriteSheet(string filter, string outPath, string gamePath)
        {
            RainWorldInstallation installation = new RainWorldLocator().Locate(gamePath);
            RainWorldAtlasSet atlases = installation == null ? null : new RainWorldAssetLoader(installation).TryLoadPlayerAtlas();
            if (atlases == null) { Console.Error.WriteLine("No atlas loaded."); return 1; }
            List<string> names = new List<string>();
            foreach (string name in atlases.SpriteNames)
                if (!name.EndsWith(".png") && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) names.Add(name);
            names.Sort(StringComparer.Ordinal);
            const int cell = 96, columns = 10, zoom = 2;
            int rows = (names.Count + columns - 1) / columns;
            using (Bitmap sheet = new Bitmap(columns * cell, Math.Max(1, rows) * cell, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(sheet))
            using (Font font = new Font("DejaVu Sans", 7, FontStyle.Regular, GraphicsUnit.Point))
            using (SolidBrush text = new SolidBrush(Color.FromArgb(255, 160, 200, 255)))
            {
                g.Clear(Color.FromArgb(255, 30, 30, 36));
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                for (int n = 0; n < names.Count; n++)
                {
                    AtlasSprite sprite;
                    atlases.TryGet(names[n], out sprite);
                    AtlasElement e = sprite.Element;
                    int x0 = (n % columns) * cell, y0 = (n / columns) * cell;
                    float w = e.Frame.Width * zoom, h = e.Frame.Height * zoom;
                    float fit = Math.Min(1f, Math.Min((cell - 4) / w, (cell - 16) / h));
                    w *= fit; h *= fit;
                    float dx = x0 + (cell - w) / 2, dy = y0 + 2 + (cell - 16 - h) / 2;
                    g.DrawImage(sprite.Atlas.Image, new[] { new PointF(dx, dy), new PointF(dx + w, dy), new PointF(dx, dy + h) },
                        new RectangleF(e.Frame.X, e.Frame.Y, e.Frame.Width, e.Frame.Height), GraphicsUnit.Pixel);
                    g.DrawString(names[n].Replace("Lizard", "L"), font, text, new PointF(x0 + 2, y0 + cell - 13));
                }
                sheet.SavePng(outPath);
            }
            Console.WriteLine(names.Count + " sprites -> " + outPath);
            return 0;
        }

        // Headless acceptance checks for the four issue #6 regression scenarios, against a
        // synthetic desktop (a 1600x1000 monitor with optional window platforms).
        private static int LizardSelfTest()
        {
            int failures = 0;
            void Check(string name, Action scenario)
            {
                try { scenario(); Console.WriteLine("PASS  " + name); }
                catch (Exception e) { failures++; Console.WriteLine("FAIL  " + name + ": " + e.Message); }
            }

            Check("idle on a window top settles and stays supported", delegate
            {
                DesktopCollisionWorld world = SyntheticWorld(new Rectangle(0, 0, 1600, 1000),
                    new[] { Window(1, 400, 300, 500, 400) });
                Lizard lizard = new Lizard(SlugcatLinux.Creatures.LizardBreed.Pink,
                    DesktopWorldTransform.ToSimulation(new Vec2(650, 300 - 12)), 1);
                for (int i = 0; i < 200; i++) lizard.Advance(SimulationConstants.LogicStepSeconds, world, null);
                double windowTop = DesktopWorldTransform.ToSimulationLength(300);
                // The spine rides above the window top (it never sinks through the surface).
                for (int i = 0; i < Lizard.SpineCount; i++)
                    true_(lizard.Points[i].Y < windowTop, "spine point " + i + " sank through the window top");
                true_(lizard.Mode != Lizard.State.Fall, "lizard fell off the window while idle");
            });

            Check("walking off a ledge falls to the floor below", delegate
            {
                DesktopCollisionWorld world = SyntheticWorld(new Rectangle(0, 0, 1600, 1000),
                    new[] { Window(2, 400, 260, 300, 60) });
                Vec2 top = DesktopWorldTransform.ToSimulation(new Vec2(690, 260 - 12));
                Lizard lizard = new Lizard(SlugcatLinux.Creatures.LizardBreed.Pink, top, 2);
                // A slugcat below and to the right draws it off the ledge.
                Vec2 prey = DesktopWorldTransform.ToSimulation(new Vec2(900, 900));
                for (int i = 0; i < 600; i++) lizard.Advance(SimulationConstants.LogicStepSeconds, world, prey);
                double floorY = DesktopWorldTransform.ToSimulationLength(1000);
                true_(lizard.Head.Y <= floorY + 20, "lizard fell through the floor");
                true_(Math.Abs(lizard.Head.Y - (floorY - lizard.Radii[0] - lizard.LegLength * 0.55)) < 40,
                    "lizard never settled on the floor after the ledge (head y=" + lizard.Head.Y.ToString("0") + ")");
            });

            Check("a moving window carries the lizard", delegate
            {
                Rectangle screen = new Rectangle(0, 0, 1600, 1000);
                var windows = new List<DesktopWindowSnapshot> { Window(3, 400, 300, 500, 400) };
                DesktopCollisionWorld world = SyntheticWorld(screen, windows.ToArray());
                Lizard lizard = new Lizard(SlugcatLinux.Creatures.LizardBreed.Blue,
                    DesktopWorldTransform.ToSimulation(new Vec2(650, 300 - 10)), 3);
                for (int i = 0; i < 60; i++) lizard.Advance(SimulationConstants.LogicStepSeconds, world, null);
                Vec2 before = lizard.Center;
                windows[0] = Window(3, 480, 300, 500, 400); // +80 desktop px to the right
                world.RefreshFromSnapshots(windows);
                lizard.ApplyMovingSurfaceDelta(world);
                Vec2 delta = lizard.Center - before;
                double expected = DesktopWorldTransform.ToSimulationLength(80);
                true_(Math.Abs(delta.X - expected) < 1.5, "moving window did not carry the lizard (dx=" + delta.X.ToString("0.0") + ")");
            });

            Check("chasing the slugcat across two windows", delegate
            {
                // Two overlapping platforms: the lizard walks off the upper one, drops onto the
                // lower one, then walks to the prey there.
                DesktopCollisionWorld world = SyntheticWorld(new Rectangle(0, 0, 1600, 1000),
                    new[] { Window(4, 150, 300, 320, 40), Window(5, 360, 500, 420, 40) });
                Vec2 start = DesktopWorldTransform.ToSimulation(new Vec2(300, 300 - 12));
                Lizard lizard = new Lizard(SlugcatLinux.Creatures.LizardBreed.Pink, start, 4);
                Vec2 prey = DesktopWorldTransform.ToSimulation(new Vec2(650, 500 - 10));
                double startDistance = Vec2.Distance(lizard.Center, prey);
                for (int i = 0; i < 900; i++) lizard.Advance(SimulationConstants.LogicStepSeconds, world, prey);
                double endDistance = Vec2.Distance(lizard.Head, prey);
                true_(endDistance < 60, "lizard did not reach the slugcat on the second window (from " + startDistance.ToString("0") + " to " + endDistance.ToString("0") + ")");
            });

            Check("blue climbs a wall the green lizard cannot", delegate
            {
                // A tall window; the slugcat is above on its top. Blue (wall climber) should
                // gain height; green should not.
                double HeightGain(SlugcatLinux.Creatures.LizardBreed breed)
                {
                    DesktopCollisionWorld world = SyntheticWorld(new Rectangle(0, 0, 1600, 1200),
                        new[] { Window(6, 500, 400, 300, 500) });
                    // Start just outside the window's left wall, halfway up its height, so the
                    // body is pressed against the climbable left edge.
                    double wallLeft = DesktopWorldTransform.ToSimulationLength(500);
                    double radius = 5.5 * breed.SizeScale;
                    Lizard lizard = new Lizard(breed,
                        new Vec2(wallLeft - radius - 0.5, DesktopWorldTransform.ToSimulationLength(650)), 6);
                    Vec2 prey = DesktopWorldTransform.ToSimulation(new Vec2(650, 400));
                    double startY = lizard.Head.Y;
                    for (int i = 0; i < 600; i++) lizard.Advance(SimulationConstants.LogicStepSeconds, world, prey);
                    return startY - lizard.Head.Y; // positive = climbed up
                }
                double blue = HeightGain(SlugcatLinux.Creatures.LizardBreed.Blue);
                double green = HeightGain(SlugcatLinux.Creatures.LizardBreed.Green);
                Console.WriteLine("    blue climbed " + blue.ToString("0") + ", green " + green.ToString("0") + " sim units");
                true_(blue > 60, "blue lizard did not climb the wall (gained " + blue.ToString("0") + ")");
                true_(green < 40, "green lizard should not climb a vertical wall (gained " + green.ToString("0") + ")");
            });

            // Feedback round 2, items 1-3: a climber reaches the top of a window side and walks on
            // its top; it does not loop against a wall that ends below the target.
            Check("a climber climbs a window side onto its top", delegate
            {
                DesktopCollisionWorld world = SyntheticWorld(new Rectangle(0, 0, 1600, 1000),
                    new[] { Window(7, 500, 400, 300, 400) });
                double wallLeft = DesktopWorldTransform.ToSimulationLength(500);
                double radius = 5.5 * SlugcatLinux.Creatures.LizardBreed.White.SizeScale;
                Lizard lizard = new Lizard(SlugcatLinux.Creatures.LizardBreed.White,
                    new Vec2(wallLeft - radius - 1.0, DesktopWorldTransform.ToSimulationLength(700)), 7);
                // The slugcat sits on the window top, coaxing the lizard up and over.
                Vec2 prey = DesktopWorldTransform.ToSimulation(new Vec2(650, 400 - 12));
                for (int i = 0; i < 900; i++) lizard.Advance(SimulationConstants.LogicStepSeconds, world, prey);

                double windowTop = DesktopWorldTransform.ToSimulationLength(400);
                true_(lizard.Mode == Lizard.State.Walk || lizard.Mode == Lizard.State.Idle,
                    "climber did not finish on the window top (mode " + lizard.Mode + ")");
                true_(lizard.Head.Y <= windowTop + 2.0,
                    "climber did not reach the window top (head y=" + lizard.Head.Y.ToString("0") + " vs " + windowTop.ToString("0") + ")");
                true_(lizard.Head.X > wallLeft,
                    "climber did not get over the wall onto the window (head x=" + lizard.Head.X.ToString("0") + ")");
            });

            Check("a climber does not loop on a low window under an unreachable target", delegate
            {
                // A low window: its side ends at y=600. The slugcat hovers far above it, off any
                // surface. The lizard may climb and come to rest on the window top, but must not
                // slide on the wall forever.
                DesktopCollisionWorld world = SyntheticWorld(new Rectangle(0, 0, 1600, 1000),
                    new[] { Window(8, 500, 600, 300, 300) });
                double wallLeft = DesktopWorldTransform.ToSimulationLength(500);
                double radius = 5.5 * SlugcatLinux.Creatures.LizardBreed.Blue.SizeScale;
                Lizard lizard = new Lizard(SlugcatLinux.Creatures.LizardBreed.Blue,
                    new Vec2(wallLeft - radius - 1.0, DesktopWorldTransform.ToSimulationLength(800)), 8);
                Vec2 prey = DesktopWorldTransform.ToSimulation(new Vec2(700, 120)); // unreachable, above the wall top
                int climbTicks = 0;
                for (int i = 0; i < 1200; i++)
                {
                    lizard.Advance(SimulationConstants.LogicStepSeconds, world, prey);
                    if (lizard.Mode == Lizard.State.Climb) climbTicks++;
                }
                true_(climbTicks < 900, "lizard looped on a low wall (" + climbTicks + " climb ticks)");
            });

            Check("a climber gives up on a wall with no surface at its top", delegate
            {
                // The monitor's own left boundary has no walkable surface at its top. Start the
                // lizard near that top so it reaches it within the run; climbing it leads nowhere,
                // so it must give up rather than pin itself to the border.
                DesktopCollisionWorld world = SyntheticWorld(new Rectangle(200, 0, 1400, 1000),
                    new DesktopWindowSnapshot[0]);
                double boundaryX = DesktopWorldTransform.ToSimulationLength(200);
                double radius = 5.5 * SlugcatLinux.Creatures.LizardBreed.White.SizeScale;
                // Just below the usable ceiling so the top is a short climb away.
                Lizard lizard = new Lizard(SlugcatLinux.Creatures.LizardBreed.White,
                    new Vec2(boundaryX + radius + 1.0, DesktopWorldTransform.ToSimulationLength(90)), 9);
                Vec2 prey = DesktopWorldTransform.ToSimulation(new Vec2(230, 30)); // above, near the boundary top
                int climbTicks = 0;
                for (int i = 0; i < 1200; i++)
                {
                    lizard.Advance(SimulationConstants.LogicStepSeconds, world, prey);
                    if (lizard.Mode == Lizard.State.Climb) climbTicks++;
                }
                Console.WriteLine("    climb ticks on a top-less boundary wall: " + climbTicks + "/1200");
                true_(climbTicks < 700, "lizard pinned itself to a wall with no top surface (" + climbTicks + " climb ticks)");
            });

            Check("a lowering target makes the climber descend without teleporting up", delegate
            {
                // A tall window; the slugcat starts above the lizard so it climbs up. Halfway it
                // drops far below the lizard, so the lizard must climb down. The head must never jump
                // upward by more than ClimbSpeed in one tick (in particular, no snap to the wall top).
                DesktopCollisionWorld world = SyntheticWorld(new Rectangle(0, 0, 1600, 1400),
                    new[] { Window(10, 500, 300, 300, 900) });
                double wallLeft = DesktopWorldTransform.ToSimulationLength(500);
                double radius = 5.5 * SlugcatLinux.Creatures.LizardBreed.Blue.SizeScale;
                Lizard lizard = new Lizard(SlugcatLinux.Creatures.LizardBreed.Blue,
                    new Vec2(wallLeft - radius - 1.0, DesktopWorldTransform.ToSimulationLength(900)), 10);
                Vec2 aboveTarget = DesktopWorldTransform.ToSimulation(new Vec2(650, 320));
                Vec2 belowTarget = DesktopWorldTransform.ToSimulation(new Vec2(650, 1350));

                const double climbSpeed = 1.1;             // must match Lizard.ClimbSpeed
                double maxUpStep = 0;
                for (int i = 0; i < 900; i++)
                {
                    Vec2 prey = i < 150 ? aboveTarget : belowTarget;
                    bool wasClimbing = lizard.Mode == Lizard.State.Climb;
                    double before = lizard.Head.Y;
                    lizard.Advance(SimulationConstants.LogicStepSeconds, world, prey);
                    // Only judge climbing motion: walking has its own small bob and ledge steps.
                    if (wasClimbing && lizard.Mode == Lizard.State.Climb)
                        maxUpStep = Math.Max(maxUpStep, before - lizard.Head.Y);   // positive = moved up
                }
                Console.WriteLine("    max upward head step while climbing: " + maxUpStep.ToString("0.00") + " / climb speed " + climbSpeed);
                true_(maxUpStep <= climbSpeed + 0.5,
                    "climber teleported up by " + maxUpStep.ToString("0.00") + " in one tick while climbing (cap " + climbSpeed + ")");
            });

            Console.WriteLine(failures == 0 ? "All lizard self-tests passed." : failures + " lizard self-test(s) failed.");
            return failures == 0 ? 0 : 1;
        }

        private static void true_(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        private static DesktopWindowSnapshot Window(long id, int x, int y, int w, int h)
            => new DesktopWindowSnapshot { Handle = new IntPtr(id), Bounds = new Rectangle(x, y, w, h), Title = "w" + id, ClassName = "test" };

        private static DesktopCollisionWorld SyntheticWorld(Rectangle screen, DesktopWindowSnapshot[] windows)
        {
            MonitorManager.Override = new List<MonitorInfo> { new MonitorInfo("virtual", screen, screen, true) };
            WindowEnumerator.Enabled = false;
            DesktopCollisionWorld world = new DesktopCollisionWorld(new WindowEnumerator());
            world.RefreshFromSnapshots(new List<DesktopWindowSnapshot>(windows), true, false);
            return world;
        }

        // Dev aid: render a wall climber mid-climb so the climbing pose can be inspected.
        private static int LizardClimbPreview(string outPath, string gamePath)
        {
            RainWorldInstallation installation = new RainWorldLocator().Locate(gamePath);
            RainWorldAtlasSet atlas = installation == null ? null : new RainWorldAssetLoader(installation).TryLoadPlayerAtlas();
            if (atlas == null) { Console.Error.WriteLine("No atlas loaded."); return 1; }

            Rectangle screen = new Rectangle(0, 0, 800, 500);
            DesktopCollisionWorld world = SyntheticWorld(screen, new[] { Window(31, 320, 120, 260, 340) });
            double wallLeft = DesktopWorldTransform.ToSimulationLength(320);
            double radius = 5.5 * SlugcatLinux.Creatures.LizardBreed.Blue.SizeScale;
            SlugcatLinux.Creatures.Lizard lizard = new SlugcatLinux.Creatures.Lizard(
                SlugcatLinux.Creatures.LizardBreed.Blue,
                new Vec2(wallLeft - radius - 1.0, DesktopWorldTransform.ToSimulationLength(380)), 31);
            Vec2 prey = DesktopWorldTransform.ToSimulation(new Vec2(450, 120));
            for (int i = 0; i < 220; i++) lizard.Advance(SimulationConstants.LogicStepSeconds, world, prey);

            using (Bitmap frame = new Bitmap(screen.Width, screen.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(frame))
            using (SlugcatLinux.Creatures.LizardRenderer renderer = new SlugcatLinux.Creatures.LizardRenderer(atlas))
            {
                g.Clear(Color.FromArgb(255, 32, 34, 40));
                // Draw the window as a plain slab so the wall being climbed is visible.
                using (SolidBrush slab = new SolidBrush(Color.FromArgb(255, 70, 74, 86)))
                    g.FillRectangle(slab, new Rectangle(320, 120, 260, 340));
                renderer.Render(g, lizard, Point.Empty);
                frame.SavePng(outPath);
            }
            Console.WriteLine("Wrote " + outPath + " (mode " + lizard.Mode + ", head " + lizard.Head + ")");
            return 0;
        }

        // Dev aid: each breed drawn facing left and right in a fixed straight pose, jaw closed and open.
        // Takes an output image path; it draws every breed, so a breed name here is a mistake.
        private static int LizardPoses(string outPath, string gamePath)
        {
            SlugcatLinux.Creatures.LizardBreed ignored;
            if (SlugcatLinux.Creatures.LizardBreed.TryParse(outPath, out ignored))
            {
                Console.Error.WriteLine("--lizard-poses takes an output image path (e.g. --lizard-poses /tmp/poses.png); " +
                    "it draws every breed, so it does not take a breed name.");
                return 2;
            }
            RainWorldInstallation installation = new RainWorldLocator().Locate(gamePath);
            RainWorldAtlasSet atlas = installation == null ? null : new RainWorldAssetLoader(installation).TryLoadPlayerAtlas();
            if (atlas == null) { Console.Error.WriteLine("No atlas loaded."); return 1; }
            string[] breeds = { "green", "pink", "blue", "white" };
            // Each lizard is posed at the origin, measured, then drawn centred in its cell. A
            // healthy lizard is long (body + a long tail), so the cells must size to it rather
            // than to an assumed fixed rectangle.
            const int cellW = 520, cellH = 200;
            using (Bitmap sheet = new Bitmap(cellW * 2, cellH * breeds.Length, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(sheet))
            using (SlugcatLinux.Creatures.LizardRenderer renderer = new SlugcatLinux.Creatures.LizardRenderer(atlas))
            {
                g.Clear(Color.FromArgb(255, 70, 72, 80));
                for (int row = 0; row < breeds.Length; row++)
                    for (int col = 0; col < 2; col++)
                    {
                        SlugcatLinux.Creatures.LizardBreed breed;
                        SlugcatLinux.Creatures.LizardBreed.TryParse(breeds[row], out breed);
                        int dir = col == 0 ? -1 : 1;

                        // Pose the lizard on a floor at y = 0, facing left or right, then measure
                        // its desktop-pixel bounds and translate it to the cell centre.
                        SlugcatLinux.Creatures.Lizard lizard = SlugcatLinux.Creatures.Lizard.CreatePosed(
                            breed, dir, Vec2.Zero, row % 2 == 1 ? 1.0 : 0.0);
                        RectangleF bounds = lizard.DesktopBounds();
                        float cellX = col * cellW + cellW * 0.5f;
                        float cellY = row * cellH + cellH * 0.62f;
                        // The renderer draws at (desktop - origin); choose origin so the posed
                        // lizard's bounds centre lands on the cell centre.
                        Point origin = new Point(
                            (int)Math.Round(bounds.Left + bounds.Width * 0.5f - cellX),
                            (int)Math.Round(bounds.Top + bounds.Height * 0.5f - cellY));
                        renderer.Render(g, lizard, origin);
                    }
                sheet.SavePng(outPath);
            }
            Console.WriteLine("Wrote " + outPath);
            return 0;
        }

        // What the pet treats as terrain right now: monitors (work areas) and visible windows, top-most first.
        private static int ListWindows()
        {
            foreach (MonitorInfo m in MonitorManager.GetMonitors())
                Console.WriteLine("monitor " + m.Name + " bounds " + m.Bounds + " work " + m.WorkArea);
            WindowEnumerator enumerator = new WindowEnumerator();
            foreach (DesktopWindowSnapshot w in enumerator.Enumerate(IntPtr.Zero))
                Console.WriteLine("window 0x" + w.Handle.ToInt64().ToString("x") + " " + w.Bounds + " " + w.ClassName + " | " + w.Title);
            return enumerator.LastEnumerationSucceeded ? 0 : 1;
        }

        private static string Next(string[] args, ref int i)
        {
            if (i + 1 >= args.Length) throw new ArgumentException(args[i] + " needs a value");
            return args[++i];
        }

        // Simulate the pet for a while on a virtual 800x400 "monitor" (no real windows), then draw one frame.
        private static int RenderStill(string outPath, string slugcatName, double seconds, string gamePath,
            SlugcatLinux.Creatures.LizardBreed breed)
        {
            RainWorldInstallation installation = new RainWorldLocator().Locate(gamePath);
            if (installation == null)
            {
                Console.Error.WriteLine("Rain World not found. Pass --game or set RAIN_WORLD_PATH.");
                return 1;
            }
            Console.WriteLine("Rain World: " + installation.RootPath + " (" + installation.ReadGameVersion() + ")");

            SlugcatId id;
            if (!SlugcatProfiles.TryParse(slugcatName, out id))
            {
                Console.Error.WriteLine("Unknown slugcat: " + slugcatName);
                return 2;
            }

            Rectangle desk = new Rectangle(0, 0, 800, 400);
            MonitorManager.Override = new List<MonitorInfo> { new MonitorInfo("virtual", desk, desk, true) };
            WindowEnumerator.Enabled = false;
            MouseTracker.CursorSource = () => new Vec2(400, 150);

            GameLoop loop = new GameLoop(IntPtr.Zero, installation, id, 0, null);
            Console.WriteLine("Assets: " + loop.AssetStatus);
            SlugcatLinux.Creatures.Lizard lizard = breed == null ? null : new SlugcatLinux.Creatures.Lizard(breed,
                DesktopWorldTransform.ToSimulation(new Vec2(desk.Width * (Environment.GetEnvironmentVariable("SLUGCAT_LIZARD_X") is string lx ? double.Parse(lx, System.Globalization.CultureInfo.InvariantCulture) : 0.65), desk.Height * 0.5)), 1234);
            RainWorldAtlasSet lizardAtlas = lizard == null ? null : new RainWorldAssetLoader(installation).TryLoadPlayerAtlas();
            Stopwatch clock = Stopwatch.StartNew();
            double last = 0;
            while (clock.Elapsed.TotalSeconds < seconds)
            {
                loop.Advance(IntPtr.Zero);
                double now = clock.Elapsed.TotalSeconds;
                if (lizard != null)
                {
                    lizard.ApplyMovingSurfaceDelta(loop.World);
                    lizard.Advance(now - last, loop.World, loop.Slugcat.Center);
                }
                last = now;
                Thread.Sleep(8);
            }

            SlugcatPose pose = loop.BuildPose();
            using (Bitmap frame = new Bitmap(desk.Width, desk.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(frame))
            {
                g.Clear(Color.FromArgb(255, 32, 34, 40));
                if (lizard != null && lizardAtlas != null)
                    using (SlugcatLinux.Creatures.LizardRenderer lizardRenderer = new SlugcatLinux.Creatures.LizardRenderer(lizardAtlas))
                        lizardRenderer.Render(g, lizard, desk.Location);
                loop.Renderer.Render(g, pose, new RenderSpace(desk), false, loop.World,
                    loop.Slugcat, loop.AI, loop.AssetStatus, loop.SelectedSlugcat);
                frame.SavePng(outPath);
            }
            if (lizard != null && Environment.GetEnvironmentVariable("SLUGCAT_LIZARD_DUMP") != null)
            {
                Console.WriteLine("  head " + lizard.Head + " dir " + lizard.Direction + " mode " + lizard.Mode);
                for (int k = 0; k < SlugcatLinux.Creatures.Lizard.PointCount; k++)
                    Console.WriteLine("  p" + k + " " + lizard.Points[k]);
                for (int k = 0; k < lizard.Feet.Length; k++)
                    Console.WriteLine("  foot" + k + " " + lizard.Feet[k].Position);
            }
            Console.WriteLine("Wrote " + outPath + " (slugcat at " + loop.Slugcat.Center +
                (lizard != null ? ", lizard head at " + lizard.Head + " " + lizard.Mode : "") + ")");
            return 0;
        }
    }
}
