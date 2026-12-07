using System;
using System.Collections.Generic;
using System.Drawing;
using RainWorldDesktopPet.Core;
using RainWorldDesktopPet.Creature;
using RainWorldDesktopPet.Desktop;
using RainWorldDesktopPet.Physics;
using SlugcatLinux.Platform;

namespace SlugcatLinux.Navigation
{
    /// <summary>
    /// What a jump can reach, measured by running the real slugcat simulation on an empty
    /// synthetic floor rather than guessed: standing and running jumps with the jump button
    /// held for different lengths. Distances are in simulation units, relative to the take-off
    /// point; "rise" is how far the hips' underside is above the floor it left (up = positive).
    /// </summary>
    internal sealed class JumpEnvelope
    {
        /// <summary>
        /// One scripted jump, played from standing still: optional ground inputs (a run-up, or
        /// the run-and-reverse that makes a backflip), then the jump. Points are (dx, rise) per
        /// tick from the standing start, ground phase included.
        /// </summary>
        internal sealed class Trajectory
        {
            internal string Name;
            internal int Direction;   // x held from the jump on: -1, 0, 1
            internal int HoldTicks;   // ticks the jump button is held
            internal int AirX;        // x held after HoldTicks (lets a jump land shorter)
            internal int Facing = 1;  // the way the slugcat faces, standing, before the script starts
            internal readonly List<VirtualInput> Prefix = new List<VirtualInput>();
            internal readonly List<Vec2> Points = new List<Vec2>();
            internal double MaxRise;
            internal int ApexIndex;
            internal double GroundMinDx, GroundMaxDx; // ground excursion before take-off
            internal bool Running { get { return Prefix.Count > 0; } }
            internal int JumpIndex { get { return Prefix.Count; } }

            internal VirtualInput InputAt(int tick)
            {
                if (tick < Prefix.Count) return Prefix[tick];
                int j = tick - Prefix.Count;
                return new VirtualInput(j < HoldTicks ? Direction : AirX, 0, j < HoldTicks, false);
            }

            /// <summary>The same inputs left-right swapped, and/or from the other facing (not yet probed).</summary>
            internal Trajectory Variant(bool mirror, int facing)
            {
                int m = mirror ? -1 : 1;
                Trajectory v = new Trajectory { Name = Name, Direction = m * Direction, HoldTicks = HoldTicks, AirX = m * AirX, Facing = facing };
                foreach (VirtualInput i in Prefix) v.Prefix.Add(new VirtualInput(m * i.X, i.Y, i.Jump, i.Pickup));
                return v;
            }

            /// <summary>Horizontal offset where the falling part crosses this rise, if it does.</summary>
            internal bool DescendingCrossing(double rise, out double dx, out int tick)
            {
                dx = 0;
                tick = 0;
                if (rise > MaxRise) return false;
                for (int i = Math.Max(1, ApexIndex + 1); i < Points.Count; i++)
                {
                    Vec2 a = Points[i - 1], b = Points[i];
                    if (!(a.Y >= rise && b.Y < rise)) continue;
                    dx = a.X + (b.X - a.X) * (a.Y - rise) / Math.Max(1e-6, a.Y - b.Y);
                    tick = i;
                    return true;
                }
                return false;
            }

            public override string ToString() => Name + " dir " + Direction + " hold " + HoldTicks + " air " + AirX + " face " + Facing;
        }

        internal readonly List<Trajectory> Trajectories = new List<Trajectory>();
        internal double MaxRise { get; private set; }

