using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using RainWorldDesktopPet.Core;
using RainWorldDesktopPet.Creature;
using RainWorldDesktopPet.Desktop;
using RainWorldDesktopPet.Graphics;
using RainWorldDesktopPet.RainWorld;
using SlugcatLinux.Platform;

namespace SlugcatLinux
{
    internal static class Cli
    {
        internal static int Run(string[] args)
        {
            string still = null, slugcatName = "white", gamePath = null;
            bool terrain = true, stats = false, edges = false, edgesDebug = false, foodQuest = false;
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
                    case "--edges": edges = true; break;
                    case "--food-quest": foodQuest = true; break;
                    case "--edges-debug": edges = edgesDebug = true; break;
                    case "--list-windows": return ListWindows();
                    case "--list-sprites": return ListSprites(i + 1 < args.Length ? args[i + 1] : "", gamePath);
                    case "--sprite-sheet": return SpriteSheet(Next(args, ref i), Next(args, ref i), gamePath);
                    case "--lizard-poses": return LizardPoses(Next(args, ref i), gamePath);
                    case "--jump-probe": return JumpProbe();
                    case "--food-quest-sim": return SlugcatLinux.Navigation.FoodQuest.Simulate(RainWorldDesktopPet.Creature.SlugcatId.White);
                    case "--capture-window": { string address = Next(args, ref i); return CaptureWindow(address, Next(args, ref i)); }
                    case "--detect-edges": { string input = Next(args, ref i); return DetectEdges(input, Next(args, ref i)); }
                    default:
                        Console.Error.WriteLine("usage: slugcat-linux [--slugcat white|yellow|red|...] [--game <Rain World dir>] [--no-terrain] [--edges] [--edges-debug] [--food-quest] [--lizard green|pink|blue|white|none] [--fps 30] [--stats] [--list-windows] [--list-sprites [filter]] [--render-still out.png [--seconds 3]]");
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
            return OverlayRunner.Run(installation, overlayId, terrain, fps, stats, breed, edges, edgesDebug, foodQuest);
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

        // Dev aid: each breed drawn facing left and right in a fixed straight pose, jaw closed and open.
        // Dev aid: print the measured jump envelope.
        private static int JumpProbe()
        {
            SlugcatLinux.Navigation.JumpEnvelope e = SlugcatLinux.Navigation.JumpEnvelope.Measure(RainWorldDesktopPet.Creature.SlugcatId.White);
            Console.WriteLine("max rise " + e.MaxRise.ToString("0.0") + " sim units (" +
                DesktopWorldTransform.ToDesktopLength(e.MaxRise).ToString("0") + " desktop px)");
            foreach (var t in e.Trajectories)
            {
                if (t.Direction < 0) continue;
                double dx;
                int tick;
                string back = t.DescendingCrossing(0, out dx, out tick) ? $"back at take-off height dx {dx,6:0.0} tick {tick}" : "";
                Console.WriteLine($"  {t,-28} rise {t.MaxRise,5:0.0}  ground {t.GroundMinDx,6:0.0}..{t.GroundMaxDx,5:0.0}  {back}");
            }
            return 0;
        }

        // Dev aid: capture one window by Hyprland address (or "active") to a PNG.
        private static int CaptureWindow(string address, string outputPath)
        {
            if (address == "active")
            {
                using (System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(HyprlandIpc.Request("j/activewindow")))
                    address = doc.RootElement.GetProperty("address").GetString();
            }
            using (WindowCapture capture = WindowCapture.Open())
            {
                if (capture == null) { Console.Error.WriteLine("Window capture unavailable (needs Hyprland toplevel export)."); return 1; }
                WindowCapture.Frame frame = new WindowCapture.Frame();
                Stopwatch watch = Stopwatch.StartNew();
                if (!capture.TryCapture(WindowEnumerator.ParseAddress(address), frame)) { Console.Error.WriteLine("Capture failed for " + address); return 1; }
                double ms = watch.Elapsed.TotalMilliseconds;
                SkiaSharp.SKImageInfo info = new SkiaSharp.SKImageInfo(frame.Width, frame.Height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul);
                using (SkiaSharp.SKBitmap bitmap = new SkiaSharp.SKBitmap(info))
                {
                    System.Runtime.InteropServices.Marshal.Copy(frame.Pixels, 0, bitmap.GetPixels(), frame.Width * frame.Height * 4);
                    using (SkiaSharp.SKData data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 90))
                    using (System.IO.FileStream file = System.IO.File.Create(outputPath))
                        data.SaveTo(file);
                }
                Console.WriteLine("Captured " + address + " " + frame.Width + "x" + frame.Height + " in " + ms.ToString("0.0") + " ms -> " + outputPath);
            }
            return 0;
        }

