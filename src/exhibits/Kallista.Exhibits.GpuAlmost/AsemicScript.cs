using System.Numerics;

namespace Kallista.Exhibits.GpuAlmost;

/// <summary>
/// A hand: the fixed decisions a writer has already made before setting down a
/// single mark. Every glyph in one script is built inside one of these, which is
/// the whole reason a page reads as one language rather than as an argument
/// between several.
/// </summary>
public struct Hand
{
    public float Slant;      // radians of shear; a hand leans one way and keeps leaning
    public float Round;      // 0 angular, 1 round
    public float Asc, Desc;  // ascender height and descender depth, in x-heights
    public float Weight;     // pen half-width, in x-heights
    public float Wobble;     // unsteadiness — no hand is a plotter
    public float Loop;       // how readily terminals curl back
    public float Aspect;     // glyph width over x-height; condensed or open
    public bool Broad;       // broad nib (width from direction) vs pointed (width from pressure)
    public float NibAngle;   // for the broad nib
    public float Join;       // how often glyphs run into their neighbour
}

public sealed class Glyph
{
    public readonly List<Vector2[]> Strokes = new();
    public float Advance;
    public float Frequency;
}

/// <summary>
/// One invented writing system: an alphabet, how often each of its letters is
/// used, and a lexicon of words built from it.
///
/// The lexicon is the load-bearing part. A page of marks that never repeat reads
/// as scribble no matter how beautifully the marks are made, because language is
/// recognised by its redundancy long before it is recognised by its shapes. Give
/// the eye a short word it has already seen four times on this page and it will
/// insist the page says something.
/// </summary>
public sealed class Script
{
    public Hand H;
    public Glyph[] Alphabet = Array.Empty<Glyph>();
    public int[][] Lexicon = Array.Empty<int[]>();
    public float[] WordCdf = Array.Empty<float>();
    public int Letters;      // the alphabet proper; the last two glyphs are punctuation
    public int Stop, Pause;

    private const float Xh = 1.0f;

    public static Script Invent(Random rng)
    {
        var s = new Script();
        s.H = new Hand
        {
            Slant = (float)(rng.NextDouble() * rng.NextDouble() * 0.34) * (rng.Next(6) == 0 ? -0.5f : 1f),
            Round = (float)rng.NextDouble(),
            Asc = 1.45f + (float)rng.NextDouble() * 0.85f,
            Desc = 0.35f + (float)rng.NextDouble() * 0.60f,
            Weight = 0.055f + (float)rng.NextDouble() * 0.075f,
            Wobble = 0.012f + (float)rng.NextDouble() * 0.045f,
            Loop = (float)rng.NextDouble(),
            Aspect = 0.52f + (float)rng.NextDouble() * 0.55f,
            Broad = rng.Next(2) == 0,
            NibAngle = 0.5f + (float)rng.NextDouble() * 0.8f,
            Join = (float)(rng.NextDouble() * rng.NextDouble()),
        };

        int n = 19 + rng.Next(11);
        s.Letters = n;
        s.Stop = n;
        s.Pause = n + 1;
        s.Alphabet = new Glyph[n + 2];

        // Real alphabets are not uniform in construction either: a few very simple
        // letters carry most of the traffic, and the elaborate ones are rare.
        var taken = new List<ulong>();
        for (int i = 0; i < n; i++)
        {
            int complexity = i < 5 ? 0 : i < 12 ? 1 : 2;

            // An alphabet whose letters cannot be told apart is not an alphabet, it
            // is a texture. Draw several candidates and keep whichever is least like
            // everything already in the script -- which is a pressure real writing
            // systems are under too, and the reason none of them has two of the same
            // letter.
            Glyph best = null!;
            int bestApart = -1;
            for (int attempt = 0; attempt < 10; attempt++)
            {
                var cand = BuildGlyph(rng, s.H, complexity);
                ulong sig = Signature(cand, s.H);
                int apart = 64;
                foreach (ulong other in taken) apart = Math.Min(apart, Apart(sig, other));
                if (apart > bestApart) { bestApart = apart; best = cand; }
                if (apart >= 12) break;
            }
            taken.Add(Signature(best, s.H));
            s.Alphabet[i] = best;

            // Zipf, but the shallow Zipf that letters actually follow. Too steep an
            // exponent and three glyphs carry the whole page, which does not read as
            // a language with common letters -- it reads as a stutter.
            s.Alphabet[i].Frequency = 1f / MathF.Pow(i + 3.2f, 0.80f);
        }

        float total = 0;
        for (int i = 0; i < n; i++) total += s.Alphabet[i].Frequency;
        for (int i = 0; i < n; i++) s.Alphabet[i].Frequency /= total;

        s.Alphabet[s.Stop] = BuildPoint(rng, s.H, full: true);
        s.Alphabet[s.Pause] = BuildPoint(rng, s.H, full: false);

        s.BuildLexicon(rng);
        return s;
    }

