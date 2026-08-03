using System.Numerics;

namespace Kallista.Exhibits.GpuAlmost;

/// <summary>One drawn segment of one stroke, already placed on the page.</summary>
public struct Ink
{
    public float X0, Y0, X1, Y1;
    public float W0, W1;
    public float Tone;
    public float Order;   // 0..1 through the writing of the page
    public float Freq;    // how common the letter this belongs to is
}

/// <summary>
/// A written page. The script decides what the marks look like; this decides
/// everything else that makes a page look like a page — margins it respects, a
/// baseline it returns to, words of unequal length, a right edge that is either
/// ragged or justified, paragraphs, and a heading in a more deliberate hand.
///
/// None of that is decoration. A reader identifies a document as a document from
/// across a room, long before any glyph is resolvable, purely from this layer.
/// </summary>
public sealed class Page
{
    public readonly List<Ink> Marks = new();
    public Script Script = null!;
    public string Form = "";

    private const float Left = 0.118f;
    private const float Right = 0.882f;
    private const float Top = 0.885f;
    private const float Bottom = 0.105f;

    public static Page Write(Random rng, Script script, bool specimen)
    {
        var page = new Page { Script = script };
        return specimen ? page.LaySpecimen(rng) : page.LayDocument(rng);
    }

    // ------------------------------------------------------------- a document

    private Page LayDocument(Random rng)
    {
        Form = "document";
        var h = Script.H;
        float xh = 0.0150f + (float)rng.NextDouble() * 0.0060f;
        float lineH = xh * (2.75f + (float)rng.NextDouble() * 1.10f);
        bool justify = rng.Next(3) != 0;
        float order = 0f;
        int sinceStop = 0;

        float y = Top;

        if (rng.Next(4) != 0)
        {
            float hs = xh * (1.55f + (float)rng.NextDouble() * 0.7f);
            var head = new List<int[]>();
            int hw = 2 + rng.Next(3);
            for (int i = 0; i < hw; i++) head.Add(Script.PickWord(rng));

            // A heading is set larger, which means it is the one line that can
            // outrun its own measure. Shrink it until it fits rather than let it
            // walk off both edges of the paper.
            float width = MeasureLine(head, hs, hs * 0.62f);
            float measure = Right - Left;
            if (width > measure) { hs *= measure / width; width = measure; }

            float hx = rng.Next(2) == 0 ? Left : Left + (measure - width) * 0.5f;
            SetLine(head, hx, y, hs, hs * 0.62f, ref order, 1.10f);
            y -= lineH * 2.15f;
            order += 3.0f;
        }

        int paragraphs = 2 + rng.Next(3);
        for (int p = 0; p < paragraphs && y > Bottom + lineH; p++)
        {
            int lines = 3 + rng.Next(7);
            for (int l = 0; l < lines && y > Bottom; l++)
            {
                float indent = (l == 0 && p > 0) ? xh * 1.8f : 0f;
                float x0 = Left + indent;
                float space = xh * (0.50f + h.Aspect * 0.22f);

                // Fill the measure, then decide what to do with what is left over.
                var line = new List<int[]>();
                float used = 0f;
                while (true)
                {
                    var word = Script.PickWord(rng);

                    // Punctuation rides on the end of the word it follows, the way it
                    // does in every writing system that has any.
                    int mark = sinceStop >= 6 && rng.Next(4) == 0 ? Script.Stop
                             : rng.Next(13) == 0 ? Script.Pause
                             : -1;
                    if (mark >= 0)
                    {
                        var w2 = new int[word.Length + 1];
                        word.CopyTo(w2, 0);
                        w2[^1] = mark;
                        word = w2;
                        if (mark == Script.Stop) sinceStop = 0;
                    }
                    sinceStop++;

                    float ww = MeasureWord(word, xh);
                    float need = used + (line.Count > 0 ? space : 0f) + ww;
                    if (line.Count > 0 && x0 + need > Right) break;
                    if (line.Count > 0) used += space;
                    used += ww;
                    line.Add(word);
                    if (line.Count > 22) break;
                }
                if (line.Count == 0) break;

                bool lastOfPara = l == lines - 1;
                float sp = space;
                if (justify && !lastOfPara && line.Count > 1)
                    sp = space + (Right - x0 - used) / (line.Count - 1);

                SetLine(line, x0, y, xh, sp, ref order, 1.0f);
                order += 1.6f;                     // the pause at the end of a line
                y -= lineH;
            }
            y -= lineH * 0.55f;
            order += 2.4f;
        }

        Normalize(order);
        return this;
    }

    // ------------------------------------------------------------- a specimen

