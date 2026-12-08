using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using RainWorldDesktopPet.Core;
using RainWorldDesktopPet.RainWorld;

namespace SlugcatLinux.Creatures
{
    /// <summary>
    /// Draws a <see cref="Lizard"/> with the game's own sprites from the user's install
    /// (LizardHead/Jaw/UpperTeeth/Eyes, LizardArm), plus a filled tube for the body and tail.
    /// Everything is drawn in desktop pixels relative to <c>origin</c> (the output's top-left),
    /// like the slugcat.
    /// </summary>
    internal sealed class LizardRenderer : IDisposable
    {
        private const int ArmFramesPerSet = 9;  // LizardArm_01..09: folded .. straight
        private readonly RainWorldAtlasSet atlas;
        private readonly Dictionary<int, ImageAttributes> tints = new Dictionary<int, ImageAttributes>();
        private readonly PointF[] destination = new PointF[3];

        internal LizardRenderer(RainWorldAtlasSet atlas)
        {
            this.atlas = atlas;
        }

        internal void Render(System.Drawing.Graphics g, Lizard lizard, Point origin)
        {
            double alpha = lizard.Alpha;
            double scale = SimulationConstants.DesktopWorldScale * lizard.SizeScale;
            int dir = lizard.Direction;
            Color body = lizard.Breed.Body;
            Color farBody = Shade(body, 0.55);
            Color nearLeg = Shade(body, 0.8);

            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;

            // Legs on the far side go behind the body.
            foreach (Lizard.Foot f in lizard.Feet)
                if (!f.Near) DrawLeg(g, lizard, f, origin, alpha, scale, farBody);

            DrawBody(g, lizard, origin, alpha, body);

            foreach (Lizard.Foot f in lizard.Feet)
                if (f.Near) DrawLeg(g, lizard, f, origin, alpha, scale, nearLeg);

            // Face the way the neck actually points; mid-turn that lags the walking direction.
            double neckDx = PointAt(lizard, 0, origin, alpha).X - PointAt(lizard, 1, origin, alpha).X;
            int facing = Math.Abs(neckDx) > 1.0 ? Math.Sign(neckDx) : dir;
            DrawHead(g, lizard, origin, alpha, scale, facing);
        }

        private Vec2 ToLocal(Vec2 simulation, Point origin)
        {
            Vec2 d = DesktopWorldTransform.ToDesktop(simulation);
            return new Vec2(d.X - origin.X, d.Y - origin.Y);
        }

        private Vec2 PointAt(Lizard lizard, int i, Point origin, double alpha)
            => ToLocal(lizard.PointAt(i, alpha), origin);

        // Smooth tube through neck..tail tip, radius from the chain, rounded at the tail tip.
        private void DrawBody(System.Drawing.Graphics g, Lizard lizard, Point origin, double alpha, Color color)
        {
            const int subdivisions = 4;
            int count = Lizard.PointCount;
            List<Vec2> centre = new List<Vec2>();
            List<double> radius = new List<double>();
            for (int i = 0; i < count - 1; i++)
            {
                Vec2 p0 = PointAt(lizard, Math.Max(0, i - 1), origin, alpha);
                Vec2 p1 = PointAt(lizard, i, origin, alpha);
                Vec2 p2 = PointAt(lizard, i + 1, origin, alpha);
                Vec2 p3 = PointAt(lizard, Math.Min(count - 1, i + 2), origin, alpha);
                for (int s = 0; s < subdivisions; s++)
                {
                    double t = s / (double)subdivisions;
                    centre.Add(CatmullRom(p0, p1, p2, p3, t));
                    radius.Add(DesktopWorldTransform.ToDesktopLength(
                        lizard.Radii[i] * (1 - t) + lizard.Radii[i + 1] * t));
                }
            }
            centre.Add(PointAt(lizard, count - 1, origin, alpha));
            radius.Add(DesktopWorldTransform.ToDesktopLength(lizard.Radii[count - 1]));

            int n = centre.Count;
            PointF[] outline = new PointF[n * 2];
            for (int i = 0; i < n; i++)
            {
                Vec2 tangent = centre[Math.Min(n - 1, i + 1)] - centre[Math.Max(0, i - 1)];
                double length = tangent.Length;
                Vec2 normal = length > 0.0001 ? new Vec2(-tangent.Y / length, tangent.X / length) : new Vec2(0, 1);
                Vec2 left = centre[i] + normal * radius[i];
                Vec2 right = centre[i] - normal * radius[i];
                outline[i] = new PointF((float)left.X, (float)left.Y);
                outline[n * 2 - 1 - i] = new PointF((float)right.X, (float)right.Y);
            }
            using (SolidBrush brush = new SolidBrush(color))
            {
                g.FillPolygon(brush, outline, FillMode.Winding);
                // Round the neck end so the head sprite sits on a smooth joint.
                Vec2 neck = centre[0];
                float r = (float)radius[0];
                g.FillEllipse(brush, (float)neck.X - r, (float)neck.Y - r, r * 2, r * 2);
            }
        }

