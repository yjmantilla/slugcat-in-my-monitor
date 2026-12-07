using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using SlugcatLinux.Platform;

namespace SlugcatLinux.Terrain
{
    /// <summary>
    /// Experimental terrain inside windows (issue #2). A background thread captures each visible
    /// window about once a second, finds long horizontal edges in it (toolbar bottoms, panel
    /// borders, table rules) and publishes the steady ones as extra floors, which the collision
    /// world asks for through <c>DesktopCollisionWorld.InnerFloorProvider</c>.
    /// </summary>
    internal sealed class WindowEdgeTerrain : IDisposable
    {
        private const double PeriodSeconds = 1.0;          // every visible window
        private const double PriorityPeriodSeconds = 0.25; // the window the slugcat stands in
        private const double VisibleTimeoutSeconds = 2.0; // forget windows the world stopped asking about
        private const int ConfirmHits = 2;                // captures a line must persist through
        // A line goes as soon as a changed capture no longer shows it: standing on air for a
        // second after content scrolls away looks worse than an occasional early fall.
        private const int MatchDistance = 3;              // device px
        private const double MatchOverlap = 0.7;
        private const int MinFloorLogicalWidth = 60;

        private sealed class Tracked
        {
            internal EdgeLine Line;
            internal int Hits, Misses;
        }

        private sealed class WindowState
        {
            internal Size LogicalSize;
            internal ulong Hash;
            internal readonly List<Tracked> Tracked = new List<Tracked>();
            internal volatile Rectangle[] LocalFloors = new Rectangle[0]; // window-relative, logical px
        }

        private readonly ConcurrentDictionary<long, Rectangle> visible = new ConcurrentDictionary<long, Rectangle>();
        private readonly ConcurrentDictionary<long, double> lastAsked = new ConcurrentDictionary<long, double>();
        private readonly ConcurrentDictionary<long, WindowState> states = new ConcurrentDictionary<long, WindowState>();
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly EdgeDetector detector = new EdgeDetector();
        private readonly Thread worker;
        private readonly bool showStats;
        private volatile bool stopRequested;
        private long priorityWindow;

        // Stats for --stats.
        private long captures, detections, workTicks;

        private WindowEdgeTerrain(bool showStats)
        {
            this.showStats = showStats;
            worker = new Thread(Run) { IsBackground = true, Name = "window-edges", Priority = ThreadPriority.BelowNormal };
        }

        /// <summary>Null when window capture is unavailable.</summary>
        internal static WindowEdgeTerrain Start(bool showStats)
        {
            using (WindowCapture probe = WindowCapture.Open())
                if (probe == null) return null;
            WindowEdgeTerrain terrain = new WindowEdgeTerrain(showStats);
            terrain.worker.Start();
            return terrain;
        }

        /// <summary>
        /// Floors inside this window in desktop px, or null. Called by the collision world on the
        /// main thread for every window it lays out, which also tells us which windows are visible.
        /// </summary>
        internal IList<Rectangle> FloorsFor(long windowId, Rectangle bounds)
        {
            visible[windowId] = bounds;
            lastAsked[windowId] = clock.Elapsed.TotalSeconds;
            return Translate(windowId, bounds);
        }

        private IList<Rectangle> Translate(long windowId, Rectangle bounds)
        {
            WindowState state;
            if (!states.TryGetValue(windowId, out state) || state.LogicalSize != bounds.Size) return null;
            Rectangle[] local = state.LocalFloors;
            if (local.Length == 0) return null;
            Rectangle[] floors = new Rectangle[local.Length];
            for (int i = 0; i < local.Length; i++)
            {
                Rectangle r = local[i];
                r.Offset(bounds.Location);
                floors[i] = r;
            }
            return floors;
        }

        /// <summary>
        /// The window whose inner floor the slugcat stands on (0 for none). It is captured more
        /// often so a floor that scrolls away drops the slugcat quickly.
        /// </summary>
        internal long PriorityWindow
        {
            get { return Interlocked.Read(ref priorityWindow); }
            set { Interlocked.Exchange(ref priorityWindow, value); }
        }

