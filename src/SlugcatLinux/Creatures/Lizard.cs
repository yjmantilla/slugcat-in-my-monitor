using System;
using System.Collections.Generic;
using System.Drawing;
using RainWorldDesktopPet.Core;
using RainWorldDesktopPet.Desktop;
using RainWorldDesktopPet.Physics;

namespace SlugcatLinux.Creatures
{
    /// <summary>
    /// A desktop lizard whose body is a short spine (head, neck, torso, hips) plus a long,
    /// tapering tail, resting on four stepping feet (issue #4 / #6). Behaviour follows
    /// specs/lizard.md: it stands at hip height, walks window tops and screen floors, notices
    /// and chases the slugcat by sight, opens its jaw with distance, falls off ledges, and wall
    /// climbers (blue, white) scale vertical surfaces. Simulation units and the 40 Hz tick are
    /// the slugcat's; terrain comes from the shared DesktopCollisionWorld.
    /// </summary>
    internal sealed class Lizard
    {
        internal const int SpineCount = 4;   // head, neck, torso, hips
        internal const int TailCount = 9;
        internal const int PointCount = SpineCount + TailCount;

        private const double Gravity = 0.9;
        private const double StanceHeight = 0.9;     // hip height above the floor, in leg lengths
        private const double ClimbSpeed = 1.1;       // simulation units per tick up a wall

        internal enum State { Walk, Idle, Fall, Climb }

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
        internal readonly double SizeScale;

        private readonly Random random;
        private Vec2 velocity;
        private double stateTimer;
        private double walkPhase;
        private DesktopSurface floor;          // surface currently walked on
        private Rectangle floorBounds;         // its bounds last tick, for riding moving windows
        private double accumulator;

        // Behaviour and navigation.
        private LizardTileMap tileMap;
        private int mapVersion = -1;
        private readonly List<Vec2> waypoints = new List<Vec2>();
        private Vec2 destination;
        private bool hasDestination;
        private int behaviorTimer;
        private int lostSightTicks;
        private int preySpottedTicks;
        private int jawCooldown;
        private Vec2 lastKnownPrey;
        private Vec2 lastPathDestination;
        private bool hasPathDestination;

        // Wall climbing.
        private double climbFaceX;                 // x of the wall plane being gripped
        private int climbOutward = -1;             // side the lizard sits on relative to the wall
        private int climbGiveUp;                   // ticks to ignore walls after an unproductive climb
        private long unproductiveWallId;           // wall we climbed but could not get over
        private DesktopSurfaceKind unproductiveWallKind;
        private double climbBestDist;              // closest the head has got to the target height
        private int climbStallTicks;               // ticks without improving that distance

        internal Lizard(LizardBreed breed, Vec2 spawn, int seed)
        {
            Breed = breed;
            random = new Random(seed);
            SizeScale = breed.SizeScale;
            double s = SizeScale;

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
                segmentLength[i] = (t == 0 ? 11.0 : 9.0) * s * breed.TailLengthScale;
            }
            for (int i = 0; i < PointCount; i++)
            {
                double along = 0;
                for (int k = 1; k <= i; k++) along += segmentLength[k];
                Points[i] = PreviousPoints[i] = spawn - new Vec2(along, 0);
            }
            LegLength = 26.0 * s;
            // Feet are spread front-to-back so each leg reaches out to a distinct foothold on the
            // surface (front pair ahead, hind pair behind) instead of piling up under the body.
            Feet = new[]
            {
                new Foot { Anchor = 1, Near = true,  Reach = 16 * s },
                new Foot { Anchor = 1, Near = false, Reach = 8 * s },
                new Foot { Anchor = 3, Near = true,  Reach = 10 * s },
                new Foot { Anchor = 3, Near = false, Reach = -8 * s },
            };
            foreach (Foot f in Feet) f.Position = f.PreviousPosition = Points[f.Anchor] + new Vec2(f.Reach, LegLength * 0.7);
            LookTarget = spawn + new Vec2(100, 0);
            destination = spawn;
            lastKnownPrey = spawn;
        }

