using System;
using System.Collections.Generic;
using System.Drawing;
using RainWorldDesktopPet.Core;
using RainWorldDesktopPet.Desktop;
using RainWorldDesktopPet.Physics;

namespace SlugcatLinux.Creatures
{
    /// <summary>
    /// Coarse virtual tile map built from the shared desktop collision world (issue #6).
    /// Horizontal surfaces become walkable floor tiles, vertical surfaces become climbable
    /// tiles; the screen floor and window tops are included. Paths are found with a breadth
    /// first search over those tiles, including drop edges off the end of a platform. The
    /// game paths over a room tile grid; this is the desktop stand-in for it.
    /// </summary>
    internal sealed class LizardTileMap
    {
        internal const double TileSize = 20.0; // simulation units

        internal enum Kind { Air, Floor, Climb }

        private readonly double originX, originY;
        private readonly int width, height;
        private readonly Kind[] tiles;
        private readonly int[] parent;
        private readonly bool[] visited;
        private readonly Queue<int> queue = new Queue<int>();

        private LizardTileMap(double originX, double originY, int width, int height)
        {
            this.originX = originX;
            this.originY = originY;
            this.width = width;
            this.height = height;
            tiles = new Kind[width * height];
            parent = new int[width * height];
            visited = new bool[width * height];
        }

        internal int Width { get { return width; } }
        internal int Height { get { return height; } }

        internal static LizardTileMap Build(DesktopCollisionWorld world)
        {
            Rectangle bounds = world.VirtualBounds;
            double left = DesktopWorldTransform.ToSimulationLength(bounds.Left);
            double top = DesktopWorldTransform.ToSimulationLength(bounds.Top);
            double right = DesktopWorldTransform.ToSimulationLength(bounds.Right);
            double bottom = DesktopWorldTransform.ToSimulationLength(bounds.Bottom);
            if (right <= left || bottom <= top) return null;

            int w = Math.Max(1, (int)Math.Ceiling((right - left) / TileSize));
            int h = Math.Max(1, (int)Math.Ceiling((bottom - top) / TileSize));
            LizardTileMap map = new LizardTileMap(left, top, w, h);

            IList<DesktopSurface> surfaces = world.Surfaces;
            for (int i = 0; i < surfaces.Count; i++)
                if (surfaces[i].IsHorizontal) map.MarkFloor(surfaces[i]);
            for (int i = 0; i < surfaces.Count; i++)
                if (!surfaces[i].IsHorizontal) map.MarkClimb(surfaces[i]);
            return map;
        }

        private void MarkFloor(DesktopSurface surface)
        {
            // A walkable tile is the row just above the surface, so the tile centre sits where a
            // body resting on it stands (never below the top, which would read as the floor under).
            int iy = Iy(surface.Top) - 1;
            if (iy < 0 || iy >= height) return;
            int firstX = Ix(surface.Left);
            int lastX = Ix(surface.Right);
            for (int ix = Math.Max(0, firstX); ix <= Math.Min(width - 1, lastX); ix++)
            {
                double centre = CentreX(ix);
                if (centre < surface.Left || centre > surface.Right) continue;
                int index = iy * width + ix;
                if (tiles[index] == Kind.Air) tiles[index] = Kind.Floor;
            }
        }

        private void MarkClimb(DesktopSurface surface)
        {
            int ix = Ix(surface.WallX);
            if (ix < 0 || ix >= width) return;
            int firstY = Iy(surface.Top);
            int lastY = Iy(surface.Bottom);
            for (int iy = Math.Max(0, firstY); iy <= Math.Min(height - 1, lastY); iy++)
            {
                int index = iy * width + ix;
                if (tiles[index] == Kind.Air) tiles[index] = Kind.Climb;
            }
        }

        private int Ix(double x) { return (int)Math.Floor((x - originX) / TileSize); }
        private int Iy(double y) { return (int)Math.Floor((y - originY) / TileSize); }
        private double CentreX(int ix) { return originX + (ix + 0.5) * TileSize; }
        private double CentreY(int iy) { return originY + (iy + 0.5) * TileSize; }

        internal Kind KindAt(int ix, int iy)
        {
            if (ix < 0 || ix >= width || iy < 0 || iy >= height) return Kind.Air;
            return tiles[iy * width + ix];
        }

        internal bool IsClimb(Vec2 point) { return KindAt(Ix(point.X), Iy(point.Y)) == Kind.Climb; }
        internal bool IsFloor(Vec2 point) { return KindAt(Ix(point.X), Iy(point.Y)) == Kind.Floor; }

        /// <summary>
        /// True when a climb tile is within <paramref name="tiles"/> columns of this point and
        /// overlaps its row. A body pressed against a wall collides a radius away, so it never
        /// sits exactly on the one-pixel wall column; treat that contact as climbing.
        /// </summary>
        internal bool NearClimb(Vec2 point, int tiles)
        {
            int ix = Ix(point.X), iy = Iy(point.Y);
            for (int dx = -tiles; dx <= tiles; dx++)
                if (KindAt(ix + dx, iy) == Kind.Climb) return true;
            return false;
        }

