using System.Buffers.Binary;

namespace Gleaner.DemoServer;

/// <summary>A color with channels in 0..255 (values outside are clamped when written).</summary>
internal readonly record struct Rgb(double R, double G, double B)
{
    public static readonly Rgb Black = new(0, 0, 0);
    public static readonly Rgb White = new(255, 255, 255);

    public static Rgb operator +(Rgb a, Rgb b) => new(a.R + b.R, a.G + b.G, a.B + b.B);

    public static Rgb operator -(Rgb a, Rgb b) => new(a.R - b.R, a.G - b.G, a.B - b.B);

    public static Rgb operator *(Rgb a, double k) => new(a.R * k, a.G * k, a.B * k);

    public static Rgb Lerp(Rgb a, Rgb b, double t) => a + ((b - a) * Math.Clamp(t, 0, 1));
}

/// <summary>Where a sunset scene meets the horizon.</summary>
internal enum Landscape
{
    Sea,
    Mountains,
    Dunes,
    Lake,
}

/// <summary>Parameters of a generated sunset picture (coordinates are fractions of the height; x is scaled by the aspect).</summary>
internal sealed record SunsetStyle(
    Rgb SkyTop,
    Rgb SkyMiddle,
    Rgb SkyHorizon,
    double Horizon,
    double SunX,
    double SunY,
    double SunRadius,
    Rgb Sun,
    Landscape Ground,
    Rgb GroundFar,
    Rgb GroundNear,
    bool Clouds,
    Rgb CloudColor);

/// <summary>
/// Writes uncompressed 24-bit Windows bitmaps (BITMAPFILEHEADER + BITMAPINFOHEADER, bottom-up rows padded to 4 bytes,
/// BGR) and renders the demo pictures: sunsets for the image preview, and larger noisy patterns for the zip archive.
/// Everything is deterministic: the grain comes from a seeded <see cref="Random"/>.
/// </summary>
internal static class DemoBitmaps
{
    public const int HeaderSize = 54;
    private const int PixelsPerMeter = 2835; // 72 dpi

    /// <summary>Renders <paramref name="shade"/> (x, y from the top-left corner) with ±<paramref name="grain"/> noise per channel.</summary>
    public static byte[] Render(int width, int height, Func<int, int, Rgb> shade, int grain, int seed)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        ArgumentNullException.ThrowIfNull(shade);
        int stride = ((width * 3) + 3) & ~3;
        int imageSize = checked(stride * height);
        var bmp = new byte[checked(HeaderSize + imageSize)];
        WriteHeader(bmp, width, height, imageSize);

