using System;
using System.Collections.Generic;

namespace Kallista.Exhibits.GpuSinnet;

/// <summary>A knotted node on a cord: position, a depth used to resolve over/under, and the
/// rotation the cord has accumulated by this point (in turns).</summary>
public struct CordNode
{
    public float X, Y, Z, T;
    public CordNode(float x, float y, float z, float t) { X = x; Y = y; Z = z; T = t; }
}

/// <summary>A piece of hardware the cords hang from or pass over.</summary>
public sealed class Woodwork
{
    public readonly List<CordNode> Path = new();
    public float Radius = 0.028f;
}

public enum Band { Net, Spiral, ChevronDown, ChevronUp, Diamond, Bar }

/// <summary>
/// The grammar of knots. Macramé has a tiny alphabet — the square knot, the half knot, the
/// double half hitch — and every pattern ever tied is a sentence in it. Each knot is a braid
/// generator: it decides which cord passes in front of which, and how the cords are permuted.
/// The deep fact the craft turns on is cancellation versus accumulation — a square knot is two
/// half knots of <i>opposite</i> handedness, so the twist cancels and the knot lies flat; repeat
/// the same half knot instead and the rotation accumulates into a spiral. A diamond is a
/// permutation followed by its inverse. This class walks a composed pattern down the panel,
/// permuting cords between slots and laying out the cord paths that result.
/// </summary>
public sealed class SinnetPattern
{
    public const int Cords = 24;

    // The frame is part of the composition, so its proportions belong to the panel, not the app.
    public readonly float Dx;
    public readonly float BarY;
    public readonly float BottomY;
    public readonly float CordRadius;
    public readonly int Format;
    private readonly float _s;

    private readonly float KnotH;      // vertical extent of one square knot
    private readonly float HalfH;      // one half knot of a spiral sinnet
    private readonly float ChevH;      // one diagonal hitch band

    public readonly List<CordNode>[] Paths = new List<CordNode>[Cords];
    public readonly float[] Tone = new float[Cords];
    public readonly int[] Dye = new int[Cords];
    /// <summary>Node index at which each cord stops being knotted and hangs free.</summary>
    public readonly int[] FringeStart = new int[Cords];
    public readonly List<string> Recipe = new();
    public readonly List<Woodwork> Hardware = new();

    /// <summary>What the finished panel is called, once it has been tied.</summary>
    public string Caption = "";

    // A scene is named, not described. Each archetype keeps its own pool of titles.
    private static readonly string[][] Captions =
    {
        new[] // king
        {
            "A Man Beseeches His King",
            "The King Receives and Hears",
            "An Argument is Brought to Court",
            "The Petition, Long Prepared",
            "He Waits to be Recognised",
            "The Distance a Request Must Travel",
        },
        new[] // lovers
        {
            "A Quarrel is Mended",
            "Every Day a Delight",
            "The Braid of Family",
            "Two Who Arrived Separately",
            "They Keep the Same Hours",
            "What Was Divided is Bound",
        },
        new[] // quest
        {
            "An Inheritance of Turns",
            "The Elder Parts With the Map",
            "She is Told Where to Begin",
            "What Was Carried, Handed Down",
            "The Old Road is Given Away",
        },
        new[] // warrior
        {
            "One Stands Between",
            "The Shield is Wider Than the Child",
            "Nothing Passes Here",
            "He Takes the Weight",
            "The Watch is Kept Till Morning",
        },
        new[] // mother
        {
            "Held Within",
            "She Makes a Room of Herself",
            "Sleep Inside the Circle",
            "The Small One, Enclosed",
            "What Surrounds, Protects",
        },
    };

    // The king scene is the only one with an outcome, because it is the only one
    // where anything is being asked for.
    private static readonly string[] Accord =
    {
        "The King is Made an Ally",
        "An Accord is Struck",
        "He is Answered, and Bound To",
        "The Long Approach is Repaid",
    };

    private readonly int[] _slotCord = new int[Cords];   // which cord sits in each slot
    private readonly int[] _cordSlot = new int[Cords];
    private readonly float[] _twist = new float[Cords];  // turns accumulated so far, per cord
    private readonly Random _rng;
    private float _y;

    public static float SlotXFor(float dx, int slot) => (slot - (Cords - 1) * 0.5f) * dx;

    public float SlotX(int slot) => (slot - (Cords - 1) * 0.5f) * Dx;