        /// <summary>
        /// Runs the probes. Needs a moment of exclusive use of the monitor override, so call it
        /// before the overlay loop starts.
        /// </summary>
        internal static JumpEnvelope Measure(SlugcatId id)
        {
            JumpEnvelope envelope = new JumpEnvelope();
            IList<MonitorInfo> saved = MonitorManager.Override;
            bool savedEnabled = WindowEnumerator.Enabled;
            try
            {
                Rectangle screen = new Rectangle(0, 0, 4000, 1600);
                MonitorManager.Override = new List<MonitorInfo> { new MonitorInfo("probe", screen, screen, true) };
                WindowEnumerator.Enabled = false;
                DesktopCollisionWorld world = new DesktopCollisionWorld(new WindowEnumerator());
                world.RefreshFromSnapshots(new List<DesktopWindowSnapshot>(), true, false);
                double floor = DesktopWorldTransform.ToSimulationLength(screen.Bottom);

                List<Trajectory> scripts = new List<Trajectory>();
                foreach (int hold in new[] { 1, 4, 8, 20 })
                    scripts.Add(new Trajectory { Name = "stand", Direction = 0, HoldTicks = hold });
                foreach (int hold in new[] { 1, 4, 8, 20 })
                    foreach (int air in new[] { 1, 0, -1 })
                        scripts.Add(new Trajectory { Name = "stand", Direction = 1, HoldTicks = hold, AirX = air });
                // Straight up, then steer sideways near the top: climbs out of narrow gaps.
                foreach (int hold in new[] { 8, 20 })
                    scripts.Add(new Trajectory { Name = "up-over", Direction = 0, HoldTicks = hold, AirX = 1 });
                foreach (int hold in new[] { 4, 20 })
                {
                    Trajectory run = new Trajectory { Name = "run", Direction = 1, HoldTicks = hold, AirX = 1 };
                    for (int i = 0; i < 20; i++) run.Prefix.Add(new VirtualInput(1, 0, false, false));
                    scripts.Add(run);
                }
                // Backflip: run away, reverse, and jump during the skid. The highest jump there is.
                foreach (int reverse in new[] { 2, 5 })
                    foreach (int hold in new[] { 4, 20 })
                        foreach (int air in new[] { 1, 0, -1 })
                        {
                            Trajectory flip = new Trajectory { Name = "backflip", Direction = 1, HoldTicks = hold, AirX = air };
                            for (int i = 0; i < 14; i++) flip.Prefix.Add(new VirtualInput(-1, 0, false, false));
                            for (int i = 0; i < reverse; i++) flip.Prefix.Add(new VirtualInput(1, 0, false, false));
                            scripts.Add(flip);
                        }

                // Facing changes how some jumps come out (a backflip is a turn), so probe every
                // script both ways round from both facings instead of assuming symmetry.
                foreach (Trajectory script in scripts)
                    foreach (bool mirror in new[] { false, true })
                    {
                        if (mirror && script.Direction == 0 && script.AirX == 0 && script.Prefix.Count == 0) continue;
                        foreach (int facing in new[] { 1, -1 })
                        {
                            Trajectory t = script.Variant(mirror, facing);
                            if (!Probe(world, id, floor, t)) continue;
                            Extend(t);
                            envelope.Trajectories.Add(t);
                            envelope.MaxRise = Math.Max(envelope.MaxRise, t.MaxRise);
                        }
                    }
            }
            finally
            {
                MonitorManager.Override = saved;
                WindowEnumerator.Enabled = savedEnabled;
            }
            return envelope;
        }

        private static bool Probe(DesktopCollisionWorld world, SlugcatId id, double floor, Trajectory t)
        {
            Slugcat cat = new Slugcat(new Vec2(DesktopWorldTransform.ToSimulationLength(2000), floor - 30), id);
            Vec2 mouse = new Vec2(-10000, -10000);
            for (int i = 0; i < 80; i++) cat.Step(VirtualInput.Neutral, world, mouse, Vec2.Zero);
            // Face the requested way, then settle like the controller does before a jump.
            for (int i = 0; i < 3; i++) cat.Step(new VirtualInput(t.Facing, 0, false, false), world, mouse, Vec2.Zero);
            for (int i = 0; i < 40; i++) cat.Step(VirtualInput.Neutral, world, mouse, Vec2.Zero);
            if (!cat.State.Grounded || cat.State.Facing != t.Facing || !cat.State.Standing) return false;
            double startX = cat.Center.X;
            double ground = HipsBottom(cat);
            bool left = false;
            for (int tick = 0; tick < t.Prefix.Count + 160; tick++)
            {
                cat.Step(t.InputAt(tick), world, mouse, Vec2.Zero);
                double dx = cat.Center.X - startX;
                double rise = ground - HipsBottom(cat);
                t.Points.Add(new Vec2(dx, rise));
                if (tick < t.Prefix.Count)
                {
                    t.GroundMinDx = Math.Min(t.GroundMinDx, dx);
                    t.GroundMaxDx = Math.Max(t.GroundMaxDx, dx);
                    continue;
                }
                t.MaxRise = Math.Max(t.MaxRise, rise);
                if (rise > 4) left = true;
                if (left && cat.State.Grounded) break;
            }
            return left;
        }

        // The probe stops when the slugcat lands back on its own floor. Continue the fall
        // ballistically (gravity measured from the probe) so jumps down to lower floors count too.
        private static void Extend(Trajectory t)
        {
            List<Vec2> p = t.Points;
            int apex = t.JumpIndex;
            for (int i = apex + 1; i < p.Count; i++) if (p[i].Y > p[apex].Y) apex = i;
            t.ApexIndex = apex;
            int last = p.Count - 1;
            while (last > apex + 2 && p[last].Y < 3.0) last--; // drop the ground-contact samples
            if (last < apex + 2) return;
            p.RemoveRange(last + 1, p.Count - last - 1);
            double vx = p[last].X - p[last - 1].X;
            double vy = p[last].Y - p[last - 1].Y;
            double g = vy - (p[last - 1].Y - p[last - 2].Y);
            if (g > -0.2) g = -0.9;
            double x = p[last].X, y = p[last].Y;
            while (y > -1500 && p.Count < 600)
            {
                vy += g;
                x += vx;
                y += vy;
                p.Add(new Vec2(x, y));
            }
        }

        private static double HipsBottom(Slugcat cat)
        {
            BodyChunk hips = cat.BodyChunks[1];
            return Math.Max(hips.Position.Y + hips.Radius, cat.BodyChunks[0].Position.Y + cat.BodyChunks[0].Radius);
        }
    }
}