        var random = new Random(seed);
        for (int y = 0; y < height; y++)
        {
            var row = bmp.AsSpan(HeaderSize + ((height - 1 - y) * stride), width * 3);
            for (int x = 0; x < width; x++)
            {
                Rgb c = shade(x, y);
                int o = x * 3;
                row[o] = Channel(c.B, grain, random);
                row[o + 1] = Channel(c.G, grain, random);
                row[o + 2] = Channel(c.R, grain, random);
            }
        }
        return bmp;
    }

    private static void WriteHeader(Span<byte> bmp, int width, int height, int imageSize)
    {
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp[2..], bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp[10..], HeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(bmp[14..], 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp[18..], width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp[22..], height); // positive: bottom-up rows
        BinaryPrimitives.WriteInt16LittleEndian(bmp[26..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(bmp[28..], 24);
        BinaryPrimitives.WriteInt32LittleEndian(bmp[30..], 0); // BI_RGB
        BinaryPrimitives.WriteInt32LittleEndian(bmp[34..], imageSize);
        BinaryPrimitives.WriteInt32LittleEndian(bmp[38..], PixelsPerMeter);
        BinaryPrimitives.WriteInt32LittleEndian(bmp[42..], PixelsPerMeter);
    }

    private static byte Channel(double value, int grain, Random random)
    {
        if (double.IsNaN(value)) value = 0;
        int v = (int)Math.Round(value);
        if (grain > 0) v += random.Next(-grain, grain + 1);
        return (byte)Math.Clamp(v, 0, 255);
    }

    // ---- Sunsets (image preview) -------------------------------------------------------------------------------

    public static byte[] Sunset(int width, int height, SunsetStyle style, int grain, int seed)
    {
        ArgumentNullException.ThrowIfNull(style);
        double aspect = width / (double)height;
        return Render(width, height, (x, y) => ShadeSunset(style, (x + 0.5) / width, (y + 0.5) / height, aspect), grain, seed);
    }

    /// <summary>Sky: three-stop gradient, a warm halo around the sun, optional cloud streaks, then the sun disc.</summary>
    private static Rgb ShadeSky(SunsetStyle s, double u, double v, double aspect, bool clouds)
    {
        double dx = (u - s.SunX) * aspect;
        double dy = v - s.SunY;
        double d = Math.Sqrt((dx * dx) + (dy * dy));
        double t = Math.Clamp(v / s.Horizon, 0, 1);
        Rgb sky = t < 0.55 ? Rgb.Lerp(s.SkyTop, s.SkyMiddle, t / 0.55) : Rgb.Lerp(s.SkyMiddle, s.SkyHorizon, (t - 0.55) / 0.45);
        double halo = Math.Exp(-(d * d) / (s.SunRadius * s.SunRadius * 28));
        sky = Rgb.Lerp(sky, s.Sun, 0.75 * halo);
        if (clouds)
        {
            double streak = (0.5 * Math.Sin((u * 9.0) + (Math.Sin(v * 31.0) * 0.8))) + 0.5;
            double bands = Math.Exp(-Math.Pow((v - (0.30 * s.Horizon)) / 0.05, 2)) + (0.8 * Math.Exp(-Math.Pow((v - (0.62 * s.Horizon)) / 0.035, 2)));
            double cloud = Math.Clamp(bands * SmoothStep(0.45, 0.9, streak), 0, 1);
            sky = Rgb.Lerp(sky, Rgb.Lerp(s.CloudColor, s.Sun, 0.35 * halo), 0.75 * cloud);
        }
        if (d < s.SunRadius)
        {
            double r = d / s.SunRadius;
            sky = Rgb.Lerp(Rgb.Lerp(Rgb.White, s.Sun, 0.35 + (0.65 * r * r)), sky, SmoothStep(0.92, 1.0, r));
        }
        return sky;
    }

    private static Rgb ShadeSunset(SunsetStyle s, double u, double v, double aspect)
    {
        Rgb sky = ShadeSky(s, u, v, aspect, s.Clouds);
        double dx = (u - s.SunX) * aspect;
        switch (s.Ground)
        {
            case Landscape.Sea:
            {
                if (v <= s.Horizon) return sky;
                double depth = (v - s.Horizon) / (1 - s.Horizon);
                Rgb water = Rgb.Lerp(s.GroundFar, s.GroundNear, depth);
                double spread = 0.02 + (depth * 0.25);
                double glitter = 0.55 + (0.45 * Math.Sin((v * 260.0) + (Math.Sin(u * 47.0) * 2.2)));
                double reflection = Math.Exp(-(dx * dx) / (spread * spread)) * glitter * (1 - (0.5 * depth));
                return Rgb.Lerp(water, s.Sun, 0.85 * reflection);
            }
            case Landscape.Mountains:
            {
                double far = s.Horizon - 0.10 - (0.06 * Math.Sin((u * 5.1) + 0.7)) - (0.03 * Math.Sin((u * 13.7) + 2.1))
                             - (0.012 * Math.Sin((u * 37.0) + 0.3));
                double near = s.Horizon + 0.02 - (0.08 * Math.Sin((u * 3.3) + 2.4)) - (0.025 * Math.Sin((u * 17.0) + 1.1));
                if (v > near) return Rgb.Lerp(s.GroundNear, Rgb.Black, 0.25 * ((v - near) / (1 - near)));
                if (v > far) return Rgb.Lerp(s.GroundFar, s.SkyHorizon, 0.25 * (1 - ((v - far) / Math.Max(0.01, near - far))));
                return sky;
            }
            case Landscape.Dunes:
            {
                double crest = s.Horizon + (0.05 * Math.Sin((u * 4.0) + 1.0)) + (0.03 * Math.Sin((u * 9.3) + 0.4));
                if (v <= crest) return sky;
                double depth = (v - crest) / (1 - crest);
                double ripple = 0.88 + (0.12 * Math.Sin((u * 23.0) + (v * 140.0) + (Math.Sin(u * 7.0) * 3)));
                double slope = 0.8 + (0.2 * Math.Cos((u * 9.3) + 0.4));
                return Rgb.Lerp(s.GroundFar, s.GroundNear, depth) * (ripple * slope);
            }
            default:
            {
                double trees = s.Horizon - 0.025 - (0.02 * Math.Abs(Math.Sin(u * 57.0))) - (0.012 * Math.Abs(Math.Sin((u * 131.0) + 1.3)));
                if (v <= trees) return sky;
                if (v <= s.Horizon) return s.GroundFar;
                // Calm water mirrors the sky, darkened, with faint ripples.
                double mirrorV = s.Horizon - ((v - s.Horizon) * 1.4);
                Rgb mirrored = mirrorV > 0 ? ShadeSky(s, u, mirrorV, aspect, clouds: false) : s.SkyTop;
                double ripple = 0.9 + (0.1 * Math.Sin((v * 330.0) + (Math.Sin(u * 21.0) * 1.5)));
                return Rgb.Lerp(mirrored * ripple, s.GroundNear, 0.35 + (0.45 * ((v - s.Horizon) / (1 - s.Horizon))));
            }
        }
    }

    // ---- Larger pictures for the zip archive -------------------------------------------------------------------

    /// <summary>Night sky with aurora curtains above a mountain ridge, and stars.</summary>
    public static byte[] Aurora(int width, int height, int grain, int seed) =>
        Render(width, height, (x, y) =>
        {
            double u = (x + 0.5) / width, v = (y + 0.5) / height;
            double ridge = 0.80 - (0.05 * Math.Sin((u * 4.0) + 0.5)) - (0.03 * Math.Sin((u * 11.0) + 2.0)) - (0.01 * Math.Sin(u * 41.0));
            if (v > ridge) return new Rgb(6, 9, 14);

            Rgb sky = Rgb.Lerp(new Rgb(4, 8, 30), new Rgb(14, 46, 70), v / ridge);
            double baseline = 0.42 + (0.09 * Math.Sin((u * 6.0) + 1.3)) + (0.035 * Math.Sin(u * 17.0));
            double dy = v - baseline;
            double rays = 0.55 + (0.45 * Math.Sin((u * 95.0) + (Math.Sin(u * 13.0) * 4.0)));
            double curtain = dy < 0 ? Math.Exp(dy / 0.14) : Math.Exp(-(dy * dy) / 0.0012);
            double purple = Math.Exp(-Math.Pow((dy + 0.17) / 0.06, 2)) * 0.55;
            sky = sky + (new Rgb(40, 255, 140) * (curtain * rays * 0.85)) + (new Rgb(150, 60, 210) * (purple * rays));
            if (Hash(x, y, 7) % 997 == 0) sky = Rgb.Lerp(sky, Rgb.White, 0.85);
            return sky;
        }, grain, seed);

    /// <summary>The Mandelbrot set with smooth iteration coloring.</summary>
    public static byte[] Mandelbrot(int width, int height, int grain, int seed)
    {
        const int maxIterations = 96;
        double scale = 3.1 / width;
        return Render(width, height, (x, y) =>
        {
            double cr = -2.25 + (x * scale), ci = (y - (height / 2.0)) * scale;
            double zr = 0, zi = 0;
            int n = 0;
            while (n < maxIterations && (zr * zr) + (zi * zi) <= 256)
            {
                double t = (zr * zr) - (zi * zi) + cr;
                zi = (2 * zr * zi) + ci;
                zr = t;
                n++;
            }
            if (n >= maxIterations) return new Rgb(8, 6, 20);
            double mu = n + 1 - (Math.Log(Math.Log(Math.Sqrt((zr * zr) + (zi * zi)))) / Math.Log(2));
            double k = mu / 24.0;
            return new Rgb(
                127.5 * (1 + Math.Cos(2 * Math.PI * (k + 0.00))),
                127.5 * (1 + Math.Cos(2 * Math.PI * (k + 0.10))),
                127.5 * (1 + Math.Cos(2 * Math.PI * (k + 0.20))));
        }, grain, seed);
    }

    /// <summary>Classic sine "plasma".</summary>
    public static byte[] Plasma(int width, int height, int grain, int seed) =>
        Render(width, height, (x, y) =>
        {
            double cx = x - (width / 2.0), cy = y - (height / 2.0);
            double p = Math.Sin(x / 16.0) + Math.Sin((y / 8.0) + Math.Sin(x / 23.0)) + Math.Sin(Math.Sqrt((cx * cx) + (cy * cy)) / 12.0)
                       + Math.Sin((x / 37.0) + (y / 29.0));
            return new Rgb(
                127.5 * (1 + Math.Sin(p * Math.PI)),
                127.5 * (1 + Math.Sin((p * Math.PI) + (2 * Math.PI / 3))),
                127.5 * (1 + Math.Sin((p * Math.PI) + (4 * Math.PI / 3))));
        }, grain, seed);

    /// <summary>A television-style test card: color bars, a grey ramp and a checkerboard with a circle.</summary>
    public static byte[] TestCard(int width, int height, int grain, int seed)
    {
        Rgb[] bars =
        [
            new(192, 192, 192), new(192, 192, 0), new(0, 192, 192), new(0, 192, 0),
            new(192, 0, 192), new(192, 0, 0), new(0, 0, 192),
        ];
        return Render(width, height, (x, y) =>
        {
            double u = (x + 0.5) / width, v = (y + 0.5) / height;
            double cx = (u - 0.5) * width / height, cy = v - 0.5;
            double r = Math.Sqrt((cx * cx) + (cy * cy));
            if (Math.Abs(r - 0.36) < 0.006) return Rgb.White;
            if (v < 0.6) return bars[Math.Min(bars.Length - 1, (int)(u * bars.Length))];
            if (v < 0.75) return Rgb.White * u;
            bool dark = (((x / 32) + (y / 32)) & 1) == 0;
            return dark ? new Rgb(24, 24, 24) : new Rgb(232, 232, 232);
        }, grain, seed);
    }

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        double t = Math.Clamp((x - edge0) / (edge1 - edge0), 0, 1);
        return t * t * (3 - (2 * t));
    }

    private static uint Hash(int x, int y, uint salt)
    {
        uint h = ((uint)x * 0x8DA6B343u) ^ ((uint)y * 0xD8163841u) ^ (salt * 0xCB1AB31Fu);
        h ^= h >> 15;
        h *= 0x2C1B3C6Du;
        h ^= h >> 12;
        return h;
    }
}