    /// <summary>How far down the panel the work has reached.</summary>
    public float Y => _y;

    public SinnetPattern(Random rng, int dyeMode, int format = 0)
    {
        _rng = rng;
        Format = format;
        // 0 portrait (tall, for hierarchy), 1 panel, 2 landscape (wide, for things side by side)
        (Dx, BarY, BottomY) = format switch
        {
            1 => (0.058f, 0.74f, -0.66f),
            2 => (0.070f, 0.58f, -0.44f),
            _ => (0.046f, 0.90f, -0.80f),
        };
        _s = Dx / 0.052f;
        KnotH = 0.078f * _s;
        HalfH = 0.042f * _s;
        ChevH = 0.150f * _s;
        CordRadius = Dx * 0.200f;

        for (int i = 0; i < Cords; i++)
        {
            Paths[i] = new List<CordNode>(256);
            _slotCord[i] = i;
            _cordSlot[i] = i;
            Tone[i] = 0.35f + (float)_rng.NextDouble() * 0.65f;
            Dye[i] = dyeMode switch
            {
                1 => (i / 2) % 3 == 0 ? 1 : 0,           // banded pairs
                2 => (i < 6 || i >= Cords - 6) ? 1 : 0,  // dyed edges
                _ => 0,
            };
        }
    }

    private void Emit(int cord, float x, float y, float z) => Paths[cord].Add(new CordNode(x, y, z, _twist[cord]));

    private void EmitT(int cord, float x, float y, float z, float twist) => Paths[cord].Add(new CordNode(x, y, z, twist));

    /// <summary>Mount every pair of cords over the bar with a lark's head.</summary>
    public void Mount(int form = 0)
    {
        float halfW = SlotX(Cords - 1) + 0.10f;
        switch (form)
        {
            case 1: MountHoop(halfW); return;
            case 2: MountTwinBars(halfW); return;
        }

        AddRod(-halfW, BarY, halfW, BarY, 0.028f);
        for (int slot = 0; slot < Cords; slot++) LarksHead(slot, BarY);
        _y = BarY - 0.070f;
    }

    private void AddRod(float x0, float y0, float x1, float y1, float r)
    {
        var w = new Woodwork { Radius = r };
        for (int i = 0; i < 12; i++)
        {
            float u = i / 11f;
            w.Path.Add(new CordNode(x0 + (x1 - x0) * u, y0 + (y1 - y0) * u, 0.45f, 0f));
        }
        Hardware.Add(w);
    }

    /// <summary>The fold around the bar: the turn sits behind it, the ends come down in front.</summary>
    private void LarksHead(int slot, float top)
    {
        int cord = _slotCord[slot];
        float x = SlotX(slot);
        float xin = SlotX((slot & 1) == 0 ? slot + 1 : slot - 1);
        float xm = (x + xin) * 0.5f;
        Emit(cord, xm, top + 0.022f, -0.6f);
        Emit(cord, xm + (x - xm) * 0.30f, top + 0.004f, -0.5f);
        Emit(cord, xm + (x - xm) * 0.72f, top - 0.020f, 1.0f);
        Emit(cord, x, top - 0.044f, 0.5f);
    }

    /// <summary>A ring the cords hang inside; the outer cords start far lower than the centre.</summary>
    private void MountHoop(float halfW)
    {
        const float R = 0.78f;
        float cy = BarY - R;
        // the cords hang from the top of the ring and fall in front of its lower arc, so the
        // upper arc sits in front (hiding each lark's head) and the lower arc behind
        for (int half = 0; half < 2; half++)
        {
            var arcPath = new Woodwork { Radius = 0.020f };
            float a0 = half == 0 ? 0f : MathF.PI;
            for (int i = 0; i <= 40; i++)
            {
                float a = a0 + i / 40f * MathF.PI;
                arcPath.Path.Add(new CordNode(R * MathF.Cos(a), cy + R * MathF.Sin(a), half == 0 ? 0.45f : -0.9f, 0f));
            }
            Hardware.Add(arcPath);
        }

        float lowest = float.MaxValue;
        for (int slot = 0; slot < Cords; slot++)
        {
            float x = SlotX(slot);
            float top = cy + MathF.Sqrt(MathF.Max(0f, R * R - x * x));
            LarksHead(slot, top);
            lowest = MathF.Min(lowest, top - 0.044f);
        }
        // run every cord down to a common line so the first band can be level
        for (int slot = 0; slot < Cords; slot++)
            Emit(_slotCord[slot], SlotX(slot), lowest - 0.030f, 0f);
        _y = lowest - 0.030f;
    }