        internal Vec2 Head => Points[0];
        internal Vec2 Center => Points[SpineCount - 1];   // hips
        internal double Alpha => accumulator / SimulationConstants.LogicStepSeconds;
        internal Vec2 PointAt(int i, double alpha) => Vec2.Lerp(PreviousPoints[i], Points[i], alpha);
        internal Vec2 FootAt(int i, double alpha) => Vec2.Lerp(Feet[i].PreviousPosition, Feet[i].Position, alpha);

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

        /// <summary>
        /// Carry the lizard with a moving window it is standing on (issue #6, scenario 3). The
        /// overlay calls this after applying a live window movement so the window cannot slide
        /// out from under the body between refresh ticks.
        /// </summary>
        internal Vec2 ApplyMovingSurfaceDelta(DesktopCollisionWorld world)
        {
            if (floor == null) return Vec2.Zero;
            Vec2 delta = world.GetSurfaceMovement(floor.Id, floor.Kind);
            if (delta.LengthSquared < 0.000001 || delta.Length > 400.0) return Vec2.Zero;
            Translate(delta);
            return delta;
        }

        private void Translate(Vec2 delta)
        {
            for (int i = 0; i < PointCount; i++) { Points[i] += delta; PreviousPoints[i] += delta; }
            foreach (Foot f in Feet) { f.Position += delta; f.PreviousPosition += delta; f.StepFrom += delta; f.StepTo += delta; }
        }

        private void Tick(DesktopCollisionWorld world, Vec2? slugcat)
        {
            Array.Copy(Points, PreviousPoints, PointCount);
            foreach (Foot f in Feet) f.PreviousPosition = f.Position;
            PreviousJawOpen = JawOpen;

            EnsureTileMap(world);
            RideFloor(world);
            Think(world, slugcat);
            switch (Mode)
            {
                case State.Climb: Climb(world); break;
                case State.Fall: Fall(world); break;
                case State.Walk: Walk(world); break;
                default: Idle(world); break;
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
                if (delta.Length < 400) Translate(delta);
            }
            floor = current;
            floorBounds = now;
        }

        // ---- terrain map ----
        private void EnsureTileMap(DesktopCollisionWorld world)
        {
            if (tileMap != null && world.CurrentSnapshot.Version == mapVersion) return;
            mapVersion = (int)world.CurrentSnapshot.Version;
            tileMap = LizardTileMap.Build(world);
        }

        // ---- AI ----

        private void Think(DesktopCollisionWorld world, Vec2? slugcat)
        {
            stateTimer -= SimulationConstants.LogicStepSeconds;
            if (jawCooldown > 0) jawCooldown--;
            if (behaviorTimer > 0) behaviorTimer--;
            if (climbGiveUp > 0) climbGiveUp--;

            double jawTarget = 0.0;
            bool seesPrey = slugcat.HasValue && CanSee(slugcat.Value);
            if (slugcat.HasValue)
            {
                if (seesPrey)
                {
                    if (lostSightTicks > 45) preySpottedTicks = 30;   // re-spotted after a gap
                    lostSightTicks = 0;
                    lastKnownPrey = slugcat.Value;
                }
                else lostSightTicks++;
            }
            if (preySpottedTicks > 0) preySpottedTicks--;

            bool hunting = slugcat.HasValue && (seesPrey || lostSightTicks < 120);
            if (hunting)
            {
                destination = seesPrey ? slugcat.Value : lastKnownPrey;
                hasDestination = true;
                LookTarget = Vec2.Lerp(LookTarget, destination, seesPrey ? 0.25 : 0.05);
                jawTarget = preySpottedTicks > 0 ? 1.0 : JawForDistance(slugcat.Value);
            }
            else
            {
                hasDestination = ChooseDestination();
                Vec2 look = hasDestination ? destination : Head + new Vec2(Direction * 80, 0);
                LookTarget = Vec2.Lerp(LookTarget, look, 0.05);
                if (Mode == State.Idle && random.NextDouble() < 0.004) jawTarget = 1.0; // occasional yawn
            }
            JawOpen += (jawTarget - JawOpen) * 0.3;

            // A wall climber that is beside a wall grabs it, even while falling past it; the
            // game's climbers catch a wall on the way down rather than dropping to the floor.
            // While already climbing, the climb handler decides whether to continue, climb over,
            // or give up, so do not fall through to the walking logic here.
            if (Mode == State.Climb) return;
            if (TryStartClimb(world)) { Mode = State.Climb; return; }

            if (Mode == State.Fall) return;

            Mode = State.Walk;
            if (hasDestination)
            {
                double dx = NextTargetX() - Head.X;
                if (Math.Abs(dx) < 3.0)
                {
                    if (behaviorTimer <= 0) { Mode = State.Idle; behaviorTimer = 30 + random.Next(90); }
                }
                else Direction = dx >= 0 ? 1 : -1;
            }
        }