        // Dev aid: run the window-edge detector on an image and draw what it found
        // (red = floors, cyan = walls) over a dimmed copy.
        private static int DetectEdges(string inputPath, string outputPath)
        {
            using (SkiaSharp.SKBitmap source = SkiaSharp.SKBitmap.Decode(inputPath))
            {
                if (source == null) { Console.Error.WriteLine("Cannot read " + inputPath); return 1; }
                using (SkiaSharp.SKBitmap bgra = source.Copy(SkiaSharp.SKColorType.Bgra8888))
                {
                    byte[] pixels = bgra.Bytes;
                    SlugcatLinux.Terrain.EdgeDetector detector = new SlugcatLinux.Terrain.EdgeDetector();
                    detector.Detect(pixels, bgra.Width, bgra.Height, bgra.RowBytes); // warm up the JIT
                    Stopwatch watch = Stopwatch.StartNew();
                    List<SlugcatLinux.Terrain.EdgeLine> lines = detector.Detect(pixels, bgra.Width, bgra.Height, bgra.RowBytes);
                    double ms = watch.Elapsed.TotalMilliseconds;
                    using (SkiaSharp.SKCanvas canvas = new SkiaSharp.SKCanvas(bgra))
                    using (SkiaSharp.SKPaint dim = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(0, 0, 0, 150) })
                    using (SkiaSharp.SKPaint floor = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(255, 60, 60), StrokeWidth = 3 })
                    using (SkiaSharp.SKPaint wall = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(60, 230, 255), StrokeWidth = 3 })
                    {
                        canvas.DrawRect(0, 0, bgra.Width, bgra.Height, dim);
                        foreach (SlugcatLinux.Terrain.EdgeLine l in lines)
                        {
                            if (l.Horizontal) canvas.DrawLine(l.Start, l.Position, l.End, l.Position, floor);
                            else canvas.DrawLine(l.Position, l.Start, l.Position, l.End, wall);
                        }
                    }
                    using (SkiaSharp.SKData data = bgra.Encode(SkiaSharp.SKEncodedImageFormat.Png, 90))
                    using (System.IO.FileStream file = System.IO.File.Create(outputPath))
                        data.SaveTo(file);
                    foreach (SlugcatLinux.Terrain.EdgeLine l in lines) Console.WriteLine("  " + l);
                    Console.WriteLine(lines.Count + " lines in " + ms.ToString("0.0") + " ms (" + bgra.Width + "x" + bgra.Height + ") -> " + outputPath);
                }
            }
            return 0;
        }

        private static int LizardPoses(string outPath, string gamePath)
        {
            RainWorldInstallation installation = new RainWorldLocator().Locate(gamePath);
            RainWorldAtlasSet atlas = installation == null ? null : new RainWorldAssetLoader(installation).TryLoadPlayerAtlas();
            if (atlas == null) { Console.Error.WriteLine("No atlas loaded."); return 1; }
            string[] breeds = { "green", "pink", "blue", "white" };
            const int cellW = 400, cellH = 170;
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
                        double floorY = DesktopWorldTransform.ToSimulationLength(row * cellH + cellH - 20);
                        double headX = DesktopWorldTransform.ToSimulationLength(col * cellW + (dir > 0 ? cellW - 70 : 70));
                        SlugcatLinux.Creatures.Lizard lizard = SlugcatLinux.Creatures.Lizard.CreatePosed(breed, dir,
                            new Vec2(headX, floorY), row % 2 == 1 ? 1.0 : 0.0);
                        renderer.Render(g, lizard, Point.Empty);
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
                if (lizard != null) lizard.Advance(now - last, loop.World, loop.Slugcat.Center);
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
                for (int k = 0; k < SlugcatLinux.Creatures.Lizard.PointCount; k++)
                    Console.WriteLine("  p" + k + " " + lizard.Points[k] + " dir " + lizard.Direction);
            Console.WriteLine("Wrote " + outPath + " (slugcat at " + loop.Slugcat.Center +
                (lizard != null ? ", lizard head at " + lizard.Head + " " + lizard.Mode : "") + ")");
            return 0;
        }
    }
}