    /// <summary>Two rods at different heights, parted at the centre.</summary>
    private void MountTwinBars(float halfW)
    {
        float drop = 0.055f + (float)_rng.NextDouble() * 0.05f;
        bool leftHigh = _rng.NextDouble() < 0.5;
        float yL = leftHigh ? BarY : BarY - drop;
        float yR = leftHigh ? BarY - drop : BarY;
        AddRod(-halfW, yL, -0.03f, yL, 0.026f);
        AddRod(0.03f, yR, halfW, yR, 0.026f);

        int mid = Cords / 2;
        float lowest = float.MaxValue;
        for (int slot = 0; slot < Cords; slot++)
        {
            float top = slot < mid ? yL : yR;
            LarksHead(slot, top);
            lowest = MathF.Min(lowest, top - 0.044f);
        }
        for (int slot = 0; slot < Cords; slot++)
            Emit(_slotCord[slot], SlotX(slot), lowest - 0.030f, 0f);
        _y = lowest - 0.030f;
    }

    /// <summary>A rod set into the middle of the work; the cords pass behind it.</summary>
    public void Dowel()
    {
        Recipe.Add("dowel");
        float halfW = SlotX(Cords - 1) + 0.075f;
        float y = _y - 0.030f;
        var w = new Woodwork { Radius = 0.024f };
        for (int i = 0; i < 12; i++)
        {
            float u = i / 11f;
            w.Path.Add(new CordNode(-halfW + 2f * halfW * u, y, 1.6f, 0f));
        }
        Hardware.Add(w);
        Straight(0.060f, 2);
    }

    /// <summary>Run every cord straight down by h (used for gaps between bands).</summary>
    public void Straight(float h, int steps = 2)
    {
        h = MathF.Max(0f, h);
        if (h <= 1e-5f) return;
        for (int s = 1; s <= steps; s++)
        {
            float y = _y - h * s / steps;
            for (int slot = 0; slot < Cords; slot++) Emit(_slotCord[slot], SlotX(slot), y, 0f);
        }
        _y -= h;
    }

    // ---- The alphabet ----

    /// <summary>
    /// A square knot on four slots: the outer working cords each make one pass in front and one
    /// behind the two fillers, and finish on the side they started — the twists cancel, so it
    /// lies flat and shows two shoulders.
    /// </summary>
    private void SquareKnot(int s, float yTop, float h)
    {
        int cl = _slotCord[s], cr = _slotCord[s + 3];
        int f1 = _slotCord[s + 1], f2 = _slotCord[s + 2];
        float xl = SlotX(s), xr = SlotX(s + 3);
        float xf1 = SlotX(s + 1), xf2 = SlotX(s + 2);
        float cx = (xl + xr) * 0.5f;

        const int Steps = 9;
        for (int k = 1; k <= Steps; k++)
        {
            float t = k / (float)Steps;
            float y = yTop - h * t;
            // the four cords draw together into the knot and splay out again below it
            float conv = MathF.Sin(t * MathF.PI);
            Emit(f1, xf1 + (cx - xf1) * (0.30f + 0.62f * conv), y, -0.15f);
            Emit(f2, xf2 + (cx - xf2) * (0.30f + 0.62f * conv), y, -0.15f);

            // each worker crosses front on one half and back on the other
            float u = t < 0.5f ? t * 2f : (t - 0.5f) * 2f;
            float e = u * u * (3f - 2f * u);
            float zf = 1.0f, zb = -1.0f;
            float xa, xb;
            if (t < 0.5f) { xa = xl + (xr - xl) * e; xb = xr + (xl - xr) * e; }
            else { xa = xr + (xl - xr) * e; xb = xl + (xr - xl) * e; }
            xa += (cx - xa) * conv * 0.58f;
            xb += (cx - xb) * conv * 0.58f;
            // half a turn out and half a turn back: the twist cancels, which is why it lies flat
            float bump = (t < 0.5f ? t : 1f - t) * 1.0f;
            EmitT(cl, xa, y, t < 0.5f ? zf : zb, _twist[cl] + bump);
            EmitT(cr, xb, y, t < 0.5f ? zb : zf, _twist[cr] - bump);
        }
    }