        // Jaw openness eases from shut far away to fully open at bite range, like the game.
        private double JawForDistance(Vec2 prey)
        {
            double distance = Vec2.Distance(Head, prey);
            if (distance < Breed.BiteReach && jawCooldown <= 0)
            {
                if (JawOpen > 0.9) jawCooldown = Breed.BiteDelay;
                return 1.0;
            }
            return MathUtil.InverseLerp(400.0, 90.0 + Breed.BiteForward, distance);
        }

        private bool CanSee(Vec2 prey)
        {
            Vec2 to = prey - Head;
            double distance = to.Length;
            if (distance > Breed.SightRange) return false;
            if (distance < 1.0) return true;
            double cosine = Vec2.Dot(to / distance, Forward);
            if (cosine <= Breed.PeripheralSightCosine) return false;
            return cosine >= Breed.PerfectSightCosine || distance <= Breed.SightRange * 0.5;
        }

        private Vec2 Forward => Direction >= 0 ? new Vec2(1, 0) : new Vec2(-1, 0);

        private bool ChooseDestination()
        {
            if (behaviorTimer > 0) return hasDestination;
            if (random.NextDouble() >= 0.35) { behaviorTimer = 120 + random.Next(360); return false; }
            if (tileMap == null) return false;
            for (int attempt = 0; attempt < 12; attempt++)
            {
                int ix = random.Next(tileMap.Width);
                int iy = random.Next(tileMap.Height);
                if (tileMap.KindAt(ix, iy) != LizardTileMap.Kind.Floor) continue;
                Vec2 candidate = tileMap.CentreOf(ix, iy);
                if (Vec2.Distance(Head, candidate) < 200) continue;
                if (!tileMap.TryFindPath(Head, candidate, Breed.ClimbsWalls, waypoints)) continue;
                destination = candidate;
                behaviorTimer = 200 + random.Next(200);
                return true;
            }
            behaviorTimer = 120 + random.Next(360);
            return false;
        }

        // The X the lizard should steer toward now: the next path waypoint, or the destination.
        private double NextTargetX()
        {
            return NextTargetX(out _);
        }

        private double NextTargetX(out bool targetBelow)
        {
            targetBelow = false;
            if (tileMap != null && hasDestination && Vec2.Distance(Head, destination) > 30.0)
            {
                // Recompute the path when the destination has moved far enough that the cached
                // path no longer leads to it (the slugcat moves while it is being chased).
                bool destinationMoved = !hasPathDestination || Vec2.Distance(destination, lastPathDestination) > 30.0;
                if (waypoints.Count == 0 || destinationMoved)
                {
                    waypoints.Clear();
                    lastPathDestination = destination;
                    hasPathDestination = true;
                    if (!tileMap.TryFindPath(Head, destination, Breed.ClimbsWalls, waypoints))
                        waypoints.Add(destination);
                }

                // Skip any leading waypoints we have already reached (the first tile is usually the
                // floor cell we are standing on) so the lizard looks at the next real step.
                while (waypoints.Count > 1 && Vec2.Distance(Head, waypoints[0]) < 14.0)
                    waypoints.RemoveAt(0);

                if (waypoints.Count > 0)
                {
                    Vec2 wp = waypoints[0];
                    targetBelow = wp.Y > Head.Y + 20.0;
                    return wp.X;
                }
            }
            return destination.X;
        }

