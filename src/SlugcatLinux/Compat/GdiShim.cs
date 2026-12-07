// GDI+ subset over SkiaSharp (Linux port, issue #1).
//
// On .NET 10 the System.Drawing.Common types (Bitmap, Graphics, Pen, ...) are Windows-only. The
// shared renderer sources use a small, well-defined subset of them; this file re-implements exactly
// that subset on SkiaSharp under the original namespaces, so those sources compile unchanged.
// Color, Point(F), Rectangle(F) and Size(F) are the real cross-platform BCL types.
//
// Pixel storage is always premultiplied BGRA8888 (GDI's Format32bppPArgb, Skia's native order on
// little-endian). Format32bppArgb lock requests get an unpremultiplied copy.

using System.Collections.Generic;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace System.Drawing
{
    public enum GraphicsUnit { World, Display, Pixel, Point, Inch, Document, Millimeter }

    [Flags]
    public enum FontStyle { Regular = 0, Bold = 1, Italic = 2, Underline = 4, Strikeout = 8 }

    public abstract class Image : IDisposable
    {
        internal SKBitmap Pixels;

        public int Width => Pixels.Width;
        public int Height => Pixels.Height;
        public Size Size => new Size(Width, Height);
        public PixelFormat PixelFormat { get; internal set; } = PixelFormat.Format32bppPArgb;

        public static Image FromFile(string filename)
        {
            using (SKBitmap decoded = SKBitmap.Decode(filename))
            {
                if (decoded == null) throw new ArgumentException("Could not decode image: " + filename);
                Bitmap result = new Bitmap(decoded.Width, decoded.Height, PixelFormat.Format32bppArgb);
                using (SKCanvas canvas = new SKCanvas(result.Pixels))
                    canvas.DrawBitmap(decoded, 0, 0);
                return result;
            }
        }

        // Skia image snapshot for drawing; rebuilt when the pixels change (dynamic textures).
        private SKImage snapshot;
        private int snapshotGeneration = -1;
        internal int Generation;

        // Called after any write to Pixels so the cached snapshot is rebuilt.
        internal void MarkChanged()
        {
            Generation++;
            Pixels.NotifyPixelsChanged();
        }

        internal SKImage AsImage()
        {
            int generation = Generation;
            if (snapshot == null || generation != snapshotGeneration)
            {
                snapshot?.Dispose();
                snapshot = SKImage.FromBitmap(Pixels);
                snapshotGeneration = generation;
            }
            return snapshot;
        }

        public void Dispose()
        {
            snapshot?.Dispose();
            snapshot = null;
            Pixels?.Dispose();
            Pixels = null;
        }
    }

    public sealed class Bitmap : Image
    {
        public Bitmap(int width, int height) : this(width, height, PixelFormat.Format32bppArgb) { }

        public Bitmap(int width, int height, PixelFormat format)
        {
            if (width <= 0 || height <= 0) throw new ArgumentException("Bitmap size must be positive.");
            Pixels = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
            Pixels.Erase(SKColors.Transparent);
            PixelFormat = format;
        }

        /// <summary>Linux-port helper: a bitmap over foreign premultiplied BGRA memory (not owned).</summary>
        public static Bitmap FromPixels(IntPtr pixels, int width, int height, int stride)
        {
            Bitmap bitmap = new Bitmap();
            bitmap.Pixels = new SKBitmap();
            bitmap.Pixels.InstallPixels(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul), pixels, stride);
            bitmap.PixelFormat = PixelFormat.Format32bppPArgb;
            return bitmap;
        }

        private Bitmap() { }

        public Bitmap(Image original)
        {
            Pixels = original.Pixels.Copy();
            PixelFormat = original.PixelFormat;
        }

        public Color GetPixel(int x, int y)
        {
            SKColor c = Pixels.GetPixel(x, y); // unpremultiplied
            return Color.FromArgb(c.Alpha, c.Red, c.Green, c.Blue);
        }

        public void SetPixel(int x, int y, Color color)
        {
            Pixels.SetPixel(x, y, new SKColor(color.R, color.G, color.B, color.A));
            MarkChanged();
        }

        public BitmapData LockBits(Rectangle rect, ImageLockMode flags, PixelFormat format)
        {
            if (rect.X < 0 || rect.Y < 0 || rect.Right > Width || rect.Bottom > Height)
                throw new ArgumentException("Lock rectangle is outside the bitmap.");
            BitmapData data = new BitmapData
            {
                Width = rect.Width,
                Height = rect.Height,
                PixelFormat = format,
                LockMode = flags,
                LockRect = rect
            };
            IntPtr basePtr = Pixels.GetPixels();
            int rowBytes = Pixels.RowBytes;
            if (format == PixelFormat.Format32bppPArgb)
            {
                data.Stride = rowBytes;
                data.Scan0 = basePtr + rect.Y * rowBytes + rect.X * 4;
                return data;
            }
            if (format != PixelFormat.Format32bppArgb)
                throw new NotSupportedException("Only 32bpp ARGB/PARGB locks are supported: " + format);
            // Unpremultiplied view: copy out (unpremultiplying), copy back on unlock if writable.
            data.Stride = rect.Width * 4;
            data.OwnedBuffer = Marshal.AllocHGlobal(data.Stride * rect.Height);
            data.Scan0 = data.OwnedBuffer;
            if (flags != ImageLockMode.WriteOnly)
                CopyRowsOut(basePtr, rowBytes, rect, data.Scan0, data.Stride);
            return data;
        }

        public void UnlockBits(BitmapData data)
        {
            if (data.OwnedBuffer != IntPtr.Zero)
            {
                if (data.LockMode != ImageLockMode.ReadOnly)
                    CopyRowsBack(data.Scan0, data.Stride, data.LockRect, Pixels.GetPixels(), Pixels.RowBytes);
                Marshal.FreeHGlobal(data.OwnedBuffer);
                data.OwnedBuffer = IntPtr.Zero;
            }
            MarkChanged();
        }

        private static unsafe void CopyRowsOut(IntPtr src, int srcStride, Rectangle rect, IntPtr dst, int dstStride)
        {
            for (int y = 0; y < rect.Height; y++)
            {
                byte* s = (byte*)src + (rect.Y + y) * srcStride + rect.X * 4;
                byte* d = (byte*)dst + y * dstStride;
                for (int x = 0; x < rect.Width; x++, s += 4, d += 4)
                {
                    int a = s[3];
                    if (a == 0) { d[0] = d[1] = d[2] = d[3] = 0; continue; }
                    if (a == 255) { d[0] = s[0]; d[1] = s[1]; d[2] = s[2]; d[3] = 255; continue; }
                    d[0] = (byte)Math.Min(255, (s[0] * 255 + a / 2) / a);
                    d[1] = (byte)Math.Min(255, (s[1] * 255 + a / 2) / a);
                    d[2] = (byte)Math.Min(255, (s[2] * 255 + a / 2) / a);
                    d[3] = (byte)a;
                }
            }
        }

        private static unsafe void CopyRowsBack(IntPtr src, int srcStride, Rectangle rect, IntPtr dst, int dstStride)
        {
            for (int y = 0; y < rect.Height; y++)
            {
                byte* s = (byte*)src + y * srcStride;
                byte* d = (byte*)dst + (rect.Y + y) * dstStride + rect.X * 4;
                for (int x = 0; x < rect.Width; x++, s += 4, d += 4)
                {
                    int a = s[3];
                    d[0] = (byte)((s[0] * a + 127) / 255);
                    d[1] = (byte)((s[1] * a + 127) / 255);
                    d[2] = (byte)((s[2] * a + 127) / 255);
                    d[3] = (byte)a;
                }
            }
        }

        /// <summary>Linux-port helper: write the bitmap as PNG.</summary>
        public void SavePng(string path)
        {
            using (SKImage image = SKImage.FromBitmap(Pixels))
            using (SKData png = image.Encode(SKEncodedImageFormat.Png, 100))
            using (System.IO.FileStream file = System.IO.File.Create(path))
                png.SaveTo(file);
        }
    }

    public abstract class Brush : IDisposable
    {
        public void Dispose() { }
    }

    public sealed class SolidBrush : Brush
    {
        public SolidBrush(Color color) { Color = color; }
        public Color Color { get; set; }
    }

    public sealed class Pen : IDisposable
    {
        public Pen(Color color, float width) { Color = color; Width = width; }
        public Color Color { get; set; }
        public float Width { get; set; }
        public LineCap StartCap { get; set; } = LineCap.Flat;
        public LineCap EndCap { get; set; } = LineCap.Flat;
        public LineJoin LineJoin { get; set; } = LineJoin.Miter;
        public void Dispose() { }
    }

    public sealed class Font : IDisposable
    {
        public Font(string familyName, float emSize, FontStyle style, GraphicsUnit unit)
        {
            FamilyName = familyName;
            Size = emSize;
            Style = style;
            Unit = unit;
        }
        public string FamilyName { get; }
        public float Size { get; }
        public FontStyle Style { get; }
        public GraphicsUnit Unit { get; }
        public void Dispose() { }
    }

    public sealed class Graphics : IDisposable
    {
        private readonly SKCanvas canvas;
        private readonly Image target;

        private Graphics(Image image)
        {
            target = image;
            canvas = new SKCanvas(image.Pixels);
        }

        public static Graphics FromImage(Image image) => new Graphics(image);

        public SmoothingMode SmoothingMode { get; set; } = SmoothingMode.None;
        public PixelOffsetMode PixelOffsetMode { get; set; }
        public InterpolationMode InterpolationMode { get; set; } = InterpolationMode.Bilinear;
        public CompositingMode CompositingMode { get; set; } = CompositingMode.SourceOver;
        public CompositingQuality CompositingQuality { get; set; }

        // Linux-port extension: a device transform under everything GDI code sets (logical -> buffer
        // pixels for fractional scaling). Transform get/set stay relative to it, like GDI's world
        // transform is relative to the device.
        private SKMatrix baseMatrix = SKMatrix.Identity;

        internal void SetBaseTransform(float scale)
        {
            baseMatrix = SKMatrix.CreateScale(scale, scale);
            canvas.SetMatrix(baseMatrix);
        }

        /// <summary>Clear a rectangle in device (buffer) pixels to transparent, ignoring transforms.</summary>
        internal void ClearDeviceRect(Rectangle rect)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            int save = canvas.Save();
            canvas.ResetMatrix();
            canvas.ClipRect(SKRect.Create(rect.X, rect.Y, rect.Width, rect.Height), SKClipOperation.Intersect, false);
            canvas.Clear(SKColors.Transparent);
            canvas.RestoreToCount(save);
            Touch();
        }

        /// <summary>Restrict all further drawing to a rectangle in device (buffer) pixels.</summary>
        internal void ClipDevice(Rectangle rect)
        {
            SKMatrix current = canvas.TotalMatrix;
            canvas.ResetMatrix();
            canvas.ClipRect(SKRect.Create(rect.X, rect.Y, rect.Width, rect.Height), SKClipOperation.Intersect, false);
            canvas.SetMatrix(current);
        }

        public Matrix Transform
        {
            get
            {
                SKMatrix inverse;
                SKMatrix total = canvas.TotalMatrix;
                return baseMatrix.TryInvert(out inverse)
                    ? new Matrix(SKMatrix.Concat(inverse, total))
                    : new Matrix(total);
            }
            set => canvas.SetMatrix(SKMatrix.Concat(baseMatrix, value.ToSk()));
        }

        public GraphicsState Save() => new GraphicsState(canvas.Save());

        public void Restore(GraphicsState state) => canvas.RestoreToCount(state.SaveCount);

        public void TranslateTransform(float dx, float dy) => canvas.Translate(dx, dy);
        public void RotateTransform(float angle) => canvas.RotateDegrees(angle);
        public void ScaleTransform(float sx, float sy) => canvas.Scale(sx, sy);

        public void Clear(Color color)
        {
            canvas.Clear(ToSk(color));
            Touch();
        }

        public void SetClip(GraphicsPath path, CombineMode combineMode)
        {
            // Only Replace inside a Save/Restore pair is used by the shared code; Skia cannot widen a
            // clip, so "replace" is an intersect with the (unclipped) state the caller saved.
            using (SKPath skPath = path.ToSk())
                canvas.ClipPath(skPath, SKClipOperation.Intersect, Antialias);
        }

        // Parallelogram destination (upper-left, upper-right, lower-left), GDI semantics.
        public void DrawImage(Image image, PointF[] destPoints, RectangleF srcRect, GraphicsUnit srcUnit,
            ImageAttributes imageAttr, object callback, int callbackData)
            => DrawParallelogram(image, destPoints, srcRect, imageAttr);

        public void DrawImage(Image image, PointF[] destPoints, RectangleF srcRect, GraphicsUnit srcUnit)
            => DrawParallelogram(image, destPoints, srcRect, null);

        public void DrawImage(Image image, PointF[] destPoints, RectangleF srcRect, GraphicsUnit srcUnit,
            ImageAttributes imageAttr)
            => DrawParallelogram(image, destPoints, srcRect, imageAttr);

        public void DrawImage(Image image, Rectangle destRect, RectangleF srcRect, GraphicsUnit srcUnit)
        {
            using (SKPaint paint = ImagePaint(null))
                canvas.DrawImage(image.AsImage(), ToSk(srcRect), ToSk(destRect), Sampling(), paint);
            Touch();
        }

        public void DrawImage(Image image, RectangleF destRect, RectangleF srcRect, GraphicsUnit srcUnit)
        {
            using (SKPaint paint = ImagePaint(null))
                canvas.DrawImage(image.AsImage(), ToSk(srcRect), ToSk(destRect), Sampling(), paint);
            Touch();
        }

        public void DrawImage(Image image, Rectangle destRect, float srcX, float srcY, float srcWidth, float srcHeight,
            GraphicsUnit srcUnit, ImageAttributes imageAttr)
        {
            using (SKPaint paint = ImagePaint(imageAttr))
                canvas.DrawImage(image.AsImage(), SKRect.Create(srcX, srcY, srcWidth, srcHeight), ToSk(destRect), Sampling(), paint);
            Touch();
        }

        public void DrawImage(Image image, Rectangle destRect, int srcX, int srcY, int srcWidth, int srcHeight,
            GraphicsUnit srcUnit, ImageAttributes imageAttr)
            => DrawImage(image, destRect, (float)srcX, srcY, srcWidth, srcHeight, srcUnit, imageAttr);

        public void FillPolygon(Brush brush, PointF[] points, FillMode fillMode)
        {
            if (points == null || points.Length < 3) return;
            using (SKPath path = Polygon(points, fillMode))
            using (SKPaint paint = FillPaint(brush))
                canvas.DrawPath(path, paint);
            Touch();
        }

        public void FillPolygon(Brush brush, PointF[] points) => FillPolygon(brush, points, FillMode.Alternate);

        public void DrawPolygon(Pen pen, PointF[] points)
        {
            if (points == null || points.Length < 2) return;
            using (SKPath path = Polygon(points, FillMode.Alternate))
            using (SKPaint paint = StrokePaint(pen))
                canvas.DrawPath(path, paint);
            Touch();
        }

        public void DrawLines(Pen pen, PointF[] points)
        {
            if (points == null || points.Length < 2) return;
            using (SKPath path = new SKPath())
            {
                path.MoveTo(points[0].X, points[0].Y);
                for (int i = 1; i < points.Length; i++) path.LineTo(points[i].X, points[i].Y);
                using (SKPaint paint = StrokePaint(pen))
                    canvas.DrawPath(path, paint);
            }
            Touch();
        }

        public void DrawLine(Pen pen, PointF pt1, PointF pt2) => DrawLine(pen, pt1.X, pt1.Y, pt2.X, pt2.Y);

        public void DrawLine(Pen pen, float x1, float y1, float x2, float y2)
        {
            using (SKPaint paint = StrokePaint(pen))
                canvas.DrawLine(x1, y1, x2, y2, paint);
            Touch();
        }

        public void DrawLine(Pen pen, int x1, int y1, int x2, int y2) => DrawLine(pen, (float)x1, y1, x2, y2);

        public void FillPath(Brush brush, GraphicsPath path)
        {
            using (SKPath skPath = path.ToSk())
            using (SKPaint paint = FillPaint(brush))
                canvas.DrawPath(skPath, paint);
            Touch();
        }

        public void FillRectangle(Brush brush, float x, float y, float width, float height)
        {
            using (SKPaint paint = FillPaint(brush))
                canvas.DrawRect(SKRect.Create(x, y, width, height), paint);
            Touch();
        }

        public void FillRectangle(Brush brush, int x, int y, int width, int height)
            => FillRectangle(brush, (float)x, y, width, height);

        public void FillRectangle(Brush brush, Rectangle rect)
            => FillRectangle(brush, (float)rect.X, rect.Y, rect.Width, rect.Height);

        public void DrawImage(Image image, Rectangle destRect, int srcX, int srcY, int srcWidth, int srcHeight,
            GraphicsUnit srcUnit)
            => DrawImage(image, destRect, (float)srcX, srcY, srcWidth, srcHeight, srcUnit, null);

        public void FillEllipse(Brush brush, float x, float y, float width, float height)
        {
            using (SKPaint paint = FillPaint(brush))
                canvas.DrawOval(SKRect.Create(x, y, width, height), paint);
            Touch();
        }

        public void DrawEllipse(Pen pen, float x, float y, float width, float height)
        {
            using (SKPaint paint = StrokePaint(pen))
                canvas.DrawOval(SKRect.Create(x, y, width, height), paint);
            Touch();
        }

        public void DrawString(string s, Font font, Brush brush, PointF point)
        {
            if (string.IsNullOrEmpty(s)) return;
            float size = font.Unit == GraphicsUnit.Point ? font.Size * 96f / 72f : font.Size;
            using (SKTypeface typeface = SKTypeface.FromFamilyName(font.FamilyName) ?? SKTypeface.Default)
            using (SKFont skFont = new SKFont(typeface, size))
            using (SKPaint paint = FillPaint(brush))
            {
                float lineHeight = skFont.Spacing;
                string[] lines = s.Replace("\r\n", "\n").Split('\n');
                for (int i = 0; i < lines.Length; i++)
                    canvas.DrawText(lines[i], point.X, point.Y - skFont.Metrics.Ascent + i * lineHeight, skFont, paint);
            }
            Touch();
        }

        public void Dispose() => canvas.Dispose();

        // ---- helpers ----

        private bool Antialias => SmoothingMode == SmoothingMode.AntiAlias || SmoothingMode == SmoothingMode.HighQuality;

        private void Touch() => target.MarkChanged();

        private void DrawParallelogram(Image image, PointF[] dest, RectangleF src, ImageAttributes attributes)
        {
            if (dest == null || dest.Length < 3 || src.Width == 0 || src.Height == 0) return;
            float sx = (dest[1].X - dest[0].X) / src.Width;
            float ky = (dest[1].Y - dest[0].Y) / src.Width;
            float kx = (dest[2].X - dest[0].X) / src.Height;
            float sy = (dest[2].Y - dest[0].Y) / src.Height;
            SKMatrix map = new SKMatrix
            {
                ScaleX = sx, SkewX = kx, TransX = dest[0].X - sx * src.X - kx * src.Y,
                SkewY = ky, ScaleY = sy, TransY = dest[0].Y - ky * src.X - sy * src.Y,
                Persp2 = 1
            };
            int save = canvas.Save();
            canvas.Concat(in map);
            SKRect rect = ToSk(src);
            using (SKPaint paint = ImagePaint(attributes))
                canvas.DrawImage(image.AsImage(), rect, rect, Sampling(), paint);
            canvas.RestoreToCount(save);
            Touch();
        }

        private SKSamplingOptions Sampling()
        {
            return InterpolationMode == InterpolationMode.NearestNeighbor
                ? new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None)
                : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
        }

        private SKPaint ImagePaint(ImageAttributes attributes)
        {
            SKPaint paint = new SKPaint { IsAntialias = Antialias };
            if (CompositingMode == CompositingMode.SourceCopy) paint.BlendMode = SKBlendMode.Src;
            if (attributes != null) paint.ColorFilter = attributes.Filter;
            return paint;
        }

        private SKPaint FillPaint(Brush brush)
        {
            Color color = brush is SolidBrush solid ? solid.Color : Color.Black;
            SKPaint paint = new SKPaint { Style = SKPaintStyle.Fill, Color = ToSk(color), IsAntialias = Antialias };
            if (CompositingMode == CompositingMode.SourceCopy) paint.BlendMode = SKBlendMode.Src;
            return paint;
        }

        private SKPaint StrokePaint(Pen pen)
        {
            SKPaint paint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                Color = ToSk(pen.Color),
                StrokeWidth = pen.Width,
                StrokeCap = pen.StartCap == LineCap.Round || pen.EndCap == LineCap.Round ? SKStrokeCap.Round
                    : pen.StartCap == LineCap.Square || pen.EndCap == LineCap.Square ? SKStrokeCap.Square : SKStrokeCap.Butt,
                StrokeJoin = pen.LineJoin == LineJoin.Round ? SKStrokeJoin.Round
                    : pen.LineJoin == LineJoin.Bevel ? SKStrokeJoin.Bevel : SKStrokeJoin.Miter,
                IsAntialias = Antialias
            };
            if (CompositingMode == CompositingMode.SourceCopy) paint.BlendMode = SKBlendMode.Src;
            return paint;
        }

        private static SKPath Polygon(PointF[] points, FillMode fillMode)
        {
            SKPath path = new SKPath { FillType = fillMode == FillMode.Winding ? SKPathFillType.Winding : SKPathFillType.EvenOdd };
            path.MoveTo(points[0].X, points[0].Y);
            for (int i = 1; i < points.Length; i++) path.LineTo(points[i].X, points[i].Y);
            path.Close();
            return path;
        }

        internal static SKColor ToSk(Color c) => new SKColor(c.R, c.G, c.B, c.A);
        private static SKRect ToSk(RectangleF r) => SKRect.Create(r.X, r.Y, r.Width, r.Height);
        private static SKRect ToSk(Rectangle r) => SKRect.Create(r.X, r.Y, r.Width, r.Height);
    }
}

