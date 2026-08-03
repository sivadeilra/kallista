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
    public const float Dx = 0.052f;
    public const float BarY = 0.86f;
    public const float BottomY = -0.94f;

    private const float KnotH = 0.078f;      // vertical extent of one square knot
    private const float HalfH = 0.042f;      // one half knot of a spiral sinnet
    private const float ChevH = 0.150f;      // one diagonal hitch band

    public readonly List<CordNode>[] Paths = new List<CordNode>[Cords];
    public readonly float[] Tone = new float[Cords];
    public readonly int[] Dye = new int[Cords];
    /// <summary>Node index at which each cord stops being knotted and hangs free.</summary>
    public readonly int[] FringeStart = new int[Cords];
    public readonly List<string> Recipe = new();

    private readonly int[] _slotCord = new int[Cords];   // which cord sits in each slot
    private readonly int[] _cordSlot = new int[Cords];
    private readonly float[] _twist = new float[Cords];  // turns accumulated so far, per cord
    private readonly Random _rng;
    private float _y;

    public static float SlotX(int slot) => (slot - (Cords - 1) * 0.5f) * Dx;

    /// <summary>How far down the panel the work has reached.</summary>
    public float Y => _y;

    public SinnetPattern(Random rng, int dyeMode)
    {
        _rng = rng;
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
    public void Mount()
    {
        _y = BarY;
        for (int slot = 0; slot < Cords; slot++)
        {
            int cord = _slotCord[slot];
            float x = SlotX(slot);
            // the fold over the bar, then a short splay down to the working slot
            float xin = SlotX((slot & 1) == 0 ? slot + 1 : slot - 1);
            float xm = (x + xin) * 0.5f;
            Emit(cord, xm, BarY + 0.030f, 0.6f);
            Emit(cord, xm + (x - xm) * 0.35f, BarY + 0.012f, 0.9f);
            Emit(cord, x, BarY - 0.030f, 0.3f);
            Emit(cord, x, BarY - 0.060f, 0.0f);
        }
        _y = BarY - 0.060f;
    }

    /// <summary>Run every cord straight down by h (used for gaps between bands).</summary>
    public void Straight(float h, int steps = 2)
    {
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

    /// <summary>A row of square knots on groups of four starting at the given slot offset.</summary>
    public void SquareRow(int offset)
    {
        float yTop = _y;
        for (int s = offset; s + 3 < Cords; s += 4) SquareKnot(s, yTop, KnotH);
        // cords not caught by a knot in this row simply carry on down
        var knotted = new bool[Cords];
        for (int s = offset; s + 3 < Cords; s += 4)
            for (int j = 0; j < 4; j++) knotted[s + j] = true;
        for (int slot = 0; slot < Cords; slot++)
        {
            if (knotted[slot]) continue;
            for (int k = 1; k <= 3; k++) Emit(_slotCord[slot], SlotX(slot), yTop - KnotH * k / 3f, 0f);
        }
        _y = yTop - KnotH;
    }

    /// <summary>Alternating square knots — the classic net, each row offset by two slots.</summary>
    public void Net(int rows)
    {
        Recipe.Add($"net×{rows}");
        for (int r = 0; r < rows; r++)
        {
            SquareRow((r & 1) == 0 ? 0 : 2);
            Straight(0.075f, 2);
        }
    }

    /// <summary>Columns of half knots — rotation accumulates and the sinnets wind into helices.</summary>
    public void Spiral(int knots)
    {
        Recipe.Add($"spiral×{knots}");
        float yTop = _y;
        for (int s = 0; s + 3 < Cords; s += 4) SpiralSinnet(s, yTop, knots);
        _y = yTop - knots * HalfH;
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
    public void Diamond(bool withCentre)
    {
        Recipe.Add("diamond");
        Chevron(true);
        if (withCentre)
        {
            Straight(0.022f, 1);
            int c = Cords / 2;
            float yTop = _y;
            for (int s = c - 2; s + 3 < c + 2; s += 4) SquareKnot(s, yTop, KnotH);
            var tied = new bool[Cords];
            for (int s = c - 2; s + 3 < c + 2; s += 4)
                for (int j = 0; j < 4; j++) tied[s + j] = true;
            for (int slot = 0; slot < Cords; slot++)
            {
                if (tied[slot]) continue;
                for (int k = 1; k <= 3; k++) Emit(_slotCord[slot], SlotX(slot), yTop - KnotH * k / 3f, 0f);
            }
            _y = yTop - KnotH;
            Straight(0.022f, 1);
        }
        Chevron(false);
    }

    /// <summary>A single dense row of square knots — a bar that divides the composition.</summary>
    public void Bar()
    {
        Recipe.Add("bar");
        SquareRow(0);
        Straight(0.018f, 1);
        SquareRow(2);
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
            float len = Math.Clamp((_y - BottomY) * shape, 0.06f, _y - BottomY);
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