        private void Run()
        {
            WindowCapture capture = null;
            WindowCapture.Frame frame = new WindowCapture.Frame();
            double nextFull = 0;
            try
            {
                while (!stopRequested)
                {
                    double started = clock.Elapsed.TotalSeconds;
                    if (capture == null) capture = WindowCapture.Open();
                    if (capture != null)
                    {
                        if (started >= nextFull)
                        {
                            nextFull = started + PeriodSeconds;
                            CaptureAll(capture, frame, started);
                        }
                        else CapturePriority(capture, frame);
                    }
                    double wait = PriorityPeriodSeconds - (clock.Elapsed.TotalSeconds - started);
                    if (wait > 0) Thread.Sleep(TimeSpan.FromSeconds(wait));
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Window edge detection stopped: " + ex.Message);
            }
            finally
            {
                if (capture != null) capture.Dispose();
            }
        }

        private void CapturePriority(WindowCapture capture, WindowCapture.Frame frame)
        {
            long id = PriorityWindow;
            Rectangle bounds;
            if (id == 0 || !visible.TryGetValue(id, out bounds) || bounds.Width <= 0) return;
            long t0 = Stopwatch.GetTimestamp();
            if (capture.TryCapture(new IntPtr(id), frame))
            {
                captures++;
                Update(id, bounds, frame);
            }
            workTicks += Stopwatch.GetTimestamp() - t0;
        }

        private void CaptureAll(WindowCapture capture, WindowCapture.Frame frame, double now)
        {
            long t0 = Stopwatch.GetTimestamp();
            foreach (KeyValuePair<long, double> asked in lastAsked)
            {
                if (now - asked.Value > VisibleTimeoutSeconds)
                {
                    double ignored;
                    Rectangle ignoredBounds;
                    WindowState ignoredState;
                    lastAsked.TryRemove(asked.Key, out ignored);
                    visible.TryRemove(asked.Key, out ignoredBounds);
                    states.TryRemove(asked.Key, out ignoredState);
                    continue;
                }
                Rectangle bounds;
                if (stopRequested || !visible.TryGetValue(asked.Key, out bounds) || bounds.Width <= 0) continue;
                if (!capture.TryCapture(new IntPtr(asked.Key), frame)) continue;
                captures++;
                Update(asked.Key, bounds, frame);
            }
            workTicks += Stopwatch.GetTimestamp() - t0;
            if (showStats && now - lastStatsTime >= 30.0 && captures > 0)
            {
                lastStatsTime = now;
                Console.WriteLine($"edges: {captures} captures, {detections} detections, " +
                    $"{workTicks * 1000.0 / Stopwatch.Frequency / captures:0.0} ms/capture avg, " +
                    $"{CountFloors()} floors in {states.Count} windows");
            }
        }

        private double lastStatsTime;

        /// <summary>All current floors in desktop px (for the debug overlay).</summary>
        internal List<Rectangle> AllFloors()
        {
            List<Rectangle> all = new List<Rectangle>();
            foreach (KeyValuePair<long, WindowState> pair in states)
            {
                IList<Rectangle> floors;
                Rectangle bounds;
                if (visible.TryGetValue(pair.Key, out bounds) && (floors = Translate(pair.Key, bounds)) != null)
                    all.AddRange(floors);
            }
            return all;
        }

        private int CountFloors()
        {
            int n = 0;
            foreach (WindowState s in states.Values) n += s.LocalFloors.Length;
            return n;
        }

        private void Update(long id, Rectangle bounds, WindowCapture.Frame frame)
        {
            WindowState state = states.GetOrAdd(id, _ => new WindowState());
            if (state.LogicalSize != bounds.Size)
            {
                // Resized: old lines are meaningless.
                state.LogicalSize = bounds.Size;
                state.Tracked.Clear();
                state.Hash = 0;
                state.LocalFloors = new Rectangle[0];
            }

            ulong hash = Hash(frame);
            List<EdgeLine> found = null;
            if (hash != state.Hash)
            {
                state.Hash = hash;
                found = detector.Detect(frame.Pixels, frame.Width, frame.Height, frame.Stride);
                detections++;
            }
            Track(state, found);

            double scale = frame.Width / (double)bounds.Width;
            List<Rectangle> floors = new List<Rectangle>();
            foreach (Tracked t in state.Tracked)
            {
                if (t.Hits < ConfirmHits || !t.Line.Horizontal) continue;
                int x = (int)Math.Round(t.Line.Start / scale);
                int width = (int)Math.Round(t.Line.Length / scale);
                if (width < MinFloorLogicalWidth) continue;
                floors.Add(new Rectangle(x, (int)Math.Round(t.Line.Position / scale), width, 1));
            }
            state.LocalFloors = floors.ToArray();
        }

        // found == null: the pixels did not change, so every tracked line is seen again.
        private static void Track(WindowState state, List<EdgeLine> found)
        {
            if (found == null)
            {
                foreach (Tracked t in state.Tracked) { t.Hits++; t.Misses = 0; }
                return;
            }
            bool[] used = new bool[found.Count];
            foreach (Tracked t in state.Tracked)
            {
                int best = -1;
                for (int i = 0; i < found.Count; i++)
                {
                    if (used[i] || !Matches(t.Line, found[i])) continue;
                    best = i;
                    break;
                }
                if (best >= 0)
                {
                    used[best] = true;
                    t.Line = found[best];
                    t.Hits++;
                    t.Misses = 0;
                }
                else t.Misses++;
            }
            state.Tracked.RemoveAll(t => t.Misses > 0);
            for (int i = 0; i < found.Count; i++)
                if (!used[i]) state.Tracked.Add(new Tracked { Line = found[i], Hits = 1 });
        }

        private static bool Matches(EdgeLine a, EdgeLine b)
        {
            if (a.Horizontal != b.Horizontal || Math.Abs(a.Position - b.Position) > MatchDistance) return false;
            int overlap = Math.Min(a.End, b.End) - Math.Max(a.Start, b.Start);
            return overlap >= MatchOverlap * Math.Max(a.Length, b.Length);
        }

        // Cheap change check on a sparse sample of the pixels (FNV-1a over every 7th pixel).
        private static ulong Hash(WindowCapture.Frame frame)
        {
            ulong h = 14695981039346656037UL;
            byte[] p = frame.Pixels;
            int n = frame.Width * frame.Height * 4;
            for (int i = 0; i < n; i += 28)
            {
                h = (h ^ p[i]) * 1099511628211UL;
                h = (h ^ p[i + 1]) * 1099511628211UL;
                h = (h ^ p[i + 2]) * 1099511628211UL;
            }
            return h ^ (ulong)frame.Width ^ ((ulong)frame.Height << 32);
        }

        public void Dispose()
        {
            stopRequested = true;
            if (worker.IsAlive) worker.Join(2000);
        }
    }
}