namespace System.Drawing.Drawing2D
{
    public enum SmoothingMode { Invalid = -1, Default = 0, HighSpeed = 1, HighQuality = 2, None = 3, AntiAlias = 4 }
    public enum PixelOffsetMode { Invalid = -1, Default = 0, HighSpeed = 1, HighQuality = 2, None = 3, Half = 4 }
    public enum InterpolationMode { Invalid = -1, Default = 0, Low = 1, High = 2, Bilinear = 3, Bicubic = 4, NearestNeighbor = 5, HighQualityBilinear = 6, HighQualityBicubic = 7 }
    public enum CompositingMode { SourceOver = 0, SourceCopy = 1 }
    public enum CompositingQuality { Invalid = -1, Default = 0, HighSpeed = 1, HighQuality = 2, GammaCorrected = 3, AssumeLinear = 4 }
    public enum CombineMode { Replace = 0, Intersect = 1, Union = 2, Xor = 3, Exclude = 4, Complement = 5 }
    public enum FillMode { Alternate = 0, Winding = 1 }
    public enum LineCap { Flat = 0, Square = 1, Round = 2, Triangle = 3, NoAnchor = 16, SquareAnchor = 17, RoundAnchor = 18, DiamondAnchor = 19, ArrowAnchor = 20 }
    public enum LineJoin { Miter = 0, Bevel = 1, Round = 2, MiterClipped = 3 }