    /// <summary>
    /// A half knot: the same crossing as the first half of a square knot, but never undone, so the
    /// working cords swap sides. Repeat it and the rotation accumulates — the pair winds around the
    /// core cords as a double helix, which is exactly what a spiral sinnet is.
    /// </summary>
    private void SpiralSinnet(int s, float yTop, int knots)
    {
        int cl = _slotCord[s], cr = _slotCord[s + 3];
        int f1 = _slotCord[s + 1], f2 = _slotCord[s + 2];
        float xl = SlotX(s), xr = SlotX(s + 3);
        float xf1 = SlotX(s + 1), xf2 = SlotX(s + 2);
        float cx = (xl + xr) * 0.5f;
        float radius = (xr - xl) * 0.5f * 0.72f;
        float h = knots * HalfH;

        int steps = knots * 7;
        for (int k = 1; k <= steps; k++)
        {
            float t = k / (float)steps;
            float y = yTop - h * t;
            // the two working cords are half a turn apart and wind together down the core
            float phi = t * knots * MathF.PI;
            float ramp = MathF.Min(1f, MathF.Min(t, 1f - t) * 9f);   // ease in and out of the sinnet
            float r = radius * ramp;
            // nothing cancels here, so the rotation keeps adding up
            float turns = t * knots * 0.5f;
            EmitT(cl, cx + r * MathF.Cos(phi), y, MathF.Sin(phi) * ramp, _twist[cl] + turns);
            EmitT(cr, cx - r * MathF.Cos(phi), y, -MathF.Sin(phi) * ramp, _twist[cr] + turns);
            // the fillers are the core the workers wrap around
            float pull = 0.30f + 0.55f * ramp;
            Emit(f1, xf1 + (cx - xf1) * pull, y, -0.25f);
            Emit(f2, xf2 + (cx - xf2) * pull, y, -0.25f);
        }
        if ((knots & 1) != 0)
        {
            (_slotCord[s], _slotCord[s + 3]) = (_slotCord[s + 3], _slotCord[s]);
            _cordSlot[_slotCord[s]] = s;
            _cordSlot[_slotCord[s + 3]] = s + 3;
        }
        _twist[cl] += knots * 0.5f;
        _twist[cr] += knots * 0.5f;
    }

    /// <summary>Slots a band is allowed to work on. A group is tied only if all four are free.</summary>
    public static bool[] Mask(params (int lo, int hi)[] runs)
    {
        var m = new bool[Cords];
        foreach (var (lo, hi) in runs)
            for (int i = Math.Max(0, lo); i <= Math.Min(Cords - 1, hi); i++) m[i] = true;
        return m;
    }

    public static bool[] MaskAll() => Mask((0, Cords - 1));

    /// <summary>A row of square knots on groups of four, tying only where the mask allows.</summary>
    public void SquareRow(int offset, bool[] active)
    {
        float yTop = _y;
        var knotted = new bool[Cords];
        for (int s = offset; s + 3 < Cords; s += 4)
        {
            if (!(active[s] && active[s + 1] && active[s + 2] && active[s + 3])) continue;
            SquareKnot(s, yTop, KnotH);
            for (int j = 0; j < 4; j++) knotted[s + j] = true;
        }
        for (int slot = 0; slot < Cords; slot++)
        {
            if (knotted[slot]) continue;
            for (int k = 1; k <= 3; k++) Emit(_slotCord[slot], SlotX(slot), yTop - KnotH * k / 3f, 0f);
        }
        _y = yTop - KnotH;
    }

    /// <summary>Alternating square knots — the classic net, each row offset by two slots.</summary>
    public void Net(int rows, float gap, bool[] active)
    {
        Recipe.Add($"net×{rows}");
        for (int r = 0; r < rows; r++)
        {
            SquareRow((r & 1) == 0 ? 0 : 2, active);
            Straight(gap, 2);
        }
    }

    public void Net(int rows, float gap = 0.075f) => Net(rows, gap, MaskAll());

