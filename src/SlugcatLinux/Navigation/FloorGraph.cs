using System;
using System.Collections.Generic;
using RainWorldDesktopPet.Core;
using RainWorldDesktopPet.Desktop;
using RainWorldDesktopPet.Physics;

namespace SlugcatLinux.Navigation
{
    /// <summary>
    /// The floors of the current collision snapshot and the moves between them: measured jumps,
    /// walking off an end, and dropping through a window floor. All in simulation units
    /// (y grows downward).
    /// </summary>
    internal sealed class FloorGraph
    {
        internal enum MoveKind { Jump, WalkOff, Drop }

        internal sealed class Floor
        {
            internal int Index;
            internal long Id;
            internal DesktopSurfaceKind Kind;
            internal double Left, Right, Top;
            internal bool LeftWalled, RightWalled; // a wall stands at this end (no walking off)
            internal readonly List<Move> Moves = new List<Move>();
            internal bool CanDropThrough { get { return Kind == DesktopSurfaceKind.WindowTop; } }
            internal bool Spans(double x, double margin) { return x >= Left + margin && x <= Right - margin; }
        }

        internal sealed class Move
        {
            internal MoveKind Kind;
            internal Floor From, To;
            internal double TakeoffX;      // centre x where the move starts
            internal int Direction;        // x input held during the move
            internal int HoldTicks;        // jump only
            internal JumpEnvelope.Trajectory Script; // jump only: the inputs to play from TakeoffX
            internal double LandingX;
            internal double AirTicks;
            /// <summary>Identifies the move across graph rebuilds (floors keep their id and height).</summary>
            internal string Key
                => From.Id + "@" + From.Top.ToString("0") + ">" + To.Id + "@" + To.Top.ToString("0") + ":" +
                   (Script != null ? Script.ToString() : Kind.ToString()) + ":" + (int)(TakeoffX / 24);
            public override string ToString()
                => (Script != null ? Script.Name : Kind.ToString()) + " " + From.Index + "->" + To.Index + " @" + TakeoffX.ToString("0") + " dir " + Direction +
                   (Kind == MoveKind.Jump ? " hold " + HoldTicks : "") + " land " + LandingX.ToString("0");
        }

        private const double SampleStep = 24.0;    // take-off spacing along a floor
        private const double EdgeMargin = 10.0;    // stay this far inside a floor's ends
        private const double LandingMargin = 12.0; // land at least this far inside the target
        private const double WalkSpeed = 4.0;      // sim units per tick, for move costs
        private const double MoveOverhead = 30.0;  // ticks: settle, stop, recover

        internal readonly List<Floor> Floors = new List<Floor>();
        internal readonly long Version;
        internal readonly string Signature;   // floors and walls; equal signatures give equal graphs
        internal readonly double BuildMilliseconds;
        private readonly double screenLeft, screenRight;
        private double lowestFloor = double.MinValue;

        private struct Wall { internal double X, Top, Bottom; internal int Blocks; } // Blocks: +1 stops rightward motion
        private readonly List<Wall> walls = new List<Wall>();
        private const double BodyHeight = 14.0; // hips bottom up to about the chest, for wall overlap
        private const double BodyHalfWidth = 7.0;

        internal FloorGraph(DesktopCollisionSnapshot snapshot, JumpEnvelope envelope)
        {
            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            Version = snapshot.Version;
            Signature = SignatureOf(snapshot);
            screenLeft = double.MaxValue;
            screenRight = double.MinValue;
            foreach (MonitorInfo m in snapshot.Monitors)
            {
                screenLeft = Math.Min(screenLeft, DesktopWorldTransform.ToSimulationLength(m.Bounds.Left));
                screenRight = Math.Max(screenRight, DesktopWorldTransform.ToSimulationLength(m.Bounds.Right));
            }
            foreach (DesktopSurface s in snapshot.Surfaces)
                if (s.BlocksPositiveX || s.BlocksNegativeX)
                    walls.Add(new Wall { X = s.WallX, Top = s.Top, Bottom = s.Bottom, Blocks = s.BlocksPositiveX ? 1 : -1 });
            foreach (DesktopSurface s in snapshot.Surfaces)
                if (s.IsHorizontal) AddSplit(s);
            foreach (Floor f in Floors) lowestFloor = Math.Max(lowestFloor, f.Top);
            foreach (Floor floor in Floors)
            {
                AddJumps(floor, envelope);
                AddWalkOffs(floor);
                if (floor.CanDropThrough) AddDrops(floor);
            }
            BuildMilliseconds = watch.Elapsed.TotalMilliseconds;
        }