    public sealed class GraphicsState
    {
        internal GraphicsState(int saveCount) { SaveCount = saveCount; }
        internal int SaveCount { get; }
    }

    /// <summary>GDI affine matrix: (x, y) -> (x*m11 + y*m21 + dx, x*m12 + y*m22 + dy).</summary>
    public sealed class Matrix : IDisposable
    {
        private float m11, m12, m21, m22, dx, dy;

        public Matrix() : this(1, 0, 0, 1, 0, 0) { }

        public Matrix(float m11, float m12, float m21, float m22, float dx, float dy)
        {
            this.m11 = m11; this.m12 = m12; this.m21 = m21; this.m22 = m22; this.dx = dx; this.dy = dy;
        }

        internal Matrix(SKMatrix m) : this(m.ScaleX, m.SkewY, m.SkewX, m.ScaleY, m.TransX, m.TransY) { }

        public float[] Elements => new[] { m11, m12, m21, m22, dx, dy };
        public float OffsetX => dx;
        public float OffsetY => dy;
        public bool IsInvertible => Math.Abs(m11 * m22 - m12 * m21) > 1e-12f;

        public void Invert()
        {
            float det = m11 * m22 - m12 * m21;
            if (Math.Abs(det) < 1e-12f) throw new ArgumentException("Matrix is not invertible.");
            float i11 = m22 / det, i12 = -m12 / det, i21 = -m21 / det, i22 = m11 / det;
            float idx = -(dx * i11 + dy * i21), idy = -(dx * i12 + dy * i22);
            m11 = i11; m12 = i12; m21 = i21; m22 = i22; dx = idx; dy = idy;
        }