    /// <summary>Columns of half knots — rotation accumulates and the sinnets wind into helices.</summary>
    public void Spiral(int knots, bool[] active)
    {
        Recipe.Add($"spiral×{knots}");
        float yTop = _y;
        float h = knots * HalfH;
        var spun = new bool[Cords];
        for (int s = 0; s + 3 < Cords; s += 4)
        {
            if (!(active[s] && active[s + 1] && active[s + 2] && active[s + 3])) continue;
            SpiralSinnet(s, yTop, knots);
            for (int j = 0; j < 4; j++) spun[s + j] = true;
        }
        int steps = Math.Max(2, knots);
        for (int slot = 0; slot < Cords; slot++)
        {
            if (spun[slot]) continue;
            for (int k = 1; k <= steps; k++) Emit(_slotCord[slot], SlotX(slot), yTop - h * k / steps, 0f);
        }
        _y = yTop - h;
    }

    public void Spiral(int knots) => Spiral(knots, MaskAll());

    /// <summary>
    /// A gathering knot: a run of cords is drawn into a tight bundle, bound with a wrapped coil,
    /// and let out again below. This is the knot that pulls an open composition together.
    /// </summary>
    public void Gather(int lo, int hi, float h = 0.20f)
    {
        Recipe.Add($"gather[{lo}..{hi}]");
        float yTop = _y;
        float xlo = SlotX(lo), xhi = SlotX(hi);
        float cx = (xlo + xhi) * 0.5f;
        int wrapper = _slotCord[lo];
        int turns = 5;

        const int Steps = 26;
        for (int k = 1; k <= Steps; k++)
        {
            float t = k / (float)Steps;
            // draw in, hold bound, then let out
            float conv = t < 0.30f ? Smooth(t / 0.30f) * 0.88f
                       : (t < 0.70f ? 0.88f : 0.88f * (1f - Smooth((t - 0.70f) / 0.30f)));
            float y = yTop - h * t;
            float bundleR = (xhi - xlo) * 0.5f * (1f - conv) + 0.016f;

            for (int slot = 0; slot < Cords; slot++)
            {
                int cord = _slotCord[slot];
                if (slot < lo || slot > hi) { Emit(cord, SlotX(slot), y, 0f); continue; }
                if (cord == wrapper) continue;
                float x = SlotX(slot);
                Emit(cord, x + (cx - x) * conv, y, -0.3f);
            }

            // the wrapping cord binds the bundle with a few tight turns
            if (t >= 0.30f && t <= 0.70f)
            {
                float u = (t - 0.30f) / 0.40f;
                float phi = u * turns * MathF.PI * 2f;
                EmitT(wrapper, cx + (bundleR + 0.004f) * MathF.Cos(phi), y, MathF.Sin(phi) * 1.1f, _twist[wrapper] + u * turns);
            }
            else
            {
                float x = SlotX(lo);
                Emit(wrapper, x + (cx - x) * conv, y, 0.2f);
            }
        }
        _twist[wrapper] += turns;
        _y = yTop - h;
    }

    private static float Smooth(float t) { t = Math.Clamp(t, 0f, 1f); return t * t * (3f - 2f * t); }

    private static float Lerp(float a, float b, float t) => a + (b - a) * Math.Clamp(t, 0f, 1f);

    private int _lastPick = -1;

    private float Room(float reserve) => _y - (BottomY + reserve);

    private static (int lo, int hi) Extent(bool[] m)
    {
        int lo = -1, hi = -1;
        for (int i = 0; i < Cords; i++) if (m[i]) { if (lo < 0) lo = i; hi = i; }
        return lo < 0 ? (0, Cords - 1) : (lo, hi);
    }

    private static int Runs(bool[] m)
    {
        int n = 0;
        for (int i = 0; i < Cords; i++) if (m[i] && (i == 0 || !m[i - 1])) n++;
        return n;
    }

    private static bool IsFull(bool[] m)
    {
        for (int i = 0; i < Cords; i++) if (!m[i]) return false;
        return true;
    }