        internal static string SignatureOf(DesktopCollisionSnapshot snapshot)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            foreach (DesktopSurface s in snapshot.Surfaces)
                if (s.IsHorizontal || s.BlocksPositiveX || s.BlocksNegativeX)
                    sb.Append((int)s.Kind).Append(',').Append(s.Bounds.X).Append(',').Append(s.Bounds.Y).Append(',')
                      .Append(s.Bounds.Width).Append(',').Append(s.Bounds.Height).Append(';');
            return sb.ToString();
        }

        /// <summary>This graph's floor matching another graph's floor (same surface, same height, overlapping).</summary>
        internal Floor Match(Floor other)
        {
            if (other == null) return null;
            foreach (Floor f in Floors)
                if (f.Id == other.Id && Math.Abs(f.Top - other.Top) < 1 && f.Left < other.Right && other.Left < f.Right)
                    return f;
            return null;
        }

        // A window standing on a floor cuts it: the slugcat cannot walk through the window's side.
        private void AddSplit(DesktopSurface s)
        {
            List<Wall> cuts = new List<Wall>();
            foreach (Wall w in walls)
                if (w.X > s.Left + 1 && w.X < s.Right - 1 && w.Top < s.Top - 4 && w.Bottom > s.Top - BodyHeight)
                    cuts.Add(w);
            cuts.Sort((a, b) => a.X.CompareTo(b.X));
            double left = s.Left;
            bool leftWalled = false, enteredWindow = false;
            for (int i = 0; i <= cuts.Count; i++)
            {
                double right = i < cuts.Count ? cuts[i].X : s.Right;
                // Under a window: entered past its left side and leaving by its right side.
                bool covered = enteredWindow && i < cuts.Count && cuts[i].Blocks < 0;
                if (!covered && right - left >= 2 * EdgeMargin + 4)
                    Floors.Add(new Floor
                    {
                        Index = Floors.Count, Id = s.Id, Kind = s.Kind, Left = left, Right = right, Top = s.Top,
                        LeftWalled = leftWalled, RightWalled = i < cuts.Count,
                    });
                left = right;
                leftWalled = true;
                enteredWindow = i < cuts.Count && cuts[i].Blocks > 0;
            }
        }

        // True when moving from a to b runs the body into the side of a wall.
        private bool HitsWall(double ax, double ay, double bx, double by)
        {
            if (Math.Abs(bx - ax) < 1e-9) return false;
            int dir = bx > ax ? 1 : -1;
            foreach (Wall w in walls)
            {
                if (w.Blocks != dir) continue;
                double face = w.X - dir * BodyHalfWidth;
                if ((ax - face) * dir > 0 || (bx - face) * dir < 0) continue; // not crossing the face
                double y = ay + (by - ay) * (face - ax) / (bx - ax);          // hips bottom at the face
                if (y > w.Top + 1 && y - BodyHeight < w.Bottom) return true;
            }
            return false;
        }

        /// <summary>A floor found inside a window's contents (not a window top or screen bottom).</summary>
        internal static bool IsInnerFloor(Floor f) => f.Id != DesktopCollisionWorld.WindowIdOf(f.Id);

        internal int MoveCount
        {
            get { int n = 0; foreach (Floor f in Floors) n += f.Moves.Count; return n; }
        }