        public void TransformPoints(PointF[] pts)
        {
            for (int i = 0; i < pts.Length; i++)
            {
                float x = pts[i].X, y = pts[i].Y;
                pts[i] = new PointF(x * m11 + y * m21 + dx, x * m12 + y * m22 + dy);
            }
        }

        internal SKMatrix ToSk() => new SKMatrix
        {
            ScaleX = m11, SkewX = m21, TransX = dx,
            SkewY = m12, ScaleY = m22, TransY = dy,
            Persp2 = 1
        };

        public void Dispose() { }
    }

    public sealed class GraphicsPath : IDisposable
    {
        // Figures are built the GDI way: consecutive AddArc calls join with a line, CloseFigure
        // ends the figure, AddPolygon is always its own closed figure.
        private readonly SKPath path = new SKPath();
        private bool figureOpen;

        public void AddPolygon(PointF[] points)
        {
            if (points == null || points.Length == 0) return;
            figureOpen = false;
            path.MoveTo(points[0].X, points[0].Y);
            for (int i = 1; i < points.Length; i++) path.LineTo(points[i].X, points[i].Y);
            path.Close();
        }

        public void AddArc(RectangleF rect, float startAngle, float sweepAngle)
        {
            path.ArcTo(SKRect.Create(rect.X, rect.Y, rect.Width, rect.Height), startAngle, sweepAngle, !figureOpen);
            figureOpen = true;
        }

