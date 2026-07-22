namespace Kallista.Canvas;

/// <summary>
/// Ken Perlin's improved gradient noise (2D and 3D), returning smooth values
/// in roughly the range [-1, 1]. Deterministic for a given seed. This is the
/// workhorse behind flow fields, organic motion, and natural-looking texture.
/// </summary>
public sealed class Noise
{
    private readonly int[] _perm = new int[512];

    public Noise(int seed = 0)
    {
        var p = new int[256];
        for (int i = 0; i < 256; i++)
            p[i] = i;

        // Fisher–Yates shuffle with a small deterministic RNG.
        var rng = new Random(seed);
        for (int i = 255; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (p[i], p[j]) = (p[j], p[i]);
        }

        for (int i = 0; i < 512; i++)
            _perm[i] = p[i & 255];
    }

    private static double Fade(double t) => t * t * t * (t * (t * 6 - 15) + 10);

    private static double Lerp(double t, double a, double b) => a + t * (b - a);

    private static double Grad(int hash, double x, double y, double z)
    {
        int h = hash & 15;
        double u = h < 8 ? x : y;
        double v = h < 4 ? y : (h == 12 || h == 14 ? x : z);
        return ((h & 1) == 0 ? u : -u) + ((h & 2) == 0 ? v : -v);
    }

    /// <summary>3D Perlin noise.</summary>
    public double Sample(double x, double y, double z)
    {
        int xi = (int)Math.Floor(x) & 255;
        int yi = (int)Math.Floor(y) & 255;
        int zi = (int)Math.Floor(z) & 255;

        x -= Math.Floor(x);
        y -= Math.Floor(y);
        z -= Math.Floor(z);

        double u = Fade(x);
        double v = Fade(y);
        double w = Fade(z);

        int a = _perm[xi] + yi;
        int aa = _perm[a] + zi;
        int ab = _perm[a + 1] + zi;
        int b = _perm[xi + 1] + yi;
        int ba = _perm[b] + zi;
        int bb = _perm[b + 1] + zi;

        double res = Lerp(w,
            Lerp(v,
                Lerp(u, Grad(_perm[aa], x, y, z), Grad(_perm[ba], x - 1, y, z)),
                Lerp(u, Grad(_perm[ab], x, y - 1, z), Grad(_perm[bb], x - 1, y - 1, z))),
            Lerp(v,
                Lerp(u, Grad(_perm[aa + 1], x, y, z - 1), Grad(_perm[ba + 1], x - 1, y, z - 1)),
                Lerp(u, Grad(_perm[ab + 1], x, y - 1, z - 1), Grad(_perm[bb + 1], x - 1, y - 1, z - 1))));

        return res;
    }

    /// <summary>2D Perlin noise (a slice of the 3D field at z = 0).</summary>
    public double Sample(double x, double y) => Sample(x, y, 0);

    /// <summary>
    /// Fractal Brownian motion: layered noise across several octaves for richer detail.
    /// </summary>
    public double Fractal(double x, double y, double z, int octaves = 4, double lacunarity = 2.0, double gain = 0.5)
    {
        double sum = 0;
        double amplitude = 1;
        double frequency = 1;
        double norm = 0;
        for (int i = 0; i < octaves; i++)
        {
            sum += amplitude * Sample(x * frequency, y * frequency, z * frequency);
            norm += amplitude;
            amplitude *= gain;
            frequency *= lacunarity;
        }
        return norm > 0 ? sum / norm : 0;
    }
}
