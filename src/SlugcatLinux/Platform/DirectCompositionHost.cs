using System;
using System.Drawing;

namespace RainWorldDesktopPet.Graphics
{
    /// <summary>
    /// Linux placeholder for the Windows DirectComposition/D3D11 host. Only the GpuSmokeEffect
    /// data type is used by shared code on Linux; the GPU canvas path is never taken (all drawing
    /// goes through the SkiaSharp-backed GDI canvas).
    /// </summary>
    public sealed class DirectCompositionHost
    {
        public struct GpuSmokeEffect
        {
            public float CenterX, CenterY, Rotation, BackSize, FrontSize;
            public float BackRed, BackGreen, BackBlue, BackAlpha;
            public float FrontRed, FrontGreen, FrontBlue, FrontAlpha;
            public float Seed;
        }

        internal int GetGpuTexture(Bitmap bitmap, bool dynamicTexture)
        {
            throw new PlatformNotSupportedException("DirectComposition is Windows-only.");
        }
    }
}