        public void CloseFigure()
        {
            if (figureOpen) path.Close();
            figureOpen = false;
        }

        internal SKPath ToSk() => new SKPath(path);

        public void Dispose() => path.Dispose();
    }
}

namespace System.Drawing.Imaging
{
    public enum PixelFormat { Undefined = 0, Format32bppArgb = 2498570, Format32bppPArgb = 925707, Format32bppRgb = 139273, Format24bppRgb = 137224 }
    public enum ImageLockMode { ReadOnly = 1, WriteOnly = 2, ReadWrite = 3, UserInputBuffer = 4 }
    public enum ColorMatrixFlag { Default = 0, SkipGrays = 1, AltGrays = 2 }
    public enum ColorAdjustType { Default = 0, Bitmap = 1, Brush = 2, Pen = 3, Text = 4, Count = 5, Any = 6 }

    public sealed class BitmapData
    {
        public int Width { get; set; }
        public int Height { get; set; }
        public int Stride { get; set; }
        public PixelFormat PixelFormat { get; set; }
        public IntPtr Scan0 { get; set; }
        internal ImageLockMode LockMode;
        internal Rectangle LockRect;
        internal IntPtr OwnedBuffer;
    }

    /// <summary>GDI 5x5 color matrix, row-vector convention: [r g b a 1] x M.</summary>
    public sealed class ColorMatrix
    {
        private readonly float[,] m = new float[5, 5];