    /// <summary>Tie one motif that fits the room left, within the given slots.</summary>
    private void BandIn(Random rng, bool[] mask, float d, float room)
    {
        bool full = IsFull(mask);
        bool contiguous = Runs(mask) == 1;
        var (lo, hi) = Extent(mask);
        float netGap = Lerp(0.11f, 0.055f, d);

        Span<int> fits = stackalloc int[6];
        int n = 0;
        fits[n++] = 0;
        if (room > HalfH * 4f) fits[n++] = 1;
        if (room > KnotH * 2f + 0.05f) fits[n++] = 2;
        if (contiguous && room > 0.14f) fits[n++] = 3;
        if (full && room > 0.20f) fits[n++] = 4;
        if (full && room > 0.48f) fits[n++] = 5;

        int pick, tries = 0;
        do { pick = fits[rng.Next(n)]; } while (n > 1 && pick == _lastPick && tries++ < 4);
        _lastPick = pick;

        switch (pick)
        {
            case 0:
                int maxRows = Math.Max(1, (int)(room / (KnotH + netGap)));
                Net(Math.Min(1 + rng.Next(1 + (int)(d * 3f)), maxRows), netGap, mask);
                break;
            case 1:
                int maxKnots = Math.Max(3, (int)(room / HalfH));
                Spiral(Math.Min(5 + rng.Next(8), maxKnots), mask);
                break;
            case 2: Bar(mask); break;
            case 3: Gather(lo, hi, MathF.Min(Lerp(0.24f, 0.15f, d), room)); break;
            case 4: Chevron(rng.NextDouble() < 0.5); break;
            default: Diamond(rng.NextDouble() < 0.7); break;
        }
    }

    /// <summary>Build up one subject: several bands worked in the same slots.</summary>
    private void TieMass(Random rng, bool[] mask, int bands, float d, float reserve)
    {
        for (int i = 0; i < bands; i++)
        {
            float room = Room(reserve);
            if (room < 0.12f) return;
            BandIn(rng, mask, d, room);
            Straight(MathF.Min(Lerp(0.10f, 0.035f, d), MathF.Max(0f, Room(reserve))), 2);
        }
    }

    private void Silence(float h) => Straight(MathF.Min(h, MathF.Max(0f, Room(0.14f))), 3);

