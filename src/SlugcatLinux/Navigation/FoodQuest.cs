using System;
using System.Collections.Generic;
using RainWorldDesktopPet.Core;
using RainWorldDesktopPet.Creature;
using RainWorldDesktopPet.Physics;

namespace SlugcatLinux.Navigation
{
    /// <summary>
    /// Issue #8: puts a fruit somewhere on the desktop's floors (including the floors found
    /// inside windows) and steers the slugcat there across floors: walk to a take-off point,
    /// stop, jump with a measured jump, or drop through / walk off a floor. Once the slugcat
    /// stands on the fruit's floor the game's own approach-and-pick-up takes over.
    /// </summary>
    internal sealed class FoodQuest
    {
        private enum Phase { Walking, Airborne }

        private const double FirstFoodSeconds = 5.0;
        private const double NextFoodSeconds = 20.0;
        private const int WalkTimeoutTicks = 400;     // 10 s to reach a take-off point
        private const int AirTimeoutTicks = 200;
        private const double TakeoffTolerance = 9.0;

        private readonly JumpEnvelope envelope;
        private readonly Random random = new Random();
        private readonly bool verbose;
        private volatile FloorGraph graph;
        private System.Threading.Tasks.Task<FloorGraph> building;
        private long checkedVersion = -1;
        private int builds;
        private List<FloorGraph.Move> plan;
        private int planStep;
        private Phase phase;
        private int phaseTicks;
        private bool leftGround;
        private int stillTicks;
        private const int SettleTicks = 4;
        // Moves that failed, by key, until this navigator tick (they survive graph rebuilds).
        private readonly Dictionary<string, long> bannedUntil = new Dictionary<string, long>();
        private const int BanTicks = 40 * 60;
        private long navTicks;
        private double lastCenterX;
        private FloorGraph.Move activeMove; // the move being played; may belong to an older graph
        private DesktopFood questFood;
        private double nextFoodTime = -1;
        private string lastStatus = "";
        private double nextDiagnostic;

        private FoodQuest(JumpEnvelope envelope, bool verbose)
        {
            this.envelope = envelope;
            this.verbose = verbose;
        }

        /// <summary>Measures the jumps (needs the monitor override for a moment) and hooks food seeking.</summary>
        internal static FoodQuest Start(SlugcatId id, bool verbose)
        {
            FoodQuest quest = new FoodQuest(JumpEnvelope.Measure(id), verbose);
            DesktopFoodManager.SeekNavigator = quest.Navigate;
            return quest;
        }

        internal void Stop()
        {
            if (DesktopFoodManager.SeekNavigator == (DesktopFoodManager.SeekInputProvider)Navigate)
                DesktopFoodManager.SeekNavigator = null;
        }