        // ---- locomotion ----

        private void Walk(DesktopCollisionWorld world)
        {
            double speed = Breed.WalkSpeed;
            Vec2 head = Points[0];
            double targetX;
            bool targetBelow;
            if (hasDestination) targetX = NextTargetX(out targetBelow);
            else { targetX = head.X + Direction * speed * 10.0; targetBelow = false; }
            double nextX = head.X + Direction * speed;

            // Never walk into a wall; climbers reach for it instead, others turn around.
            double wallX;
            long wallId;
            if (world.TryGetWall(head.X, head.Y - Radii[0], Direction, speed + Radii[0] + 4, out wallX, out wallId))
            {
                if (Breed.ClimbsWalls) { Mode = State.Climb; return; }
                TurnAround();
                return;
            }

            double floorTop = FloorUnder(head);
            DesktopSurface ahead = FindFloor(world, nextX, floorTop - 6, 12);
            if (ahead == null)
            {
                // Ledge: drop when the path wants us below or beyond it, otherwise turn back.
                bool wantDrop = hasDestination && (targetBelow ||
                    (Math.Abs(targetX - head.X) > 8.0 && (targetX - head.X) * Direction > 0));
                if (wantDrop || random.NextDouble() < 0.25) { StartFall(new Vec2(Direction * speed * 1.5, -2)); return; }
                TurnAround();
                return;
            }
            SetFloor(ahead);
            walkPhase += speed * 2.0;
            double bob = Math.Sin(walkPhase) * 0.6;
            Points[0] = new Vec2(nextX, ahead.Top - Radii[0] - LegLength * StanceHeight + bob);
        }

        private void Idle(DesktopCollisionWorld world)
        {
            DesktopSurface under = FindFloor(world, Points[0].X, Points[0].Y - 4, LegLength + 20);
            if (under == null) { StartFall(Vec2.Zero); return; }
            SetFloor(under);
            walkPhase += 0.05;
            Vec2 rest = new Vec2(Points[0].X, under.Top - Radii[0] - LegLength * 0.4 + Math.Sin(walkPhase) * 0.5);
            Vec2 look = LookTarget - Points[0];
            if (look.Length > 1) rest += look / look.Length * 1.5;
            Points[0] = Vec2.Lerp(Points[0], rest, 0.2);
        }

        private void Climb(DesktopCollisionWorld world)
        {
            // Find the wall we are gripping. Remember which side of it we sit on; the body hugs
            // that face and climbs over its top.
            double wallX;
            long wallId;
            DesktopSurfaceKind wallKind;
            bool found = world.TryGetWall(climbFaceX + climbOutward * 2.0, Head.Y, -climbOutward, 48.0,
                out wallX, out wallId, out wallKind);
            if (!found)
                found = world.TryGetWall(Head.X, Head.Y, 1, 48.0, out wallX, out wallId, out wallKind);
            if (!found)
                found = world.TryGetWall(Head.X, Head.Y, -1, 48.0, out wallX, out wallId, out wallKind);
            if (!found)
            {
                // Lost the wall: fall back to gravity.
                Mode = State.Fall;
                return;
            }

            climbFaceX = wallX;
            climbOutward = Head.X >= wallX ? 1 : -1;

            GetWallExtent(world, wallId, wallKind, out double wallTop, out double wallBottom);

            // Reached the top: climb over onto whatever surface is there. The head cannot rise all
            // the way to the wall top (the body below it is a radius+stance tall), so treat "within
            // a body's standing offset of the top" as arrival. Only then, so a stall elsewhere does
            // not teleport the head up.
            double topReach = wallTop + Radii[0] + LegLength * StanceHeight;
            if (Head.Y <= topReach)
            {
                if (TryClimbOver(world, wallId, wallKind, wallTop)) return;
                GiveUpClimb(wallId, wallKind);
                return;
            }

            // Reached the bottom of the wall: stop clinging and hand off to the floor under the
            // feet if there is one, otherwise drop.
            if (Head.Y >= wallBottom - Radii[0] - 2.0)
            {
                ReleaseAtBottom(world, wallId, wallKind);
                return;
            }

            // Move along the wall toward the target height, staying pinned to its face.
            double dy = destination.Y - Head.Y;
            double vy = Math.Abs(dy) < 8.0 ? 0.0 : Math.Sign(dy) * ClimbSpeed;
            double gripX = wallX + climbOutward * Radii[0];
            Points[0] = Vec2.Lerp(Points[0], new Vec2(gripX, Head.Y + vy), 0.35);

            // Stall guard: progress is measured as getting closer to the target height, so climbing
            // down toward a lowering target is progress, not a stall. If the head cannot improve for
            // a while, the climb is going nowhere: step off and fall rather than snapping upward.
            double dist = Math.Abs(destination.Y - Head.Y);
            if (dist < climbBestDist - 0.5) { climbBestDist = dist; climbStallTicks = 0; }
            else climbStallTicks++;
            if (climbStallTicks > 75)
                GiveUpClimb(wallId, wallKind);
        }

