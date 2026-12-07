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

namespace SlugcatLinux
{
    internal static class Cli
    {
        internal static int Run(string[] args)
        {
            string still = null, slugcatName = "white", gamePath = null;
            bool terrain = true, stats = false;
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
                    case "--fps": fps = Math.Clamp(double.Parse(Next(args, ref i), System.Globalization.CultureInfo.InvariantCulture), 10.0, 240.0); break;
                    case "--stats": stats = true; break;
                    case "--list-windows": return ListWindows();
                    default:
                        Console.Error.WriteLine("usage: slugcat-linux [--slugcat white|yellow|red|...] [--game <Rain World dir>] [--no-terrain] [--fps 30] [--stats] [--list-windows] [--render-still out.png [--seconds 3]]");
                        return 2;
                }
            }
            if (still != null) return RenderStill(still, slugcatName, seconds, gamePath);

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
            return OverlayRunner.Run(installation, overlayId, terrain, fps, stats);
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
        private static int RenderStill(string outPath, string slugcatName, double seconds, string gamePath)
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
            Stopwatch clock = Stopwatch.StartNew();
            while (clock.Elapsed.TotalSeconds < seconds)
            {
                loop.Advance(IntPtr.Zero);
                Thread.Sleep(8);
            }

            SlugcatPose pose = loop.BuildPose();
            using (Bitmap frame = new Bitmap(desk.Width, desk.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(frame))
            {
                g.Clear(Color.FromArgb(255, 32, 34, 40));
                loop.Renderer.Render(g, pose, new RenderSpace(desk), false, loop.World,
                    loop.Slugcat, loop.AI, loop.AssetStatus, loop.SelectedSlugcat);
                frame.SavePng(outPath);
            }
            Console.WriteLine("Wrote " + outPath + " (slugcat at " + loop.Slugcat.Center + ")");
            return 0;
        }
    }
}
