using System;
using System.Collections.Generic;
using System.Drawing;
using RainWorldDesktopPet.Core;
using RainWorldDesktopPet.Desktop;
using RainWorldDesktopPet.Physics;

namespace SlugcatLinux.Creatures
{
    /// <summary>Lizard breeds: colours and head sprite variant (LizardHead{turn}.{HeadGraphic}).</summary>
    internal sealed class LizardBreed
    {
        internal string Name;
        internal Color Head;
        internal Color Body;
        internal int HeadGraphic;
        internal double Speed;      // simulation units per tick while walking
        internal double SizeScale;  // relative to a green lizard

        internal static readonly LizardBreed Green = new LizardBreed
        { Name = "green", Head = Color.FromArgb(255, 51, 255, 0), Body = Color.FromArgb(255, 38, 150, 30), HeadGraphic = 0, Speed = 1.0, SizeScale = 1.1 };
        internal static readonly LizardBreed Pink = new LizardBreed
        { Name = "pink", Head = Color.FromArgb(255, 255, 0, 255), Body = Color.FromArgb(255, 28, 22, 34), HeadGraphic = 1, Speed = 1.3, SizeScale = 1.0 };
        internal static readonly LizardBreed Blue = new LizardBreed
        { Name = "blue", Head = Color.FromArgb(255, 0, 130, 255), Body = Color.FromArgb(255, 24, 26, 40), HeadGraphic = 2, Speed = 1.5, SizeScale = 0.85 };
        internal static readonly LizardBreed White = new LizardBreed
        { Name = "white", Head = Color.FromArgb(255, 245, 245, 245), Body = Color.FromArgb(255, 225, 225, 230), HeadGraphic = 3, Speed = 1.1, SizeScale = 1.0 };