    private void BuildLexicon(Random rng)
    {
        float[] cdf = new float[Letters];
        float acc = 0;
        for (int i = 0; i < Letters; i++) { acc += Alphabet[i].Frequency; cdf[i] = acc; }

        int Letter()
        {
            float u = (float)rng.NextDouble() * acc;
            for (int i = 0; i < cdf.Length; i++) if (u <= cdf[i]) return i;
            return cdf.Length - 1;
        }

        int words = 62 + rng.Next(46);
        Lexicon = new int[words][];
        for (int w = 0; w < words; w++)
        {
            // The commonest words are the shortest. That correlation is present in
            // every natural language and the eye knows it even when the reader does not.
            int len = w < 6 ? 1 + rng.Next(2)
                    : w < 18 ? 2 + rng.Next(2)
                    : 2 + rng.Next(7);
            var word = new int[len];
            for (int i = 0; i < len; i++) word[i] = Letter();
            Lexicon[w] = word;
        }

        // The most frequent word in running English is about one token in fourteen.
        // Anywhere near a fifth and the page stops looking written and starts
        // looking broken.
        WordCdf = new float[words];
        float a = 0;
        for (int i = 0; i < words; i++) { a += 1f / MathF.Pow(i + 5.5f, 1.02f); WordCdf[i] = a; }
        for (int i = 0; i < words; i++) WordCdf[i] /= a;
    }

    public int[] PickWord(Random rng)
    {
        float u = (float)rng.NextDouble();
        for (int i = 0; i < WordCdf.Length; i++) if (u <= WordCdf[i]) return Lexicon[i];
        return Lexicon[^1];
    }

    // ------------------------------------------------------------------ glyphs

    /// <summary>An 8x8 occupancy print of a glyph over its own body, for telling letters apart.</summary>
    public static ulong Signature(Glyph g, in Hand h)
    {
        ulong sig = 0;
        float x0 = -0.1f, x1 = MathF.Max(g.Advance, 0.2f);
        float y0 = -h.Desc - 0.1f, y1 = h.Asc + 0.1f;
        foreach (var stroke in g.Strokes)
            foreach (var p in stroke)
            {
                int cx = (int)((p.X - x0) / (x1 - x0) * 8f);
                int cy = (int)((p.Y - y0) / (y1 - y0) * 8f);
                if ((uint)cx < 8 && (uint)cy < 8) sig |= 1UL << (cy * 8 + cx);
            }
        return sig;
    }

    public static int Apart(ulong a, ulong b) => System.Numerics.BitOperations.PopCount(a ^ b);

    /// <summary>
    /// A stop and a pause, made with the same pen as everything else. Punctuation
    /// is a disproportionately strong signal: it is the visible evidence that the
    /// marks are grouped into utterances rather than merely running on.
    /// </summary>
    private static Glyph BuildPoint(Random rng, Hand h, bool full)
    {
        var g = new Glyph();
        float x = 0.06f;
        if (full)
            g.Strokes.Add(Bez(h, rng, new(x, 0.02f), new(x + 0.03f, 0.10f), new(x + 0.06f, 0.03f), new(x, 0.01f)));
        else
            g.Strokes.Add(Bez(h, rng, new(x + 0.04f, 0.12f), new(x + 0.02f, 0.00f), new(x - 0.04f, -h.Desc * 0.42f)));
        g.Advance = 0.30f;
        g.Frequency = 0f;
        return g;
    }

    private static Vector2[] Bez(Hand h, Random rng, params Vector2[] cp)
    {
        int steps = 5 + cp.Length * 4;
        var pts = new Vector2[steps + 1];
        for (int i = 0; i <= steps; i++)
        {
            float t = (float)i / steps;
            var p = DeCasteljau(cp, t);
            // The hand shakes a little, and the shake is smooth, not per-sample noise.
            float wob = h.Wobble * MathF.Sin(t * 5.3f + cp[0].X * 9.1f) * 0.5f;
            p += new Vector2(wob, wob * 0.6f);
            p.X += p.Y * h.Slant;
            pts[i] = p;
        }
        return pts;
    }

    private static Vector2 DeCasteljau(Vector2[] cp, float t)
    {
        Span<Vector2> b = stackalloc Vector2[cp.Length];
        cp.CopyTo(b);
        for (int k = cp.Length - 1; k > 0; k--)
            for (int i = 0; i < k; i++)
                b[i] = Vector2.Lerp(b[i], b[i + 1], t);
        return b[0];
    }