        /// <summary>The floor this surface id refers to near x (several spans can share an id).</summary>
        internal Floor FloorOf(long surfaceId, double x)
        {
            Floor best = null;
            double bestDistance = double.MaxValue;
            foreach (Floor f in Floors)
            {
                if (f.Id != surfaceId) continue;
                double d = x < f.Left ? f.Left - x : x > f.Right ? x - f.Right : 0;
                if (d < bestDistance) { bestDistance = d; best = f; }
            }
            return bestDistance <= 30 ? best : null;
        }

        /// <summary>The floor something at (x, y) would come to rest on: the first one at or below it.</summary>
        internal Floor FloorBelow(double x, double y, Floor exclude = null)
        {
            Floor best = null;
            foreach (Floor f in Floors)
            {
                if (f == exclude || x < f.Left || x > f.Right || f.Top < y - 2) continue;
                if (best == null || f.Top < best.Top) best = f;
            }
            return best;
        }

        // ---- moves --------------------------------------------------------------------------

        private void AddJumps(Floor from, JumpEnvelope envelope)
        {
            // Keep the cheapest jump per (target floor, direction) so the graph stays small.
            Dictionary<long, Move> best = new Dictionary<long, Move>();
            for (double x = from.Left + EdgeMargin; x <= from.Right - EdgeMargin; x += SampleStep)
                foreach (JumpEnvelope.Trajectory t in envelope.Trajectories)
                {
                    // A run-up or backflip skid must fit on this floor.
                    if (x + t.GroundMinDx < from.Left + 4 || x + t.GroundMaxDx > from.Right - 4) continue;
                    double airTicks;
                    double landingX;
                    Floor to = Land(from, x, t, out landingX, out airTicks);
                    if (to == null || to == from) continue;
                    double cost = MoveOverhead + airTicks + HoldPenalty(t.HoldTicks);
                    long key = (long)to.Index * 4 + (t.Direction + 1);
                    Move existing;
                    if (best.TryGetValue(key, out existing) && existing.AirTicks + HoldPenalty(existing.HoldTicks) + MoveOverhead <= cost)
                        continue;
                    best[key] = new Move
                    {
                        Kind = MoveKind.Jump, From = from, To = to, TakeoffX = x, Direction = t.Direction,
                        HoldTicks = t.HoldTicks, LandingX = landingX, AirTicks = airTicks, Script = t,
                    };
                }
            from.Moves.AddRange(best.Values);
        }

        // Prefer gentler jumps when several reach the same floor: they overshoot less.
        private static double HoldPenalty(int hold) => hold * 0.5;

        // Follow the trajectory from (x, from.Top) until it comes down onto a floor.
        private Floor Land(Floor from, double x, JumpEnvelope.Trajectory t, out double landingX, out double airTicks)
        {
            landingX = 0;
            airTicks = 0;
            List<Vec2> p = t.Points;
            for (int i = 1; i < p.Count; i++)
            {
                double ax = x + p[i - 1].X, ay = from.Top - p[i - 1].Y;
                double bx = x + p[i].X, by = from.Top - p[i].Y;
                if (bx < screenLeft + 5 || bx > screenRight - 5) return null; // leaves the screen (or hits its side)
                if (i > t.JumpIndex && ay > lowestFloor + 5) return null;
                if (HitsWall(ax, ay, bx, by)) return null;
                if (i <= t.JumpIndex || by <= ay) continue;                                      // still rising: floors let it through
                foreach (Floor f in Floors)
                {
                    if (!(ay <= f.Top && by > f.Top)) continue;
                    double fr = (f.Top - ay) / Math.Max(1e-6, by - ay);
                    double cx = ax + (bx - ax) * fr;
                    if (!f.Spans(cx, 0)) continue;
                    // Coming back down on the take-off floor is no move; any other catch decides it.
                    if (!f.Spans(cx, LandingMargin) && f != from) return null;
                    landingX = cx;
                    airTicks = i;
                    return f;
                }
            }
            return null;
        }