        /// <summary>Centre of tile (ix, iy) in simulation units.</summary>
        internal Vec2 CentreOf(int ix, int iy) { return new Vec2(CentreX(ix), CentreY(iy)); }

        /// <summary>Nearest floor tile centre to <paramref name="point"/> (climb if no floor).</summary>
        internal bool TryNearestFloor(Vec2 point, out Vec2 node)
        {
            if (TryNearest(point, Kind.Floor, out node)) return true;
            return TryNearest(point, Kind.Climb, out node);
        }

        private bool TryNearest(Vec2 point, Kind wanted, out Vec2 node)
        {
            int cx = Ix(point.X), cy = Iy(point.Y);
            for (int ring = 0; ring <= 8; ring++)
            {
                for (int dy = -ring; dy <= ring; dy++)
                {
                    for (int dx = -ring; dx <= ring; dx++)
                    {
                        if (ring > 0 && Math.Abs(dx) != ring && Math.Abs(dy) != ring) continue;
                        int ix = cx + dx, iy = cy + dy;
                        if (KindAt(ix, iy) != wanted) continue;
                        node = new Vec2(CentreX(ix), CentreY(iy));
                        return true;
                    }
                }
            }
            node = point;
            return false;
        }

        /// <summary>
        /// Fill <paramref name="waypoints"/> with tile centres from near <paramref name="from"/>
        /// to near <paramref name="to"/>. Returns false when nothing reachable was found.
        /// </summary>
        internal bool TryFindPath(Vec2 from, Vec2 to, bool canClimb, List<Vec2> waypoints)
        {
            waypoints.Clear();
            if (!TryStartNode(from, out Vec2 startNode)) return false;
            if (!TryNearestFloor(to, out Vec2 goalNode)) return false;
            int start = Iy(startNode.Y) * width + Ix(startNode.X);
            int goal = Iy(goalNode.Y) * width + Ix(goalNode.X);
            if (start == goal) { waypoints.Add(goalNode); return true; }

            Array.Clear(visited, 0, visited.Length);
            queue.Clear();
            queue.Enqueue(start);
            visited[start] = true;
            bool found = false;
            while (queue.Count > 0 && !found)
            {
                int node = queue.Dequeue();
                int ix = node % width, iy = node / width;
                Expand(node, tiles[node], ix, iy, canClimb, goal, ref found);
            }
            if (!found) return false;

            List<int> reversed = new List<int>();
            int current = goal;
            int guard = 0;
            while (current != start && guard++ < parent.Length)
            {
                reversed.Add(current);
                current = parent[current];
            }
            for (int i = reversed.Count - 1; i >= 0; i--)
                waypoints.Add(new Vec2(CentreX(reversed[i] % width), CentreY(reversed[i] / width)));
            return waypoints.Count > 0;
        }

        private bool TryStartNode(Vec2 point, out Vec2 node)
        {
            if (TryNearest(point, Kind.Floor, out node)) return true;
            return TryNearest(point, Kind.Climb, out node);
        }

        private void Expand(int node, Kind kind, int ix, int iy, bool canClimb, int goal, ref bool found)
        {
            if (kind == Kind.Climb)
            {
                if (canClimb)
                {
                    Visit(node, ix, iy - 1, Kind.Climb, goal, ref found);
                    Visit(node, ix, iy + 1, Kind.Climb, goal, ref found);
                    Visit(node, ix, iy - 1, Kind.Floor, goal, ref found);
                }
                Visit(node, ix - 1, iy, Kind.Floor, goal, ref found);
                Visit(node, ix + 1, iy, Kind.Floor, goal, ref found);
                return;
            }

            Visit(node, ix - 1, iy, Kind.Floor, goal, ref found);
            Visit(node, ix + 1, iy, Kind.Floor, goal, ref found);
            if (canClimb)
            {
                Visit(node, ix - 1, iy, Kind.Climb, goal, ref found);
                Visit(node, ix + 1, iy, Kind.Climb, goal, ref found);
                Visit(node, ix, iy - 1, Kind.Climb, goal, ref found);
            }

            // Drop off the end of a platform onto the first floor below.
            if (KindAt(ix - 1, iy) != Kind.Floor || KindAt(ix + 1, iy) != Kind.Floor)
            {
                for (int dy = 1; dy < height - iy; dy++)
                {
                    Kind below = KindAt(ix, iy + dy);
                    if (below == Kind.Floor) { Visit(node, ix, iy + dy, Kind.Floor, goal, ref found); break; }
                    if (below == Kind.Climb) break;
                }
            }
        }

        private void Visit(int from, int ix, int iy, Kind required, int goal, ref bool found)
        {
            if (ix < 0 || ix >= width || iy < 0 || iy >= height) return;
            int index = iy * width + ix;
            if (visited[index] || tiles[index] != required) return;
            visited[index] = true;
            parent[index] = from;
            queue.Enqueue(index);
            if (index == goal) found = true;
        }
    }
}