        // The horizontal span (top..bottom) of a wall surface, in simulation units.
        private static void GetWallExtent(DesktopCollisionWorld world, long id,
            DesktopSurfaceKind kind, out double top, out double bottom)
        {
            top = double.MaxValue;
            bottom = double.MinValue;
            IList<DesktopSurface> surfaces = world.Surfaces;
            for (int i = 0; i < surfaces.Count; i++)
            {
                DesktopSurface s = surfaces[i];
                if (s.Id != id || s.Kind != kind) continue;
                top = Math.Min(top, s.Top);
                bottom = Math.Max(bottom, s.Bottom);
            }
            if (top == double.MaxValue) { top = 0; bottom = 0; }
        }

        // Climb over the top of the wall onto the surface there. Returns false when there is no
        // walkable surface at the top on our side, so the caller can give up the climb.
        private bool TryClimbOver(DesktopCollisionWorld world, long wallId,
            DesktopSurfaceKind wallKind, double wallTop)
        {
            // The window/top surface sits at the wall's top; find the floor just at/above it on
            // the side we are climbing toward.
            double probeX = climbFaceX + climbOutward * (Radii[0] + 4.0);
            DesktopSurface top = FindTopSurface(world, probeX, wallTop);
            if (top == null)
            {
                // Try the other side; a climber reaching the top can flop either way.
                probeX = climbFaceX - climbOutward * (Radii[0] + 4.0);
                top = FindTopSurface(world, probeX, wallTop);
            }
            if (top == null) return false;

            SetFloor(top);
            Points[0] = new Vec2(
                MathUtil.Clamp(probeX, top.Left + Radii[0], top.Right - Radii[0]),
                top.Top - Radii[0] - LegLength * StanceHeight);
            Mode = State.Walk;
            waypoints.Clear();
            hasPathDestination = false;
            return true;
        }

        // Highest horizontal surface whose top sits within a small band of the wall top and that
        // spans x (so climbing over lands on the surface just past the wall).
        private static DesktopSurface FindTopSurface(DesktopCollisionWorld world, double x, double wallTop)
        {
            DesktopSurface best = null;
            IList<DesktopSurface> surfaces = world.Surfaces;
            for (int i = 0; i < surfaces.Count; i++)
            {
                DesktopSurface s = surfaces[i];
                if (!s.IsHorizontal) continue;
                if (Math.Abs(s.Top - wallTop) > 6.0) continue;   // must be the wall's top
                if (x < s.Left - 6.0 || x > s.Right + 6.0) continue;
                if (best == null || s.Top < best.Top) best = s;
            }
            return best;
        }