        internal static bool TryParse(string name, out LizardBreed breed)
        {
            foreach (LizardBreed b in new[] { Green, Pink, Blue, White })
                if (string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)) { breed = b; return true; }
            breed = null;
            return false;
        }
    }

    /// <summary>
    /// A desktop lizard (issue #4), first version. Simulation units and the 40 Hz tick are the
    /// same as the slugcat's; terrain comes from the shared DesktopCollisionWorld.
    ///
    /// Model: the head is driven by a small state machine (walk / idle / fall); the neck, torso,
    /// hips and tail follow it as a distance-constrained chain resting on the floor. Four feet
    /// plant on the floor and step in diagonal pairs when the body has moved past them.
    /// It walks window tops and screen floors; it does not climb walls yet.
    /// </summary>
    internal sealed class Lizard
    {
        internal const int SpineCount = 4;   // head, neck, torso, hips
        internal const int TailCount = 9;
        internal const int PointCount = SpineCount + TailCount;
        private const double Gravity = 0.9;
        private const double StanceHeight = 0.55; // body height above the floor, in leg lengths

        internal enum State { Walk, Idle, Fall }

        internal sealed class Foot
        {
            internal int Anchor;        // spine index the leg hangs from (1 = shoulders, 3 = hips)
            internal bool Near;         // drawn in front of the body
            internal double Reach;      // preferred offset along the facing direction
            internal Vec2 Position, PreviousPosition;
            internal Vec2 StepFrom, StepTo;
            internal double StepProgress = 1.0; // 1 = planted
        }

        internal readonly LizardBreed Breed;
        internal readonly Vec2[] Points = new Vec2[PointCount];
        internal readonly Vec2[] PreviousPoints = new Vec2[PointCount];
        internal readonly double[] Radii = new double[PointCount];
        private readonly double[] segmentLength = new double[PointCount];
        internal readonly Foot[] Feet;
        internal int Direction = 1;
        internal State Mode = State.Fall;
        internal double JawOpen, PreviousJawOpen;      // 0..1
        internal Vec2 LookTarget;
        internal readonly double LegLength;

        private readonly Random random;
        private Vec2 velocity;
        private double stateTimer;
        private double walkPhase;
        private DesktopSurface floor;          // surface currently walked on
        private Rectangle floorBounds;         // its bounds last tick, for riding moving windows
        private double accumulator;

        internal Lizard(LizardBreed breed, Vec2 spawn, int seed)
        {
            Breed = breed;
            random = new Random(seed);
            double s = breed.SizeScale;
            double[] spineRadius = { 5.5, 6.5, 7.5, 7.0 };
            double[] spineLength = { 0.0, 12.0, 14.0, 14.0 };
            for (int i = 0; i < SpineCount; i++)
            {
                Radii[i] = spineRadius[i] * s;
                segmentLength[i] = spineLength[i] * s;
            }
            for (int t = 0; t < TailCount; t++)
            {
                int i = SpineCount + t;
                double f = (t + 1) / (double)TailCount;
                Radii[i] = (6.0 * (1.0 - f) + 0.8 * f) * s;
                segmentLength[i] = (t == 0 ? 11.0 : 9.0) * s;
            }
            for (int i = 0; i < PointCount; i++)
            {
                double along = 0;
                for (int k = 1; k <= i; k++) along += segmentLength[k];
                Points[i] = PreviousPoints[i] = spawn - new Vec2(along, 0);
            }
            LegLength = 26.0 * s;
            Feet = new[]
            {
                new Foot { Anchor = 1, Near = true,  Reach = 12 * s },
                new Foot { Anchor = 1, Near = false, Reach = 5 * s },
                new Foot { Anchor = 3, Near = true,  Reach = 6 * s },
                new Foot { Anchor = 3, Near = false, Reach = -3 * s },
            };
            foreach (Foot f in Feet) f.Position = f.PreviousPosition = Points[f.Anchor] + new Vec2(f.Reach, LegLength * 0.7);
            LookTarget = spawn + new Vec2(100, 0);
        }

        internal Vec2 Head => Points[0];

        /// <summary>Test/preview pose: standing straight on a floor at <paramref name="floorHead"/>.Y.</summary>
        internal static Lizard CreatePosed(LizardBreed breed, int direction, Vec2 floorHead, double jawOpen)
        {
            Lizard lizard = new Lizard(breed, floorHead, 0);
            lizard.Direction = direction;
            double floorY = floorHead.Y;
            double x = floorHead.X;
            for (int i = 0; i < PointCount; i++)
            {
                if (i > 0) x -= direction * lizard.segmentLength[i];
                double y = floorY - lizard.Radii[i] - lizard.LegLength * StanceHeight * TailLift(i);
                lizard.Points[i] = lizard.PreviousPoints[i] = new Vec2(x, y);
            }
            foreach (Foot f in lizard.Feet)
                f.Position = f.PreviousPosition = new Vec2(lizard.Points[f.Anchor].X + direction * f.Reach, floorY);
            lizard.JawOpen = lizard.PreviousJawOpen = jawOpen;
            lizard.LookTarget = lizard.Points[0] + new Vec2(direction * 100, 0);
            lizard.Mode = State.Idle;
            return lizard;
        }

        /// <summary>Advance by real elapsed time using fixed 40 Hz ticks.</summary>
        internal void Advance(double elapsedSeconds, DesktopCollisionWorld world, Vec2? slugcat)
        {
            accumulator = Math.Min(accumulator + elapsedSeconds, SimulationConstants.LogicStepSeconds * 4);
            while (accumulator >= SimulationConstants.LogicStepSeconds)
            {
                accumulator -= SimulationConstants.LogicStepSeconds;
                Tick(world, slugcat);
            }
        }

        /// <summary>Interpolation factor between the previous and current tick, for rendering.</summary>
        internal double Alpha => accumulator / SimulationConstants.LogicStepSeconds;

        private void Tick(DesktopCollisionWorld world, Vec2? slugcat)
        {
            Array.Copy(Points, PreviousPoints, PointCount);
            foreach (Foot f in Feet) f.PreviousPosition = f.Position;
            PreviousJawOpen = JawOpen;

            RideFloor(world);
            Think(slugcat);
            switch (Mode)
            {
                case State.Walk: Walk(world); break;
                case State.Idle: Idle(world); break;
                case State.Fall: Fall(world); break;
            }
            FollowChain(world);
            UpdateFeet(world);
            KeepOnScreen(world);
        }

        // Moving windows carry the lizard along (same idea as the slugcat's surface movement).
        private void RideFloor(DesktopCollisionWorld world)
        {
            if (floor == null) return;
            DesktopSurface current = FindSurface(world, floor.Id, floor.Kind);
            if (current == null)
            {
                floor = null;
                if (Mode != State.Fall) StartFall(Vec2.Zero);
                return;
            }
            Rectangle now = current.Bounds;
            if (now.Width == floorBounds.Width && now != floorBounds)
            {
                Vec2 delta = DesktopWorldTransform.ToSimulationDelta(new Vec2(now.X - floorBounds.X, now.Y - floorBounds.Y));
                if (delta.Length < 400)
                {
                    for (int i = 0; i < PointCount; i++) { Points[i] += delta; PreviousPoints[i] += delta; }
                    foreach (Foot f in Feet) { f.Position += delta; f.PreviousPosition += delta; f.StepFrom += delta; f.StepTo += delta; }
                }
            }
            floor = current;
            floorBounds = now;
        }

        private void Think(Vec2? slugcat)
        {
            stateTimer -= SimulationConstants.LogicStepSeconds;
            turnCooldown -= SimulationConstants.LogicStepSeconds;
            double jawTarget = 0.0;
            Vec2 forward = Head + new Vec2(Direction * 80, 0);
            LookTarget = Vec2.Lerp(LookTarget, forward, 0.05);
            if (slugcat.HasValue && Mode != State.Fall)
            {
                Vec2 toPet = slugcat.Value - Head;
                double distance = toPet.Length;
                if (distance < 260)
                {
                    LookTarget = Vec2.Lerp(LookTarget, slugcat.Value, 0.25);
                    // Interested: turn towards the slugcat and get closer; snap the jaw when near.
                    int towards = toPet.X >= 0 ? 1 : -1;
                    if (Mode == State.Idle && distance > 50 && random.NextDouble() < 0.04) { Mode = State.Walk; stateTimer = 2.0; }
                    if (Mode == State.Walk && towards != Direction && Math.Abs(toPet.X) > 30 && turnCooldown <= 0 && random.NextDouble() < 0.05)
                        TurnAround();
                    // Close and facing it: stop and snap rather than walking past.
                    if (Mode == State.Walk && towards == Direction && distance < 60) { Mode = State.Idle; stateTimer = 1.0 + random.NextDouble(); }
                    if (distance < 70) jawTarget = 0.6 + 0.4 * Math.Max(0, Math.Sin(walkPhase * 0.7));
                }
            }
            if (Mode == State.Walk && stateTimer <= 0 && random.NextDouble() < 0.01)
            {
                Mode = State.Idle;
                stateTimer = 1.0 + random.NextDouble() * 3.0;
            }
            else if (Mode == State.Idle && stateTimer <= 0)
            {
                Mode = State.Walk;
                stateTimer = 2.0 + random.NextDouble() * 5.0;
                if (turnCooldown <= 0 && random.NextDouble() < 0.4) TurnAround();
            }
            if (Mode == State.Idle && random.NextDouble() < 0.004) jawTarget = 1.0; // the occasional yawn/hiss
            JawOpen += (jawTarget - JawOpen) * 0.3;
        }

        private void Walk(DesktopCollisionWorld world)
        {
            double speed = Breed.Speed;
            Vec2 head = Points[0];
            double nextX = head.X + Direction * speed;

            double wallX;
            long wallId;
            if (world.TryGetWall(head.X, head.Y - Radii[0], Direction, speed + Radii[0] + 4, out wallX, out wallId))
            {
                TurnAround();
                return;
            }

            double floorTop = FloorUnder(head);
            DesktopSurface ahead = FindFloor(world, nextX, floorTop - 6, 12);
            if (ahead == null)
            {
                // Ledge: usually turn back, sometimes drop off like a real lizard would.
                if (random.NextDouble() < 0.25) { StartFall(new Vec2(Direction * speed * 1.5, -2)); return; }
                TurnAround();
                return;
            }
            SetFloor(ahead);
            walkPhase += speed * 0.25;
            double bob = Math.Sin(walkPhase) * 0.6;
            Points[0] = new Vec2(nextX, ahead.Top - Radii[0] - LegLength * StanceHeight + bob);
        }

        private void Idle(DesktopCollisionWorld world)
        {
            DesktopSurface under = FindFloor(world, Points[0].X, Points[0].Y - 4, LegLength + 20);
            if (under == null) { StartFall(Vec2.Zero); return; }
            SetFloor(under);
            // Breathe and look around a little.
            walkPhase += 0.05;
            Vec2 rest = new Vec2(Points[0].X, under.Top - Radii[0] - LegLength * 0.4 + Math.Sin(walkPhase) * 0.5);
            Vec2 look = LookTarget - Points[0];
            if (look.Length > 1) rest += look / look.Length * 1.5;
            Points[0] = Vec2.Lerp(Points[0], rest, 0.2);
        }

        private void Fall(DesktopCollisionWorld world)
        {
            velocity = new Vec2(velocity.X * 0.99, Math.Min(velocity.Y + Gravity, 25));
            Vec2 from = Points[0];
            Vec2 to = from + velocity;
            DesktopSurface landing = FindFloor(world, to.X, from.Y + Radii[0], Math.Max(0, to.Y - from.Y) + LegLength);
            if (landing != null && velocity.Y >= 0)
            {
                SetFloor(landing);
                Points[0] = new Vec2(to.X, landing.Top - Radii[0] - LegLength * StanceHeight);
                Mode = State.Idle;
                stateTimer = 0.6;
                velocity = Vec2.Zero;
                return;
            }
            Points[0] = to;
        }

        private void StartFall(Vec2 initialVelocity)
        {
            Mode = State.Fall;
            velocity = initialVelocity;
            floor = null;
        }

        private double turnCooldown;

        private void TurnAround()
        {
            // Walk out of the turn so the body swings around behind the head instead of the
            // head flipping over a body that still points the old way.
            Direction = -Direction;
            turnCooldown = 1.5;
            Mode = State.Walk;
            stateTimer = 0.8 + random.NextDouble() * 0.8;
        }

        // Neck, torso, hips and tail follow the head at fixed distances and rest on the floor.
        // 1 along the spine; the tail leaves the hips at standing height and reaches the floor
        // over its first few segments.
        private static double TailLift(int i)
            => i < SpineCount ? 1.0 : Math.Max(0.0, 1.0 - (i - SpineCount + 1) / 5.0);

        private void FollowChain(DesktopCollisionWorld world)
        {
            for (int i = 1; i < PointCount; i++)
            {
                Vec2 p = Points[i];
                bool tail = i >= SpineCount;
                // A little sag pulls the chain down; while falling the tail streams behind.
                p += new Vec2(0, Mode == State.Fall ? 0.4 : (tail ? 1.2 : 0.3));
                // During a turn the body should swing around, not fold onto itself: pull each
                // point towards the straight continuation of the two points ahead of it (or,
                // for the neck, towards straight behind the head).
                Vec2 back = i >= 2 ? Points[i - 1] - Points[i - 2] : new Vec2(-Direction, 0);
                if (back.Length > 0.0001)
                {
                    Vec2 ahead = back / back.Length;
                    Vec2 straight = Points[i - 1] + ahead * segmentLength[i];
                    // The sharper the joint is folded back, the harder it is unfolded, or the
                    // distance constraint below would snap it back to the folded side.
                    Vec2 current = p - Points[i - 1];
                    double cos = current.Length > 0.0001 ? (current.X * ahead.X + current.Y * ahead.Y) / current.Length : 1.0;
                    double pull = (i == 1 ? 0.35 : 0.2) + 0.6 * Math.Max(0.0, -cos);
                    p = Vec2.Lerp(p, straight, pull);
                }
                Vec2 toParent = Points[i - 1] - p;
                double length = toParent.Length;
                if (length > 0.0001) p = Points[i - 1] - toParent / length * segmentLength[i];
                if (Mode != State.Fall)
                {
                    double top = FloorTopNear(world, p, i);
                    // The spine is held level at standing height; the tail leaves the hips at
                    // that height and only reaches the floor towards its tip.
                    double rest = top - Radii[i] - LegLength * StanceHeight * TailLift(i);
                    // Below rest: stand up at once; above it (after a turn or a step up): settle.
                    p = new Vec2(p.X, p.Y > rest ? rest : p.Y + (rest - p.Y) * 0.35);
                }
                Points[i] = p;
            }
        }

        private void UpdateFeet(DesktopCollisionWorld world)
        {
            for (int k = 0; k < Feet.Length; k++)
            {
                Foot f = Feet[k];
                Vec2 shoulder = Points[f.Anchor];
                if (Mode == State.Fall)
                {
                    Vec2 dangle = shoulder + new Vec2(Direction * f.Reach * 0.5, LegLength * 0.8);
                    f.Position = Vec2.Lerp(f.Position, dangle, 0.3);
                    f.StepProgress = 1.0;
                    continue;
                }
                double top = FloorTopNear(world, shoulder, f.Anchor);
                Vec2 ideal = new Vec2(shoulder.X + Direction * f.Reach, top);
                if (f.StepProgress < 1.0)
                {
                    f.StepProgress = Math.Min(1.0, f.StepProgress + 0.2 * Math.Max(1.0, Breed.Speed));
                    double t = f.StepProgress;
                    Vec2 p = Vec2.Lerp(f.StepFrom, f.StepTo, t);
                    f.Position = p - new Vec2(0, Math.Sin(t * Math.PI) * 6.0 * Breed.SizeScale);
                    continue;
                }
                // Diagonal gait: near-front with far-back, far-front with near-back.
                Foot partner = Feet[3 - k];
                bool othersStepping = false;
                for (int j = 0; j < Feet.Length; j++)
                    if (j != k && Feet[j] != partner && Feet[j].StepProgress < 1.0) othersStepping = true;
                double off = (f.Position - ideal).Length;
                if ((off > LegLength * 0.75 || Math.Abs(f.Position.Y - top) > 3) && !othersStepping)
                {
                    f.StepFrom = f.Position;
                    f.StepTo = ideal + new Vec2(Direction * LegLength * (Mode == State.Walk ? 0.35 : 0.0), 0);
                    f.StepProgress = 0.0;
                }
                // Never let a planted foot stretch beyond the leg.
                Vec2 reach = f.Position - shoulder;
                if (reach.Length > LegLength * 1.15) f.Position = shoulder + reach / reach.Length * LegLength * 1.15;
            }
        }

        private void KeepOnScreen(DesktopCollisionWorld world)
        {
            Rectangle bounds = world.VirtualBounds;
            if (bounds.Width <= 0) return;
            double bottom = DesktopWorldTransform.ToSimulationLength(bounds.Bottom);
            double left = DesktopWorldTransform.ToSimulationLength(bounds.Left);
            double right = DesktopWorldTransform.ToSimulationLength(bounds.Right);
            if (Points[0].Y > bottom + 200 || Points[0].X < left - 200 || Points[0].X > right + 200)
            {
                // Lost (e.g. the monitor layout changed): drop back in near the middle.
                Vec2 spawn = new Vec2((left + right) * 0.5, DesktopWorldTransform.ToSimulationLength(bounds.Top) + 50);
                Vec2 shift = spawn - Points[0];
                for (int i = 0; i < PointCount; i++) Points[i] = PreviousPoints[i] = Points[i] + shift;
                foreach (Foot f in Feet) f.Position = f.PreviousPosition = f.Position + shift;
                StartFall(Vec2.Zero);
            }
        }

        // ---- terrain helpers ----

        private void SetFloor(DesktopSurface surface)
        {
            if (floor == null || floor.Id != surface.Id || floor.Kind != surface.Kind) floorBounds = surface.Bounds;
            floor = surface;
            if (Mode == State.Fall) Mode = State.Walk;
        }

        private double FloorUnder(Vec2 point)
            => floor != null ? floor.Top : point.Y + Radii[0] + LegLength * StanceHeight;

        private double FloorTopNear(DesktopCollisionWorld world, Vec2 p, int index)
        {
            DesktopSurface s = FindFloor(world, p.X, (floor != null ? floor.Top : p.Y) - 8, 30);
            if (s != null) return s.Top;
            return floor != null ? floor.Top : p.Y + Radii[index] + LegLength;
        }

        // Highest horizontal surface at x whose top lies in [y - 2, y + maximumDrop].
        private static DesktopSurface FindFloor(DesktopCollisionWorld world, double x, double y, double maximumDrop)
        {
            DesktopSurface best = null;
            IList<DesktopSurface> surfaces = world.Surfaces;
            for (int i = 0; i < surfaces.Count; i++)
            {
                DesktopSurface s = surfaces[i];
                if (!s.IsHorizontal || x < s.Left || x > s.Right) continue;
                double top = s.Top;
                if (top < y - 2.0 || top > y + maximumDrop) continue;
                if (best == null || top < best.Top) best = s;
            }
            return best;
        }

        private static DesktopSurface FindSurface(DesktopCollisionWorld world, long id, DesktopSurfaceKind kind)
        {
            IList<DesktopSurface> surfaces = world.Surfaces;
            for (int i = 0; i < surfaces.Count; i++)
                if (surfaces[i].Id == id && surfaces[i].Kind == kind) return surfaces[i];
            return null;
        }

        /// <summary>Rough desktop-pixel bounds of everything the renderer may draw.</summary>
        internal RectangleF DesktopBounds()
        {
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            for (int i = 0; i < PointCount; i++)
            {
                minX = Math.Min(minX, Math.Min(Points[i].X, PreviousPoints[i].X));
                maxX = Math.Max(maxX, Math.Max(Points[i].X, PreviousPoints[i].X));
                minY = Math.Min(minY, Math.Min(Points[i].Y, PreviousPoints[i].Y));
                maxY = Math.Max(maxY, Math.Max(Points[i].Y, PreviousPoints[i].Y));
            }
            foreach (Foot f in Feet)
            {
                minX = Math.Min(minX, f.Position.X); maxX = Math.Max(maxX, f.Position.X);
                minY = Math.Min(minY, f.Position.Y); maxY = Math.Max(maxY, f.Position.Y);
            }
            double pad = 26 * Breed.SizeScale;
            Vec2 a = DesktopWorldTransform.ToDesktop(new Vec2(minX - pad, minY - pad));
            Vec2 b = DesktopWorldTransform.ToDesktop(new Vec2(maxX + pad, maxY + pad));
            return RectangleF.FromLTRB((float)a.X, (float)a.Y, (float)b.X, (float)b.Y);
        }
    }
}