        // LizardArm_01..09 share a 100x50 canvas: the shoulder is at the centre and the leg reaches
        // towards -x, further in each frame (01 folded .. 09 straight). Pick the frame whose reach
        // matches the shoulder-to-foot distance, rotate the reach onto that line, and stretch only
        // a little to land exactly on the foot.
        private void DrawLeg(System.Drawing.Graphics g, Lizard lizard, Lizard.Foot foot, Point origin, double alpha,
            double scale, Color tint)
        {
            Vec2 shoulder = PointAt(lizard, foot.Anchor, origin, alpha);
            Vec2 hand = ToLocal(lizard.FootAt(FeetIndex(lizard, foot), alpha), origin);
            Vec2 span = hand - shoulder;
            double distance = span.Length;
            if (distance < 0.5) return;
            AtlasSprite best = null;
            double bestReach = 0, bestError = double.MaxValue;
            for (int frame = 1; frame <= ArmFramesPerSet; frame++)
            {
                AtlasSprite candidate;
                if (!atlas.TryGet("LizardArm_" + frame.ToString("00"), out candidate)) continue;
                double reach = (candidate.Element.SourceSize.Width * 0.5 - candidate.Element.SpriteSource.X) * scale;
                double error = Math.Abs(reach - distance);
                if (error < bestError) { best = candidate; bestReach = reach; bestError = error; }
            }
            if (best == null || bestReach <= 0) return;
            double angle = Math.Atan2(span.Y, span.X) * 180.0 / Math.PI + 180.0;
            double stretch = MathUtil.Clamp(distance / bestReach, 0.75, 1.4);
            // The joint bends towards the facing direction.
            double bend = lizard.Direction > 0 ? 1 : -1;
            DrawElement(g, best, shoulder, angle, scale * stretch, scale * bend, 0.5, 0.5, tint);
        }

        private static int FeetIndex(Lizard lizard, Lizard.Foot foot)
        {
            for (int i = 0; i < lizard.Feet.Length; i++)
                if (ReferenceEquals(lizard.Feet[i], foot)) return i;
            return 0;
        }