        // Reached the foot of the wall: if there is a floor under the feet, step onto it; otherwise
        // let go and fall.
        private void ReleaseAtBottom(DesktopCollisionWorld world, long wallId, DesktopSurfaceKind wallKind)
        {
            DesktopSurface ground = FindFloor(world, Head.X, Head.Y, LegLength + Radii[0] + 8.0);
            if (ground != null)
            {
                SetFloor(ground);
                Points[0] = new Vec2(Head.X, ground.Top - Radii[0] - LegLength * StanceHeight);
                Mode = State.Walk;
                return;
            }
            GiveUpClimb(wallId, wallKind);
        }

        // We climbed a wall that leads nowhere (no surface over its top): back off it and stop
        // trying this particular wall for a while so the lizard cannot loop.
        private void GiveUpClimb(long wallId, DesktopSurfaceKind wallKind)
        {
            unproductiveWallId = wallId;
            unproductiveWallKind = wallKind;
            climbGiveUp = 240;
            // Step away from the wall so the body is not left hugging it.
            double away = climbOutward * (Radii[0] + LegLength);
            Points[0] = new Vec2(climbFaceX + away, Head.Y);
            Mode = State.Fall;
            floor = null;
            velocity = new Vec2(climbOutward * 1.5, 1.0);
            waypoints.Clear();
        }

        private bool TryStartClimb(DesktopCollisionWorld world)
        {
            if (!Breed.ClimbsWalls || tileMap == null) return false;
            if (climbGiveUp > 0) return false;
            if (Mode == State.Climb) return true;
            bool onClimb = tileMap.NearClimb(Center, 2) || tileMap.NearClimb(Head, 2);
            if (!onClimb) return false;
            if (!hasDestination) return false;

            // Only climb when the target is above us and the wall we are beside actually leads
            // toward it: the wall must top out at or above the target's height (or below the
            // target but on the target's side), so climbing makes progress instead of looping.
            if (destination.Y >= Head.Y - 12.0) return false;

            double wallX;
            long wallId;
            DesktopSurfaceKind wallKind;
            if (!world.TryGetWall(Head.X, Head.Y, 1, 48.0, out wallX, out wallId, out wallKind) &&
                !world.TryGetWall(Head.X, Head.Y, -1, 48.0, out wallX, out wallId, out wallKind))
                return false;

            // Do not retry a wall we just found leads nowhere.
            if (wallId == unproductiveWallId && wallKind == unproductiveWallKind) return false;

            GetWallExtent(world, wallId, wallKind, out double wallTop, out _);
            int outward = Head.X >= wallX ? 1 : -1;

            // There must be wall left above the head to climb; otherwise it is already topped out
            // and climbing would go nowhere.
            if (wallTop >= Head.Y - 4.0) return false;

            // Climb only when this wall leads toward the target: the target is on the far side of
            // the wall (so we climb over it) or the wall tops out at/above the target height (so we
            // climb up to it). Otherwise climbing would stall against a wall that leads nowhere.
            bool targetBeyondWall = (destination.X - wallX) * outward < -Radii[0];
            bool wallReachesTarget = wallTop <= destination.Y + LegLength;
            if (!targetBeyondWall && !wallReachesTarget) return false;

            climbFaceX = wallX;
            climbOutward = outward;
            climbBestDist = Math.Abs(destination.Y - Head.Y);
            climbStallTicks = 0;
            return true;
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
            waypoints.Clear();
        }

        private void TurnAround()
        {
            Direction = -Direction;
            Mode = State.Walk;
            stateTimer = 0.3;
        }

        // ---- body chain ----

        // The spine is held level at standing height; the tail leaves the hips at that height and
        // only reaches the floor towards its tip.
        private static double TailLift(int i)
            => i < SpineCount ? 1.0 : Math.Max(0.0, 1.0 - (i - SpineCount + 1) / 6.0);

