using System;
using System.Collections.Generic;

namespace SlugcatLinux.Terrain
{
    /// <summary>A straight edge found inside a window image, in image pixels.</summary>
    internal struct EdgeLine
    {
        internal bool Horizontal;
        internal int Position;   // y for horizontal lines, x for vertical ones (first pixel past the edge)
        internal int Start;      // inclusive
        internal int End;        // exclusive

        internal int Length { get { return End - Start; } }

        public override string ToString()
            => (Horizontal ? "H y=" : "V x=") + Position + " [" + Start + ".." + End + ")";
    }

    /// <summary>
    /// Finds long, straight horizontal and vertical edges between two flat regions of an image:
    /// toolbar bottoms, panel borders, table rules. Text, icons and photos are full of edges too,
    /// so a candidate must be long, nearly unbroken, and have untextured pixels on both sides.
    /// </summary>
    internal sealed class EdgeDetector
    {
        internal int Contrast = 18;          // minimum luma step across the edge (0..255)
        internal int MinLength = 120;        // pixels
        internal double MinLengthFraction = 0.18; // of the image width (height for vertical)
        internal int MaxGap = 2;             // pixels of weak contrast tolerated inside a run
        internal int Margin = 8;             // ignore edges this close to the image border
        internal double MaxTexture = 0.06;   // fraction of busy pixels allowed along either side
        internal int TextureStep = 10;       // luma step that counts as "busy" along a side
        internal int MergeDistance = 3;      // parallel lines this close are one feature
        // A floor needs room to stand: this many pixels above a horizontal edge must be flat too.
        // Rejects text underlines, whose letters sit just above the line.
        internal int ClearanceAbove = 8;

        private byte[] luma = new byte[0];

        internal List<EdgeLine> Detect(byte[] bgra, int width, int height, int stride)
        {
            if (luma.Length < width * height) luma = new byte[width * height];
            for (int y = 0; y < height; y++)
            {
                int row = y * stride, o = y * width;
                for (int x = 0; x < width; x++)
                {
                    int p = row + x * 4;
                    // BT.601 luma, integer.
                    luma[o + x] = (byte)((bgra[p + 2] * 77 + bgra[p + 1] * 150 + bgra[p] * 29) >> 8);
                }
            }
            List<EdgeLine> lines = new List<EdgeLine>();
            Scan(width, height, true, lines);
            Scan(width, height, false, lines);
            return Merge(lines);
        }

        // Horizontal: compare row y-1 with row y along x. Vertical: column x-1 with column x along y.
        private void Scan(int width, int height, bool horizontal, List<EdgeLine> lines)
        {
            int along = horizontal ? width : height;
            int across = horizontal ? height : width;
            int minLength = Math.Max(MinLength, (int)(along * MinLengthFraction));
            for (int c = Margin; c < across - Margin; c++)
            {
                int runStart = -1, lastStrong = -1;
                for (int a = Margin; a <= along - Margin; a++)
                {
                    bool strong = a < along - Margin && Math.Abs(At(horizontal, width, a, c) - At(horizontal, width, a, c - 1)) >= Contrast;
                    if (strong)
                    {
                        if (runStart < 0) runStart = a;
                        lastStrong = a;
                        continue;
                    }
                    // Close the run after a long enough gap, or at the end of the line.
                    if (runStart >= 0 && (a - lastStrong > MaxGap || a == along - Margin))
                    {
                        int end = lastStrong + 1;
                        if (end - runStart >= minLength && Flat(horizontal, width, c - 2, runStart, end) &&
                            Flat(horizontal, width, c + 1, runStart, end) &&
                            (!horizontal || Clear(width, c, runStart, end)))
                            lines.Add(new EdgeLine { Horizontal = horizontal, Position = c, Start = runStart, End = end });
                        runStart = -1;
                    }
                }
            }
        }

        private int At(bool horizontal, int width, int a, int c)
            => horizontal ? luma[c * width + a] : luma[a * width + c];

        // A side of the edge is flat when few neighbouring pixels along it differ much.
        private bool Flat(bool horizontal, int width, int c, int start, int end)
        {
            int busy = 0;
            for (int a = start + 1; a < end; a++)
                if (Math.Abs(At(horizontal, width, a, c) - At(horizontal, width, a - 1, c)) >= TextureStep) busy++;
            return busy <= (end - start) * MaxTexture;
        }

        private bool Clear(int width, int c, int start, int end)
        {
            for (int k = 3; k <= ClearanceAbove && c - k >= 0; k++)
                if (!Flat(true, width, c - k, start, end)) return false;
            return true;
        }

        // A 1-px rule shows up as two edges (into and out of the line); keep one per feature.
        private List<EdgeLine> Merge(List<EdgeLine> lines)
        {
            lines.Sort((l, r) => l.Horizontal != r.Horizontal ? (l.Horizontal ? -1 : 1)
                : l.Position != r.Position ? l.Position.CompareTo(r.Position) : l.Start.CompareTo(r.Start));
            List<EdgeLine> merged = new List<EdgeLine>();
            foreach (EdgeLine line in lines)
            {
                bool absorbed = false;
                for (int i = merged.Count - 1; i >= 0; i--)
                {
                    EdgeLine m = merged[i];
                    if (m.Horizontal != line.Horizontal || line.Position - m.Position > MergeDistance) break;
                    if (line.Start < m.End && m.Start < line.End)
                    {
                        m.Start = Math.Min(m.Start, line.Start);
                        m.End = Math.Max(m.End, line.End);
                        merged[i] = m;
                        absorbed = true;
                        break;
                    }
                }
                if (!absorbed) merged.Add(line);
            }
            return merged;
        }
    }
}