    /// <summary>
    /// The director. A panel is not a stack of bands but a scene: a dominant subject and a
    /// secondary one, held in a relationship the archetype names. The archetype fixes who is
    /// above, who is wider, how far apart they stand, and what passes between them.
    /// </summary>
    public static SinnetPattern Compose(Random rng, float density, int patternMode, int dyeMode, int archetype = 0, int mount = 0, int format = 0)
    {
        var arc = archetype == 0 ? 1 + rng.Next(5) : archetype;

        // Hierarchy wants height; two subjects side by side want width; enclosure wants neither.
        int fmt = format > 0 ? format - 1 : arc switch
        {
            1 => 0,                                   // king: the drop is the deference
            2 => rng.NextDouble() < 0.7 ? 2 : 1,      // lovers: room to stand abreast
            3 => 0,                                   // quest: the gift descends
            4 => 1,
            _ => rng.NextDouble() < 0.5 ? 1 : 2,      // mother: enclosure has no preferred axis
        };

        var pat = new SinnetPattern(rng, dyeMode, fmt);
        float d = Math.Clamp(density, 0f, 1f);

        // the hardware can echo the scene: a ring encloses, two parted rods suit two subjects
        int form = mount > 0 ? mount - 1
                 : arc == 5 && rng.NextDouble() < 0.55 ? 1
                 : arc == 2 && rng.NextDouble() < 0.50 ? 2
                 : rng.NextDouble() < 0.20 ? 1 + rng.Next(2) : 0;
        pat.Mount(form);
        pat.Straight(0.030f);

        if (patternMode != 0)
        {
            int guard = 0;
            while (guard++ < 8 && pat.Room(0.26f) >= 0.42f)
            {
                switch (patternMode)
                {
                    case 1: pat.Net(3); break;
                    case 2: pat.Spiral(9); break;
                    case 3: pat.Chevron((guard & 1) == 1); break;
                    default: pat.Diamond(true); break;
                }
                pat.Straight(Lerp(0.14f, 0.030f, d));
            }
            pat.Fringe(rng.Next(4));
            pat.Caption = "";
            return pat;
        }

        int cut;
        switch (arc)
        {
            case 2:   // Lovers: two equal masses side by side, mirrored, joined below
            {
                pat.Recipe.Add("lovers");
                var pair = Mask((0, 7), (16, 23));
                pat.TieMass(rng, pair, 3, d, 0.34f);
                pat.Silence(Lerp(0.14f, 0.06f, d));
                if (pat.Room(0.12f) > 0.16f) pat.Gather(0, Cords - 1, 0.17f);   // the joining
                cut = 1;
                break;
            }
            case 3:   // Quest-giver and adventurer: the gift descends, and it is the twist itself
            {
                pat.Recipe.Add("quest");
                var giver = Mask((0, 15));
                var heir = Mask((8, 15));
                int knots = Math.Min(10, Math.Max(4, (int)(pat.Room(0.60f) / pat.HalfH)));
                if (knots >= 4) pat.Spiral(knots, giver);
                pat.Silence(Lerp(0.16f, 0.07f, d));
                pat.TieMass(rng, giver, 1, d, 0.46f);
                pat.Silence(Lerp(0.26f, 0.13f, d));
                pat.TieMass(rng, heir, 1, d, 0.12f);
                cut = 3;
                break;
            }
            case 4:   // Warrior and protected: the small one above, the wide one beneath, bearing
            {
                pat.Recipe.Add("warrior");
                var kept = Mask((8, 15));
                pat.TieMass(rng, kept, 2, d, 0.40f);
                if (rng.NextDouble() < 0.30 && pat.Room(0.30f) > 0.12f) pat.Dowel();
                pat.Silence(Lerp(0.16f, 0.07f, d));
                if (pat.Room(0.12f) > 0.18f) pat.Gather(4, 19, 0.19f);          // the shield
                cut = 2;
                break;
            }
            case 5:   // Mother and child: not adjacent but enclosing
            {
                pat.Recipe.Add("mother");
                pat.Silence(Lerp(0.12f, 0.05f, d));
                if (pat.Room(0.20f) > 0.46f) pat.Diamond(true, Mask((8, 15)));
                else pat.TieMass(rng, MaskAll(), 1, d, 0.20f);
                pat.Silence(Lerp(0.16f, 0.07f, d));
                pat.TieMass(rng, Mask((8, 15)), 1, d, 0.12f);
                cut = 3;
                break;
            }
            default:  // Supplicant and king: the distance between them is the deference
            {
                pat.Recipe.Add("king");
                var king = Mask((4, 19));
                bool onLeft = rng.NextDouble() < 0.5;
                var supplicant = onLeft ? Mask((0, 7)) : Mask((16, 23));

                // The second act. Whether the appeal is granted has to be settled
                // before the supplicant is tied, because a mass expands to fill
                // whatever it is given and would otherwise leave no room for its own
                // outcome.
                bool accord = rng.NextDouble() < 0.38;

                pat.TieMass(rng, king, 3, d, 0.52f);
                if (rng.NextDouble() < 0.30 && pat.Room(0.34f) > 0.12f) pat.Dowel();
                pat.Silence(Lerp(0.30f, 0.16f, d));
                pat.TieMass(rng, supplicant, 1, d, accord ? 0.34f : 0.12f);

                // What must NOT happen here is that the gradient collapses: he is
                // made an ally, not made an equal, and he is still a king. So the
                // masses keep their sizes and the silence between them is left
                // exactly as wide as it was -- that distance is what obliged the
                // supplicant to use words in the first place, and an accord does not
                // repeal it. The only thing that changes is that something now
                // crosses it. The binding is anchored on the supplicant's side and
                // reaches in, because the petition travelled and the king did not.
                if (accord && pat.Room(0.10f) > 0.15f)
                {
                    pat.Recipe.Add("accord");
                    if (onLeft) pat.Gather(0, 15, 0.15f);
                    else pat.Gather(8, 23, 0.15f);
                    pat.Caption = Accord[rng.Next(Accord.Length)];
                }

                cut = 0;
                break;
            }
        }

        pat.Fringe(cut);
        if (pat.Caption.Length == 0)
        {
            int pool = Math.Clamp(arc - 1, 0, Captions.Length - 1);
            pat.Caption = Captions[pool][rng.Next(Captions[pool].Length)];
        }
        return pat;
    }