        private void FollowChain(DesktopCollisionWorld world)
        {
            bool climbing = Mode == State.Climb;
            for (int i = 1; i < PointCount; i++)
            {
                Vec2 p = Points[i];
                bool tail = i >= SpineCount;
                if (climbing)
                {
                    // Lie flat against the wall, head up: stack the spine straight down the face
                    // on the outward side, and let the tail hang below the last spine point.
                    double faceX = climbFaceX + climbOutward * Radii[i];
                    double down = segmentLength[i];
                    Vec2 straight = new Vec2(faceX, Points[i - 1].Y + down);
                    p = Vec2.Lerp(p, straight, i == SpineCount ? 0.6 : 0.45);
                }
                else if (!tail)
                {
                    // Spine: level, resting at standing height on the surface below.
                    p += new Vec2(0, Mode == State.Fall ? 0.4 : 0.3);
                    Vec2 back = i >= 2 ? Points[i - 1] - Points[i - 2] : new Vec2(-Direction, 0);
                    if (back.Length > 0.0001)
                    {
                        Vec2 ahead = back / back.Length;
                        Vec2 straight = Points[i - 1] + ahead * segmentLength[i];
                        Vec2 current = p - Points[i - 1];
                        double cos = current.Length > 0.0001 ? (current.X * ahead.X + current.Y * ahead.Y) / current.Length : 1.0;
                        double pull = (i == 1 ? 0.35 : 0.2) + 0.6 * Math.Max(0.0, -cos);
                        p = Vec2.Lerp(p, straight, pull);
                    }
                }
                else
                {
                    // Tail: continue the spine axis (torso -> hips) and droop under gravity. The
                    // axis is stable even when the lizard jitters its facing near a target, so
                    // the tail cannot double back under the body.
                    p += new Vec2(0, Mode == State.Fall ? 0.6 : 1.4);
                    Vec2 axis = Points[SpineCount - 1] - Points[SpineCount - 2];
                    Vec2 behind = axis.LengthSquared > 0.0001 ? axis.Normalized : new Vec2(-Direction, 0);
                    Vec2 straight = Points[i - 1] + behind * segmentLength[i];
                    p = Vec2.Lerp(p, straight, i == SpineCount ? 0.5 : 0.3);
                }
                Vec2 toParent = Points[i - 1] - p;
                double length = toParent.Length;
                if (length > 0.0001) p = Points[i - 1] - toParent / length * segmentLength[i];
                if (Mode != State.Fall && !climbing)
                {
                    double top = FloorTopNear(world, p, i);
                    if (tail)
                    {
                        // The tail may reach the floor but never sink through it.
                        double floorRest = top - Radii[i];
                        if (p.Y > floorRest) p = new Vec2(p.X, floorRest);
                    }
                    else
                    {
                        double rest = top - Radii[i] - LegLength * StanceHeight;
                        p = new Vec2(p.X, p.Y > rest ? rest : p.Y + (rest - p.Y) * 0.35);
                    }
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
                if (Mode == State.Climb)
                {
                    // Grip the wall face: feet plant on the surface line, one leg-length above and
                    // below each shoulder/hip, so the leg sprites extend along the wall rather than
                    // folding against the body.
                    double footX = climbFaceX + climbOutward * (Radii[f.Anchor] * 0.4);
                    double gripSpan = LegLength * 0.5;
                    double above = f.Near ? -gripSpan : gripSpan;   // near leg grips up, far leg down
                    Vec2 grip = new Vec2(footX, shoulder.Y + above);
                    f.Position = Vec2.Lerp(f.Position, grip, 0.4);
                    f.StepProgress = 1.0;
                    continue;
                }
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
                    f.StepProgress = Math.Min(1.0, f.StepProgress + 0.2 * Math.Max(1.0, Breed.LimbSpeed * 0.3));
                    double t = f.StepProgress;
                    Vec2 p = Vec2.Lerp(f.StepFrom, f.StepTo, t);
                    f.Position = p - new Vec2(0, Math.Sin(t * Math.PI) * (3.0 + 5.0 * Breed.FootLift) * SizeScale);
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
            double pad = 26 * SizeScale;
            Vec2 a = DesktopWorldTransform.ToDesktop(new Vec2(minX - pad, minY - pad));
            Vec2 b = DesktopWorldTransform.ToDesktop(new Vec2(maxX + pad, maxY + pad));
            return RectangleF.FromLTRB((float)a.X, (float)a.Y, (float)b.X, (float)b.Y);
        }
    }
}