        private void DrawHead(System.Drawing.Graphics g, Lizard lizard, Point origin, double alpha, double scale, int dir)
        {
            Vec2 head = PointAt(lizard, 0, origin, alpha);
            Vec2 neck = PointAt(lizard, 1, origin, alpha);
            Vec2 look = ToLocal(lizard.LookTarget, origin) - head;
            Vec2 along = head - neck;
            if (along.Length < 0.001) along = new Vec2(dir, 0);
            along /= along.Length;
            bool climbing = lizard.Mode == Lizard.State.Climb;
            if (!climbing)
            {
                // Only aim at things in front; something behind is handled by turning around.
                if (look.Length > 0.001 && look.X * dir > 0) along = along * 0.75 + look / look.Length * 0.25;
                // Keep the head roughly level: a lizard on the ground tilts its head a little toward
                // what it looks at, it does not point it at the sky.
                const double maxPitch = 25.0 * Math.PI / 180.0;
                double pitch = MathUtil.Clamp(Math.Atan2(along.Y, Math.Abs(along.X)), -maxPitch, maxPitch);
                along = new Vec2(dir * Math.Cos(pitch), Math.Sin(pitch));
            }
            // Climbing: the spine runs up the wall, so the head points up the way it climbs.
            double heading = Math.Atan2(along.X, -along.Y) * 180.0 / Math.PI; // sprites point up: the rounded top is the snout
            double jaw = lizard.PreviousJawOpen + (lizard.JawOpen - lizard.PreviousJawOpen) * alpha;
            int type = lizard.Breed.HeadGraphic;
            // Mirror the profile so the jaw stays below the head whichever way the lizard faces.
            double flip = dir > 0 ? -1 : 1;

            // Turn frame: 0 = profile .. 3 = seen from above. Walking on floors it stays in profile.
            int turn = 0;
            Color headColor = lizard.Breed.Head;
            Color jawColor = Shade(headColor, 0.8);
            Color eyeColor = Color.FromArgb(255, 12, 12, 14);

            AtlasSprite sprite;
            // The lower jaw hinges near the back of the head (sprite y 0.3 from the bottom) and
            // swings its tip down, instead of pivoting around the middle of the head.
            const double hingeAnchorY = 0.3;
            if (atlas.TryGet("LizardJaw" + turn + "." + Math.Min(2, type % 3), out sprite))
            {
                Vec2 hinge = head - along * ((0.5 - hingeAnchorY) * sprite.Element.SourceSize.Height * scale);
                DrawElement(g, sprite, hinge, heading + dir * jaw * 24.0  /* tip turns down: clockwise when facing right */, scale * flip, scale, 0.5, hingeAnchorY, jawColor);
            }
            if (jaw > 0.2 && atlas.TryGet("LizardUpperTeeth" + turn + "." + Math.Min(2, type % 3), out sprite))
                DrawElement(g, sprite, head, heading, scale * flip, scale, 0.5, 0.5, Color.White);
            if (atlas.TryGet("LizardHead" + turn + "." + type, out sprite))
                DrawElement(g, sprite, head, heading, scale * flip, scale, 0.5, 0.5, headColor);
            if (atlas.TryGet("LizardEyes" + turn + "." + (type % 4), out sprite))
                DrawElement(g, sprite, head, heading, scale * flip, scale, 0.5, 0.5, eyeColor);
        }

        private void DrawElement(System.Drawing.Graphics g, AtlasSprite sprite, Vec2 position, double angle,
            double scaleX, double scaleY, double anchorX, double anchorY, Color tint)
        {
            if (Math.Abs(scaleX) < 1e-6 || Math.Abs(scaleY) < 1e-6) return;
            AtlasElement element = sprite.Element;
            GraphicsState state = g.Save();
            try
            {
                g.TranslateTransform((float)position.X, (float)position.Y);
                g.RotateTransform((float)angle);
                g.ScaleTransform((float)scaleX, (float)scaleY);
                RectangleF local = element.GetLocalRectangle(anchorX, anchorY);
                destination[0] = new PointF(local.Left, local.Top);
                destination[1] = new PointF(local.Right, local.Top);
                destination[2] = new PointF(local.Left, local.Bottom);
                g.DrawImage(sprite.Atlas.Image, destination,
                    new RectangleF(element.Frame.X, element.Frame.Y, element.Frame.Width, element.Frame.Height),
                    GraphicsUnit.Pixel, Tint(tint), null, 0);
            }
            finally
            {
                g.Restore(state);
            }
        }

        // White atlas sprites multiplied by a colour, like Futile's sprite colour.
        private ImageAttributes Tint(Color color)
        {
            ImageAttributes attributes;
            if (tints.TryGetValue(color.ToArgb(), out attributes)) return attributes;
            ColorMatrix matrix = new ColorMatrix(new[]
            {
                new float[] { color.R / 255f, 0, 0, 0, 0 },
                new float[] { 0, color.G / 255f, 0, 0, 0 },
                new float[] { 0, 0, color.B / 255f, 0, 0 },
                new float[] { 0, 0, 0, color.A / 255f, 0 },
                new float[] { 0, 0, 0, 0, 1 }
            });
            attributes = new ImageAttributes();
            attributes.SetColorMatrix(matrix, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
            tints[color.ToArgb()] = attributes;
            return attributes;
        }

        private static Color Shade(Color c, double f)
            => Color.FromArgb(c.A, (int)(c.R * f), (int)(c.G * f), (int)(c.B * f));

        private static Vec2 CatmullRom(Vec2 p0, Vec2 p1, Vec2 p2, Vec2 p3, double t)
        {
            double t2 = t * t, t3 = t2 * t;
            return 0.5 * ((2 * p1) + (-1 * p0 + p2) * t + (2 * p0 - 5 * p1 + 4 * p2 - p3) * t2 + (-1 * p0 + 3 * p1 - 3 * p2 + p3) * t3);
        }

        public void Dispose()
        {
            foreach (ImageAttributes a in tints.Values) a.Dispose();
            tints.Clear();
        }
    }
}