        /// <summary>Once per frame, outside the simulation: rebuild the graph and place food.</summary>
        internal void Update(GameLoop loop, double now)
        {
            DesktopCollisionSnapshot snapshot = loop.World.CurrentSnapshot;
            if (snapshot == null) return;
            // Rebuild in the background when the floors or walls change; the old graph keeps
            // steering meanwhile. (The snapshot version also bumps on unchanged refreshes.)
            if (building != null && building.IsCompleted)
            {
                if (building.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
                {
                    graph = building.Result;
                    plan = null; // replanned on the next grounded tick; an active move keeps playing
                    if (verbose && (graph.BuildMilliseconds > 50 || ++builds % 20 == 1))
                        Log("graph: " + graph.Floors.Count + " floors, " + graph.MoveCount + " moves in " + graph.BuildMilliseconds.ToString("0") + " ms");
                }
                building = null;
            }
            if (building == null && snapshot.Version != checkedVersion)
            {
                checkedVersion = snapshot.Version;
                string signature = FloorGraph.SignatureOf(snapshot);
                if (graph == null || graph.Signature != signature)
                    building = System.Threading.Tasks.Task.Run(() => new FloorGraph(snapshot, envelope));
            }
            if (graph == null) return;

            if (nextFoodTime < 0) nextFoodTime = now + FirstFoodSeconds;
            if (questFood != null && verbose && now >= nextDiagnostic)
            {
                nextDiagnostic = now + 5;
                Slugcat c = loop.Slugcat;
                Vec2 f = questFood.Chunk.Position;
                FloorGraph.Floor h = graph.FloorOf(c.PrimarySupportingSurfaceId, c.Center.X);
                FloorGraph.Floor gl = graph.FloorBelow(f.X, f.Y - 4);
                Log($"  status: cat {c.Center.X:0},{c.Center.Y:0} grounded={c.State.Grounded} standing={c.State.Standing} floor {(h == null ? -1 : h.Index)}; " +
                    $"fruit {f.X:0},{f.Y:0} {questFood.State} floor {(gl == null ? -1 : gl.Index)}; seek={loop.Foods.InteractionState} command={loop.Command}");
            }
            if (questFood != null)
            {
                if (questFood.State == DesktopFoodState.Ignored)
                {
                    // Too full to want it; take it away and try again later.
                    loop.ClearFoods();
                    questFood = null;
                    nextFoodTime = now + NextFoodSeconds;
                }
                else if (!questFood.IsActive)
                {
                    Log("food eaten");
                    questFood = null;
                    nextFoodTime = now + NextFoodSeconds;
                }
                return;
            }
            if (now < nextFoodTime || ActiveFoods(loop) > 0) return;
            nextFoodTime = now + 3.0; // retry soon if nothing suitable
            PlaceFood(loop);
        }

        private void PlaceFood(GameLoop loop)
        {
            Slugcat cat = loop.Slugcat;
            FloorGraph.Floor here = graph.FloorOf(cat.PrimarySupportingSurfaceId, cat.Center.X);
            if (here == null) return;
            int[] hops = graph.Hops(here);
            // Prefer floors a few moves away, and floors inside windows over the screen bottom.
            List<FloorGraph.Floor> candidates = new List<FloorGraph.Floor>();
            List<double> weights = new List<double>();
            double total = 0;
            foreach (FloorGraph.Floor f in graph.Floors)
            {
                if (hops[f.Index] < 1 || f.Right - f.Left < 60) continue;
                if (graph.Hops(f)[here.Index] < 0) continue; // a dead end: no way back
                double w = Math.Min(hops[f.Index], 4);
                if (FloorGraph.IsInnerFloor(f)) w *= 2;
                candidates.Add(f);
                weights.Add(w);
                total += w;
            }
            if (candidates.Count == 0) return;
            double pick = random.NextDouble() * total;
            FloorGraph.Floor goal = candidates[candidates.Count - 1];
            for (int i = 0; i < candidates.Count; i++)
            {
                pick -= weights[i];
                if (pick <= 0) { goal = candidates[i]; break; }
            }
            double x = goal.Left + 25 + random.NextDouble() * Math.Max(0, goal.Right - goal.Left - 50);
            if (!loop.Foods.TryAddDangleFruit(new Vec2(x, goal.Top - 15))) return;
            IList<DesktopFood> items = loop.Foods.Foods;
            questFood = items[items.Count - 1];
            plan = null;
            Log("food on floor " + goal.Index + " (" + goal.Kind + ", " + hops[goal.Index] + " moves) at x " + x.ToString("0"));
        }

        private static int ActiveFoods(GameLoop loop)
        {
            int n = 0;
            foreach (DesktopFood f in loop.Foods.Foods) if (f.IsActive) n++;
            return n;
        }

        /// <summary>
        /// Dev aid (--food-quest-sim): a synthetic desktop with stacked windows, the real slugcat
        /// simulation, and only this navigator steering. Reports whether each goal floor is reached.
        /// </summary>
        internal static int Simulate(SlugcatId id)
        {
            JumpEnvelope envelope = JumpEnvelope.Measure(id);
            TraceJumps = true;
            System.Drawing.Rectangle screen = new System.Drawing.Rectangle(0, 0, 1600, 1000);
            IList<RainWorldDesktopPet.Desktop.MonitorInfo> saved = RainWorldDesktopPet.Desktop.MonitorManager.Override;
            bool savedEnabled = RainWorldDesktopPet.Desktop.WindowEnumerator.Enabled;
            int reached = 0, tried = 0;
            try
            {
                RainWorldDesktopPet.Desktop.MonitorManager.Override = new List<RainWorldDesktopPet.Desktop.MonitorInfo>
                    { new RainWorldDesktopPet.Desktop.MonitorInfo("sim", screen, screen, true) };
                RainWorldDesktopPet.Desktop.WindowEnumerator.Enabled = false;
                DesktopCollisionWorld world = new DesktopCollisionWorld(new RainWorldDesktopPet.Desktop.WindowEnumerator());
                // A staircase of windows plus one far up on the right.
                var windows = new List<RainWorldDesktopPet.Desktop.DesktopWindowSnapshot>();
                int n = 1;
                foreach (var r in new[] {
                    new System.Drawing.Rectangle(250, 920, 300, 80), new System.Drawing.Rectangle(650, 840, 300, 160),
                    new System.Drawing.Rectangle(1050, 740, 280, 260), new System.Drawing.Rectangle(1420, 880, 180, 120),
                    new System.Drawing.Rectangle(420, 760, 180, 50) })
                    windows.Add(new RainWorldDesktopPet.Desktop.DesktopWindowSnapshot
                        { Handle = new IntPtr(n++), Bounds = r, Title = "w" + n, ClassName = "sim" });
                world.RefreshFromSnapshots(windows, true, false);
                FloorGraph g = new FloorGraph(world.CurrentSnapshot, envelope);
                Console.WriteLine(g.Floors.Count + " floors, " + g.MoveCount + " moves, built in " + g.BuildMilliseconds.ToString("0.0") + " ms");
                foreach (FloorGraph.Floor f in g.Floors)
                {
                    Console.WriteLine($"  floor {f.Index}: {f.Kind} x {f.Left:0}..{f.Right:0} top {f.Top:0}");
                    foreach (FloorGraph.Move m in f.Moves) Console.WriteLine("      " + m);
                }
                FoodQuest quest = new FoodQuest(envelope, true) { graph = g };
                Slugcat cat = new Slugcat(new Vec2(DesktopWorldTransform.ToSimulationLength(100), DesktopWorldTransform.ToSimulationLength(950)), id);
                Vec2 mouse = new Vec2(-10000, -10000);
                for (int i = 0; i < 80; i++) cat.Step(VirtualInput.Neutral, world, mouse, Vec2.Zero);
                Random pickRandom = new Random(7);
                for (int round = 0; round < 14; round++)
                {
                    FloorGraph.Floor here = g.FloorOf(cat.PrimarySupportingSurfaceId, cat.Center.X);
                    int[] hops = g.Hops(here);
                    List<FloorGraph.Floor> reachable = g.Floors.FindAll(f => hops[f.Index] >= 1 && g.Hops(f)[here.Index] >= 0);
                    if (reachable.Count == 0) { Console.WriteLine("-- stuck on floor " + (here == null ? -1 : here.Index)); break; }
                    FloorGraph.Floor goal = reachable[pickRandom.Next(reachable.Count)];
                    tried++;
                    Vec2 food = new Vec2((goal.Left + goal.Right) / 2, goal.Top - 8);
                    Console.WriteLine($"-- goal floor {goal.Index} (from {(here == null ? -1 : here.Index)}, {hops[goal.Index]} moves)");
                    int tick;
                    for (tick = 0; tick < 4000; tick++)
                    {
                        VirtualInput input;
                        if (!quest.Navigate(cat, food, out input))
                        {
                            Vec2 off = food - cat.Center;
                            input = Math.Abs(off.X) > 17 ? new VirtualInput(off.X < 0 ? -1 : 1, 0, false, false) : VirtualInput.Neutral;
                        }
                        cat.Step(input, world, mouse, Vec2.Zero);
                        FloorGraph.Floor now = cat.State.Grounded ? g.FloorOf(cat.PrimarySupportingSurfaceId, cat.Center.X) : null;
                        if (now == goal && Math.Abs(food.X - cat.Center.X) < 25) break;
                    }
                    bool ok = tick < 4000;
                    if (ok) reached++;
                    Console.WriteLine(ok ? $"   reached in {tick} ticks ({tick / 40.0:0.0} s)" : "   FAILED, at " + cat.Center);
                }
            }
            finally
            {
                RainWorldDesktopPet.Desktop.MonitorManager.Override = saved;
                RainWorldDesktopPet.Desktop.WindowEnumerator.Enabled = savedEnabled;
            }
            Console.WriteLine($"reached {reached}/{tried}");
            return reached == tried ? 0 : 1;
        }

        // ---- steering (called from the simulation step) -----------------------------------------

        private bool Navigate(Slugcat cat, Vec2 food, out VirtualInput input)
        {
            input = VirtualInput.Neutral;
            FloorGraph g = graph;
            if (g == null) return false;
            phaseTicks++;

            navTicks++;
            lastCenterX = cat.Center.X;
            if (phase == Phase.Airborne)
            {
                FloorGraph.Move move = activeMove;
                if (!cat.State.Grounded) leftGround = true;
                if (move != null && (!leftGround || !cat.State.Grounded) && phaseTicks < AirTimeoutTicks)
                {
                    if (TraceJumps && move.Script != null && phaseTicks - 1 < move.Script.Points.Count)
                    {
                        Vec2 want = move.Script.Points[phaseTicks - 1];
                        double rise = move.From.Top - Math.Max(cat.BodyChunks[0].Position.Y + cat.BodyChunks[0].Radius,
                            cat.BodyChunks[1].Position.Y + cat.BodyChunks[1].Radius);
                        trace.Append($" [{phaseTicks - 1}] {cat.Center.X - launchX:0}/{want.X:0},{rise:0}/{want.Y:0}");
                    }
                    input = AirInput(move);
                    return true;
                }
                // Landed: did we end up where the move said?
                FloorGraph.Floor landed = g.FloorOf(cat.PrimarySupportingSurfaceId, cat.Center.X);
                bool hit = move != null && landed != null && landed == g.Match(move.To);
                if (!hit && move != null)
                {
                    Ban(move);
                    Log("missed " + move + ", landed on " + (landed == null ? "?" : landed.Index.ToString()));
                    if (TraceJumps) Log("  actual/predicted dx,rise:" + trace);
                }
                if (hit && plan != null && planStep < plan.Count && plan[planStep] == move) planStep++;
                else plan = null;
                activeMove = null;
                SetPhase(Phase.Walking);
            }

            if (!cat.State.Grounded) return false;
            FloorGraph.Floor here = g.FloorOf(cat.PrimarySupportingSurfaceId, cat.Center.X);
            // The fruit rests on its floor (centre a radius above it); allow a little sink/bounce.
            FloorGraph.Floor goal = g.FloorBelow(food.X, food.Y - 4);
            if (here == null || goal == null)
            {
                Status("cannot steer: " + (here == null ? "slugcat's floor (surface " + cat.PrimarySupportingSurfaceId.ToString("x") + ")" : "")
                    + (goal == null ? " fruit's floor" : "") + " not in the graph (" + g.Floors.Count + " floors)");
                return false;
            }
            if (here == goal)
            {
                plan = null;
                // The game's approach stops walking within 17 units and then only picks up within
                // 25 (centre to fruit), so a tall standing slugcat can end up waiting forever just
                // short of it. Close the remaining gap ourselves.
                Vec2 off = food - cat.Center;
                if (Math.Abs(off.X) <= 17 && off.Length > 24 && Math.Abs(off.X) > 3)
                {
                    input = new VirtualInput(off.X < 0 ? -1 : 1, 0, false, false);
                    return true;
                }
                return false;
            }

            if (plan == null || planStep >= plan.Count || plan[planStep].From != here)
            {
                plan = g.Plan(here, cat.Center.X, goal, food.X, IsBanned);
                planStep = 0;
                SetPhase(Phase.Walking);
                Status(plan == null ? "no route from floor " + here.Index + " to " + goal.Index
                    : "route " + string.Join(", ", plan));
                if (plan == null || plan.Count == 0) return false;
            }

            FloorGraph.Move next = plan[planStep];
            if (phaseTicks > WalkTimeoutTicks)
            {
                Ban(next);
                Log("gave up walking to " + next);
                plan = null;
                return false;
            }
            double dx = next.TakeoffX - cat.Center.X;
            switch (next.Kind)
            {
                case FloorGraph.MoveKind.WalkOff:
                    // Walk past the end; the fall starts by itself.
                    input = new VirtualInput(next.Direction, 0, false, false);
                    if (Math.Abs(dx) < 30 || Math.Sign(dx) != next.Direction) Launch();
                    return true;
                case FloorGraph.MoveKind.Drop:
                    if (Math.Abs(dx) > TakeoffTolerance) { input = Toward(dx); return true; }
                    input = new VirtualInput(0, 1, false, false, VirtualPosture.None, true);
                    Launch();
                    return true;
                default:
                    if (Math.Abs(dx) > TakeoffTolerance) { input = Toward(dx); return true; }
                    // Stand still before a measured jump; the probes started from rest.
                    bool still = Math.Abs(cat.BodyChunks[0].Velocity.X) < 1.0 && Math.Abs(cat.BodyChunks[1].Velocity.X) < 1.0;
                    if (!cat.State.Standing || cat.State.BodyMode != BodyModeIndex.Stand)
                    {
                        // Up stands the slugcat (on its press); the measured jumps start standing.
                        input = (phaseTicks & 3) == 0 ? new VirtualInput(0, -1, false, false) : VirtualInput.Neutral;
                        stillTicks = 0;
                        return true;
                    }
                    if (still && cat.State.Facing != next.Script.Facing)
                    {
                        // Turn round on the spot (one step), then settle again.
                        input = new VirtualInput(next.Script.Facing, 0, false, false);
                        stillTicks = 0;
                        return true;
                    }
                    stillTicks = still ? stillTicks + 1 : 0;
                    if (stillTicks < SettleTicks) return true;
                    stillTicks = 0;
                    Launch();
                    if (TraceJumps) trace.Append($" start standing={cat.State.Standing} mode={cat.State.BodyMode} anim={cat.State.Animation} face={cat.State.Facing}");
                    input = AirInput(next);
                    return true;
            }
        }

        private void Ban(FloorGraph.Move move) => bannedUntil[move.Key] = navTicks + BanTicks;

        private bool IsBanned(FloorGraph.Move move)
        {
            long until;
            return bannedUntil.TryGetValue(move.Key, out until) && until > navTicks;
        }

        internal static bool TraceJumps;
        private readonly System.Text.StringBuilder trace = new System.Text.StringBuilder();
        private double launchX;

        private void Launch()
        {
            activeMove = Current();
            trace.Clear();
            launchX = lastCenterX;
            SetPhase(Phase.Airborne);
            leftGround = false;
        }

        private VirtualInput AirInput(FloorGraph.Move move)
        {
            if (move.Kind == FloorGraph.MoveKind.Jump)
                return move.Script.InputAt(phaseTicks);
            return new VirtualInput(move.Kind == FloorGraph.MoveKind.WalkOff ? move.Direction : 0, 0, false, false);
        }

        private static VirtualInput Toward(double dx)
        {
            // Slow down close to the mark so the slugcat does not overshoot it.
            if (Math.Abs(dx) < 7) return new VirtualInput(0, 0, false, false);
            return new VirtualInput(dx < 0 ? -1 : 1, 0, false, false);
        }

        private FloorGraph.Move Current()
            => plan != null && planStep < plan.Count ? plan[planStep] : null;

        private void SetPhase(Phase p)
        {
            phase = p;
            phaseTicks = 0;
        }

        private void Status(string s)
        {
            if (s == lastStatus) return;
            lastStatus = s;
            Log(s);
        }

        private void Log(string s)
        {
            if (verbose) Console.WriteLine("food-quest: " + s);
        }
    }
}