    private static Glyph BuildGlyph(Random rng, Hand h, int complexity)
    {
        var g = new Glyph();
        float w = h.Aspect;
        float r = h.Round;
        float R() => (float)rng.NextDouble();
        float J(float a) => (R() - 0.5f) * a;

        // Eight skeletons, chosen because between them they cover most of what a
        // latin, cyrillic or arabic letter is doing structurally: a vertical with
        // something attached, a closed counter, a shoulder, a crossing, a mark set
        // apart from the body.
        int form = complexity == 0 ? rng.Next(4) : rng.Next(8);

        // The rhythm of tall and hanging letters against the x-height is one of the
        // strongest cues a page has, and it survives being far too small to resolve:
        // it is most of what you are reading when you identify text across a room.
        float top = R() < 0.52f ? h.Asc : Xh;
        float bot = R() < 0.34f ? -h.Desc : 0f;

        switch (form)
        {
            case 0:   // stem with a bowl — b d p q
            {
                g.Strokes.Add(Bez(h, rng, new(0.06f, top), new(0.06f + J(0.04f), top * 0.45f), new(0.06f, bot)));
                float by = R() < 0.5f ? 0.62f : 0.42f;
                g.Strokes.Add(Bez(h, rng,
                    new(0.06f, by + 0.30f),
                    new(w * (0.55f + r * 0.5f), by + 0.34f),
                    new(w * (0.60f + r * 0.5f), by - 0.28f),
                    new(0.06f, by - 0.32f)));
                break;
            }
            case 1:   // shoulder — n h m r
            {
                g.Strokes.Add(Bez(h, rng, new(0.06f, top), new(0.06f, 0.3f), new(0.06f, bot)));
                g.Strokes.Add(Bez(h, rng,
                    new(0.06f, Xh * 0.55f),
                    new(w * 0.30f, Xh * (0.95f + r * 0.25f)),
                    new(w * 0.86f, Xh * (0.90f + r * 0.2f)),
                    new(w * 0.90f, 0f)));
                break;
            }
            case 2:   // closed counter — o e c
            {
                g.Strokes.Add(Bez(h, rng,
                    new(w * 0.88f, Xh * 0.62f),
                    new(w * 0.90f, Xh * 1.06f),
                    new(0.02f, Xh * 1.04f),
                    new(0.00f, Xh * 0.48f),
                    new(0.02f, -0.04f),
                    new(w * 0.88f, -0.02f),
                    new(w * 0.92f, Xh * (0.24f + r * 0.2f))));
                break;
            }
            case 3:   // cup — u v w
            {
                g.Strokes.Add(Bez(h, rng, new(0.05f, Xh), new(0.02f, Xh * 0.22f), new(w * 0.45f, -0.03f), new(w * 0.80f, Xh * 0.30f)));
                g.Strokes.Add(Bez(h, rng, new(w * 0.86f, Xh + J(0.1f)), new(w * 0.86f, Xh * 0.4f), new(w * 0.88f, bot)));
                break;
            }
            case 4:   // crossing — x k
            {
                g.Strokes.Add(Bez(h, rng, new(0.04f, Xh), new(w * 0.5f, Xh * 0.5f), new(w * 0.90f, bot)));
                g.Strokes.Add(Bez(h, rng, new(w * 0.90f, Xh), new(w * 0.5f, Xh * 0.5f), new(0.04f, bot)));
                break;
            }
            case 5:   // body with a mark set apart — i j and every diacritic ever
            {
                g.Strokes.Add(Bez(h, rng, new(w * 0.4f, Xh * 0.95f), new(w * 0.4f + J(0.05f), Xh * 0.4f), new(w * 0.42f, bot)));
                float my = Xh * (1.35f + R() * 0.35f);
                if (R() < 0.5f)
                    g.Strokes.Add(Bez(h, rng, new(w * 0.30f, my), new(w * 0.55f, my + 0.06f)));
                else
                    g.Strokes.Add(Bez(h, rng, new(w * 0.34f, my), new(w * 0.48f, my + 0.10f), new(w * 0.52f, my - 0.02f)));
                break;
            }
            case 6:   // barred — t f A H
            {
                g.Strokes.Add(Bez(h, rng, new(w * 0.42f, top), new(w * 0.40f, Xh * 0.3f), new(w * (0.46f + h.Loop * 0.3f), bot + 0.05f)));
                float by = Xh * (0.55f + R() * 0.5f);
                g.Strokes.Add(Bez(h, rng, new(0.02f, by), new(w * 0.92f, by + J(0.06f))));
                break;
            }
            default:  // arcade — s z g, the ones that change their mind twice
            {
                g.Strokes.Add(Bez(h, rng,
                    new(w * 0.86f, Xh * (0.86f + r * 0.2f)),
                    new(w * 0.30f, Xh * 1.14f),
                    new(w * 0.10f, Xh * 0.66f),
                    new(w * 0.80f, Xh * 0.40f),
                    new(w * 0.90f, Xh * 0.02f),
                    new(w * 0.14f, bot + 0.04f)));
                break;
            }
        }

        // A terminal that curls is the single cheapest way to make a mark look
        // written rather than drawn.
        if (R() < h.Loop * 0.7f && g.Strokes.Count > 0)
        {
            var last = g.Strokes[^1];
            var end = last[^1];
            var dir = Vector2.Normalize(end - last[^2]);
            var side = new Vector2(-dir.Y, dir.X);
            g.Strokes.Add(Bez(h, rng, end, end + dir * 0.18f + side * 0.10f, end + dir * 0.04f + side * 0.26f));
        }

        g.Advance = w + 0.20f + J(0.06f);
        return g;
    }
}