    /// <summary>
    /// A band of diagonal double half hitches. One cord from each half is pulled across as the
    /// holding cord and every cord it meets is hitched onto it, which rotates the slots of that
    /// half by one — the rib you see is a permutation made visible.
    /// </summary>
    public void Chevron(bool outward)
    {
        Recipe.Add(outward ? "chevron∧" : "chevron∨");
        int c = Cords / 2;
        float yTop = _y, h = ChevH;
        int lFrom = outward ? c - 1 : 0, lTo = outward ? 0 : c - 1;
        int rFrom = outward ? c : Cords - 1, rTo = outward ? Cords - 1 : c;
        int holdL = _slotCord[lFrom], holdR = _slotCord[rFrom];

        const int Steps = 10;
        for (int k = 1; k <= Steps; k++)
        {
            float t = k / (float)Steps;
            float y = yTop - h * t;
            Emit(holdL, SlotX(lFrom) + (SlotX(lTo) - SlotX(lFrom)) * t, y, 1.0f);
            Emit(holdR, SlotX(rFrom) + (SlotX(rTo) - SlotX(rFrom)) * t, y, 1.0f);
        }

        // every other cord shifts one slot toward where the holding cord vacated,
        // ducking behind the rib with a small hitch bump as it crosses.
        for (int slot = 0; slot < Cords; slot++)
        {
            if (slot == lFrom || slot == rFrom) continue;
            int cord = _slotCord[slot];
            bool left = slot < c;
            int dest = left ? (outward ? slot + 1 : slot - 1) : (outward ? slot - 1 : slot + 1);
            dest = Math.Clamp(dest, 0, Cords - 1);
            float x0 = SlotX(slot), x1 = SlotX(dest);
            // where this cord meets the diagonal, in band-fraction
            float hf = left
                ? (slot - lFrom) / (float)(lTo - lFrom == 0 ? 1 : lTo - lFrom)
                : (slot - rFrom) / (float)(rTo - rFrom == 0 ? 1 : rTo - rFrom);
            hf = Math.Clamp(hf, 0.05f, 0.95f);
            for (int k = 1; k <= Steps; k++)
            {
                float t = k / (float)Steps;
                float y = yTop - h * t;
                float e = t * t * (3f - 2f * t);
                float near = MathF.Exp(-40f * (t - hf) * (t - hf));
                float x = x0 + (x1 - x0) * e + near * Dx * 0.22f * (left ? -1f : 1f);
                Emit(cord, x, y, -0.5f - near * 0.4f);
            }
        }

        // apply the rotation
        var next = new int[Cords];
        for (int slot = 0; slot < Cords; slot++)
        {
            if (slot == lFrom) { next[lTo] = holdL; continue; }
            if (slot == rFrom) { next[rTo] = holdR; continue; }
            bool left = slot < c;
            int dest = left ? (outward ? slot + 1 : slot - 1) : (outward ? slot - 1 : slot + 1);
            next[Math.Clamp(dest, 0, Cords - 1)] = _slotCord[slot];
        }
        Array.Copy(next, _slotCord, Cords);
        for (int s = 0; s < Cords; s++) _cordSlot[_slotCord[s]] = s;
        _y = yTop - h;
    }

    /// <summary>A chevron and its mirror: a permutation followed by its inverse, enclosing a diamond.</summary>
    public void Diamond(bool withCentre, bool[]? child = null)
    {
        Recipe.Add("diamond");
        Chevron(true);
        if (withCentre)
        {
            Straight(0.022f, 1);
            SquareRow(0, child ?? Mask((Cords / 2 - 2, Cords / 2 + 1)));
            Straight(0.022f, 1);
        }
        Chevron(false);
    }

    /// <summary>Two dense square-knot rows — a bar that divides the composition.</summary>
    public void Bar(bool[] active)
    {
        Recipe.Add("bar");
        SquareRow(0, active);
        Straight(0.018f, 1);
        SquareRow(2, active);
    }

    /// <summary>Cut the free cords loose below the last knot; they hang and sway from here.</summary>
    public void Fringe(int cutShape)
    {
        Recipe.Add("fringe");
        for (int slot = 0; slot < Cords; slot++) FringeStart[_slotCord[slot]] = Paths[_slotCord[slot]].Count;

        for (int slot = 0; slot < Cords; slot++)
        {
            int cord = _slotCord[slot];
            float x = SlotX(slot);
            float u = slot / (float)(Cords - 1);
            float shape = cutShape switch
            {
                1 => 1f - MathF.Abs(u - 0.5f) * 1.35f,             // V
                2 => 0.45f + MathF.Abs(u - 0.5f) * 1.10f,           // inverted V
                3 => 0.55f + MathF.Sin(u * MathF.PI) * 0.55f,       // arc
                _ => 1f,                                            // straight
            };
            float avail = MathF.Max(0.06f, _y - BottomY);
            float len = Math.Clamp(avail * shape, 0.06f, avail);
            int steps = Math.Max(6, (int)(len / 0.022f));
            float curl = ((float)_rng.NextDouble() - 0.5f) * 0.5f;
            for (int k = 1; k <= steps; k++)
            {
                float t = k / (float)steps;
                float y = _y - len * t;
                Emit(cord, x + curl * Dx * t * t, y, 0f);
            }
        }
    }
}