        public ColorMatrix()
        {
            for (int i = 0; i < 5; i++) m[i, i] = 1;
        }

        public ColorMatrix(float[][] newColorMatrix)
        {
            for (int i = 0; i < 5; i++)
                for (int j = 0; j < 5; j++)
                    m[i, j] = newColorMatrix[i][j];
        }

        public float this[int row, int column]
        {
            get => m[row, column];
            set => m[row, column] = value;
        }

        // Skia: out = a0*R + a1*G + a2*B + a3*A + a4 (translate in 0..1), rows R, G, B, A.
        internal float[] ToSkRowMajor4x5()
        {
            float[] result = new float[20];
            for (int outChannel = 0; outChannel < 4; outChannel++)
            {
                for (int inChannel = 0; inChannel < 4; inChannel++)
                    result[outChannel * 5 + inChannel] = m[inChannel, outChannel];
                result[outChannel * 5 + 4] = m[4, outChannel];
            }
            return result;
        }
    }

    public sealed class ImageAttributes : IDisposable
    {
        internal ColorMatrix Matrix;
        private SKColorFilter filter;

        // Built once per attributes object; the renderer caches attributes per tint.
        // Note: like GDI, a ColorMatrix edited after SetColorMatrix is not picked up.
        internal SKColorFilter Filter
        {
            get
            {
                if (filter == null && Matrix != null)
                    filter = SKColorFilter.CreateColorMatrix(Matrix.ToSkRowMajor4x5());
                return filter;
            }
        }

        public void SetColorMatrix(ColorMatrix newColorMatrix, ColorMatrixFlag mode, ColorAdjustType type)
        {
            Matrix = newColorMatrix;
            filter?.Dispose();
            filter = null;
        }

        public void Dispose()
        {
            filter?.Dispose();
            filter = null;
        }
    }
}