        private void AddWalkOffs(Floor from)
        {
            foreach (int dir in new[] { -1, 1 })
            {
                if (dir < 0 ? from.LeftWalled : from.RightWalled) continue;
                double edge = dir < 0 ? from.Left : from.Right;
                double x = edge + dir * 14.0; // the body clears the end a little past it
                if (x < screenLeft + 5 || x > screenRight - 5) continue;
                Floor to = FloorBelow(x, from.Top + 4, from);
                if (to == null || !to.Spans(x, 4)) continue;
                double fall = to.Top - from.Top;
                from.Moves.Add(new Move
                {
                    Kind = MoveKind.WalkOff, From = from, To = to, TakeoffX = edge - dir * EdgeMargin, Direction = dir,
                    LandingX = x, AirTicks = Math.Sqrt(2 * Math.Max(1, fall) / 0.9),
                });
            }
        }

        private void AddDrops(Floor from)
        {
            Dictionary<int, Move> best = new Dictionary<int, Move>();
            for (double x = from.Left + EdgeMargin; x <= from.Right - EdgeMargin; x += SampleStep)
            {
                Floor to = FloorBelow(x, from.Top + 4, from);
                if (to == null || !to.Spans(x, LandingMargin)) continue;
                if (best.ContainsKey(to.Index)) continue;
                best[to.Index] = new Move
                {
                    Kind = MoveKind.Drop, From = from, To = to, TakeoffX = x, Direction = 0, LandingX = x,
                    AirTicks = Math.Sqrt(2 * Math.Max(1, to.Top - from.Top) / 0.9),
                };
            }
            from.Moves.AddRange(best.Values);
        }

        // ---- planning -----------------------------------------------------------------------

        /// <summary>
        /// Cheapest sequence of moves from (start floor, x) to the goal floor, counting walking
        /// along each floor to the next take-off. Null when the goal is out of reach.
        /// </summary>
        internal List<Move> Plan(Floor start, double startX, Floor goal, double goalX, Func<Move, bool> banned = null)
        {
            if (start == null || goal == null) return null;
            if (start == goal) return new List<Move>();
            int n = Floors.Count;
            double[] cost = new double[n];
            double[] arriveX = new double[n];
            Move[] via = new Move[n];
            bool[] done = new bool[n];
            for (int i = 0; i < n; i++) cost[i] = double.MaxValue;
            cost[start.Index] = 0;
            arriveX[start.Index] = startX;
            while (true)
            {
                int u = -1;
                for (int i = 0; i < n; i++)
                    if (!done[i] && cost[i] < double.MaxValue && (u < 0 || cost[i] < cost[u])) u = i;
                if (u < 0) return null;
                if (u == goal.Index) break;
                done[u] = true;
                foreach (Move m in Floors[u].Moves)
                {
                    if (banned != null && banned(m)) continue;
                    int v = m.To.Index;
                    if (done[v]) continue;
                    double c = cost[u] + Math.Abs(m.TakeoffX - arriveX[u]) / WalkSpeed + MoveOverhead + m.AirTicks;
                    if (v == goal.Index) c += Math.Abs(goalX - m.LandingX) / WalkSpeed;
                    if (c < cost[v]) { cost[v] = c; arriveX[v] = m.LandingX; via[v] = m; }
                }
            }
            List<Move> path = new List<Move>();
            for (int v = goal.Index; v != start.Index; v = via[v].From.Index) path.Add(via[v]);
            path.Reverse();
            return path;
        }

        /// <summary>Hop counts from a floor to every floor it can reach (-1 when unreachable).</summary>
        internal int[] Hops(Floor start)
        {
            int[] hops = new int[Floors.Count];
            for (int i = 0; i < hops.Length; i++) hops[i] = -1;
            if (start == null) return hops;
            Queue<Floor> queue = new Queue<Floor>();
            hops[start.Index] = 0;
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                Floor f = queue.Dequeue();
                foreach (Move m in f.Moves)
                    if (hops[m.To.Index] < 0) { hops[m.To.Index] = hops[f.Index] + 1; queue.Enqueue(m.To); }
            }
            return hops;
        }
    }
}