    /// <summary>
    /// The alphabet itself, set out as a type specimen. This is the reading that
    /// answers the question the document provokes: it is not a language, but it
    /// does have a finite alphabet, and here it is.
    /// </summary>
    private Page LaySpecimen(Random rng)
    {
        Form = "specimen";
        int n = Script.Alphabet.Length;
        int cols = n <= 20 ? 5 : 6;
        int rows = (n + cols - 1) / cols;

        float cellW = (Right - Left) / cols;
        float cellH = (Top - Bottom) / rows;
        float xh = MathF.Min(cellW, cellH) * 0.42f;
        float order = 0f;

        for (int i = 0; i < n; i++)
        {
            int r = i / cols, c = i % cols;
            var g = Script.Alphabet[i];
            float cx = Left + (c + 0.5f) * cellW;
            float baseline = Top - (r + 0.5f) * cellH - xh * 0.35f;
            float x = cx - g.Advance * xh * 0.5f;
            SetGlyph(g, x, baseline, xh, ref order, 1.0f, i);
            order += 2.2f;
        }

        Normalize(order);
        return this;
    }

    // ---------------------------------------------------------------- setting

    private float MeasureWord(int[] word, float xh)
    {
        float w = 0;
        foreach (int gi in word) w += Script.Alphabet[gi].Advance * xh;
        return w;
    }

    private float MeasureLine(List<int[]> line, float xh, float space)
    {
        float w = 0;
        for (int i = 0; i < line.Count; i++)
        {
            if (i > 0) w += space;
            w += MeasureWord(line[i], xh);
        }
        return w;
    }

    private void SetLine(List<int[]> line, float x, float baseline, float xh, float space, ref float order, float weight)
    {
        // A hand does not hold a baseline exactly, and the drift is slow.
        float drift = MathF.Sin(baseline * 91.7f) * xh * 0.055f;
        float tiltPerEm = MathF.Sin(baseline * 37.3f) * 0.004f;

        foreach (var word in line)
        {
            foreach (int gi in word)
            {
                var g = Script.Alphabet[gi];
                float dy = drift + (x - Left) * tiltPerEm;
                SetGlyph(g, x, baseline + dy, xh, ref order, weight, gi);
                x += g.Advance * xh;
            }
            x += space;
            order += 0.7f;                          // the pause between words
        }
    }

    private void SetGlyph(Glyph g, float x, float baseline, float xh, ref float order, float weight, int index)
    {
        var h = Script.H;
        float freq = g.Frequency;

        foreach (var stroke in g.Strokes)
        {
            float len = 0;
            for (int i = 1; i < stroke.Length; i++) len += Vector2.Distance(stroke[i - 1], stroke[i]);

            for (int i = 1; i < stroke.Length; i++)
            {
                Vector2 a = stroke[i - 1], b = stroke[i];
                float t0 = (i - 1) / (float)(stroke.Length - 1);
                float t1 = i / (float)(stroke.Length - 1);

                Marks.Add(new Ink
                {
                    X0 = x + a.X * xh,
                    Y0 = baseline + a.Y * xh,
                    X1 = x + b.X * xh,
                    Y1 = baseline + b.Y * xh,
                    W0 = PenWidth(h, a, b, t0) * xh * weight,
                    W1 = PenWidth(h, a, b, t1) * xh * weight,
                    Tone = 0.72f + 0.28f * MathF.Abs(MathF.Sin(index * 2.39f + baseline * 53f)),
                    Order = order + len * t0,
                    Freq = freq,
                });
            }
            order += len + 0.35f;                   // the pen lifts between strokes
        }
    }

    /// <summary>
    /// How wide the mark is at this point. A broad nib is wide across its own
    /// angle and vanishes along it, which is why calligraphy has thick and thin
    /// in fixed directions; a pointed pen is wide when it is pushed, which is why
    /// copperplate has thick downstrokes. They are different instruments and the
    /// difference is the most legible thing about a hand.
    /// </summary>
    private static float PenWidth(in Hand h, Vector2 a, Vector2 b, float t)
    {
        Vector2 d = b - a;
        float l = d.Length();
        if (l < 1e-6f) return h.Weight * 0.5f;
        d /= l;

        float w;
        if (h.Broad)
        {
            float across = MathF.Abs(d.X * MathF.Sin(h.NibAngle) - d.Y * MathF.Cos(h.NibAngle));
            w = h.Weight * (0.20f + 0.95f * across);
        }
        else
        {
            float push = Math.Clamp(-d.Y, 0f, 1f);
            w = h.Weight * (0.34f + 0.85f * push);
        }

        // The pen lands and lifts; neither happens at full width.
        float ends = MathF.Min(1f, 0.45f + 3.2f * MathF.Min(t, 1f - t));
        return MathF.Max(w * ends, h.Weight * 0.14f);
    }

    private void Normalize(float total)
    {
        if (total <= 0) total = 1;
        for (int i = 0; i < Marks.Count; i++)
        {
            var m = Marks[i];
            m.Order /= total;
            Marks[i] = m;
        }
    }
}
