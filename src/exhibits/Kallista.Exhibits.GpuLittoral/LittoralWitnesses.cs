using System.Numerics;
using Kallista.Exhibits.GpuLeeward;

namespace Kallista.Exhibits.GpuLittoral;

internal enum ShoreBannerStyle
{
    Vexillum,
    Pennant,
}

/// <summary>
/// Five deeper-voiced patinated sea-bronze chime tubes (A4–B4–E5–F#5–B5) suspended from
/// the vitrine ceiling, driven by the coastal sea breeze.
/// </summary>
internal sealed class CoastalChime
{
    public const int TubeCount = 5;
    private const float Gravity = 9.81f;
    private const float CanopyCordLen = 0.09f;
    private const float CanopyRadius = 0.036f;
    private const float TubeCordLen = 0.055f;
    private const float TubeRadius = 0.0046f;
    private const float ClapperCordLen = 0.145f;
    private const float ClapperRadius = 0.014f;
    private const float SailCordLen = 0.145f;
    private const float SailHalfW = 0.017f;
    private const float SailHalfH = 0.036f;

    // L_k proportional to 1/sqrt(f_k) for A4(440)–B4(493.88)–E5(659.26)–F#5(739.99)–B5(987.77)
    private static readonly float[] TubeLengths = { 0.255f, 0.240f, 0.208f, 0.196f, 0.170f };

    private Vector3 _ceilingAnchor = new(-0.56f, 1.25f, -0.66f);
    private Vector2 _canopyAng, _canopyVel;
    private Vector2 _clapAng, _clapVel;
    private Vector2 _sailAng, _sailVel;
    private float _sailYaw, _sailYawVel;
    private float _flutterPhase;

    private readonly Vector2[] _tubeAng = new Vector2[TubeCount];
    private readonly Vector2[] _tubeVel = new Vector2[TubeCount];
    private readonly float[] _strikeCooldown = new float[TubeCount];
    private readonly float[] _tubeGlow = new float[TubeCount];

    public Vector3 CeilingAnchor => _ceilingAnchor;

    public void Reset(IReadOnlyList<PlacedInstance> placed, Random rng)
    {
        ReadOnlySpan<Vector2> candidates = stackalloc Vector2[]
        {
            new(-0.56f, -0.66f),
            new(-0.48f,  0.66f),
            new( 0.42f, -0.66f),
            new( 0.40f,  0.64f),
        };

        Vector3 best = new(-0.56f, 1.25f, -0.66f);
        float bestClear = -10f;
        foreach (var cand in candidates)
        {
            float minD = 10f;
            foreach (var inst in placed)
            {
                float d = Vector2.Distance(cand, new Vector2(inst.Position.X, inst.Position.Z))
                        - (inst.Model.HorizontalRadius * inst.Scale + 0.16f);
                if (d < minD) minD = d;
            }
            if (minD > bestClear) { bestClear = minD; best = new Vector3(cand.X, 1.25f, cand.Y); }
        }

        _ceilingAnchor = best;
        _canopyAng = Vector2.Zero; _canopyVel = Vector2.Zero;
        _clapAng = new Vector2(0.02f, -0.01f); _clapVel = Vector2.Zero;
        _sailAng = new Vector2(0.03f, -0.02f); _sailVel = Vector2.Zero;
        _sailYaw = (float)(rng.NextDouble() * Math.PI);
        _sailYawVel = 0f;
        for (int i = 0; i < TubeCount; i++)
        {
            _tubeAng[i] = Vector2.Zero;
            _tubeVel[i] = Vector2.Zero;
            _strikeCooldown[i] = 0f;
            _tubeGlow[i] = 0f;
        }
    }

    public void Step(float dt, Vector3 breezeVel, float turbulence, Action<int, float, float>? onStrike)
    {
        const int Substeps = 4;
        float subDt = dt / Substeps;
        _flutterPhase += dt * (2.6f + breezeVel.Length() * 1.4f);

        // Sea-breeze gust eddies kick the lower bronze wind-sail harder than the heavier upper tube ring
        float gustSurge = MathF.Max(0f, MathF.Sin(_flutterPhase * 0.62f) + 0.55f * MathF.Sin(_flutterPhase * 1.47f));
        Vector3 gustMod = breezeVel * (0.85f + 0.80f * gustSurge * (0.35f + turbulence)) + new Vector3(
            MathF.Sin(_flutterPhase * 1.35f) * 0.52f * (0.3f + turbulence),
            0f,
            MathF.Cos(_flutterPhase * 1.93f + 0.7f) * 0.62f * (0.3f + turbulence)) * MathF.Max(0.8f, breezeVel.Length());

        for (int s = 0; s < Substeps; s++)
        {
            for (int i = 0; i < TubeCount; i++)
            {
                if (_strikeCooldown[i] > 0f) _strikeCooldown[i] -= subDt;
                _tubeGlow[i] *= MathF.Exp(-subDt * 4.2f);
            }

            Vector2 fSail = new Vector2(gustMod.X, gustMod.Z) * (gustMod.Length() * 0.34f);
            Vector2 cAcc = -(Gravity / CanopyCordLen) * _canopyAng + fSail * 0.12f - _canopyVel * 0.9f;
            _canopyVel += cAcc * subDt;
            _canopyAng = ClampMag(_canopyAng + _canopyVel * subDt, 0.24f);

            Vector2 sAcc = -(Gravity / SailCordLen) * _sailAng + fSail * 1.15f - _sailVel * 0.85f;
            _sailVel += sAcc * subDt;
            _sailAng = ClampMag(_sailAng + _sailVel * subDt, 0.62f);

            Vector2 clAcc = -(Gravity / ClapperCordLen) * _clapAng + (_sailAng - _clapAng) * 14.0f + fSail * 0.36f - _clapVel * 0.62f;
            _clapVel += clAcc * subDt;
            _clapAng = ClampMag(_clapAng + _clapVel * subDt, 0.55f);

            _sailYawVel += (MathF.Sin(_flutterPhase) * 1.2f * turbulence - _sailYawVel * 1.8f) * subDt;
            _sailYaw += _sailYawVel * subDt;

            Vector3 canopy = CanopyCenter();
            Vector3 clapPos = ClapperCenter(canopy);
            Vector2 clapXZ = new(clapPos.X, clapPos.Z);

            for (int i = 0; i < TubeCount; i++)
            {
                float phi = i * (MathF.PI * 2f / TubeCount) + 0.25f;
                Vector3 hookPos = canopy + new Vector3(MathF.Cos(phi) * CanopyRadius, 0f, MathF.Sin(phi) * CanopyRadius);

                float massScale = TubeLengths[i] / TubeLengths[2];
                float effLen = TubeCordLen + TubeLengths[i] * 0.52f;
                Vector2 fTube = new Vector2(breezeVel.X, breezeVel.Z) * (breezeVel.Length() * 0.042f / massScale);
                Vector2 tAcc = -(Gravity / effLen) * _tubeAng[i] + fTube - _tubeVel[i] * 0.65f;
                _tubeVel[i] += tAcc * subDt;
                _tubeAng[i] = ClampMag(_tubeAng[i] + _tubeVel[i] * subDt, 0.44f);

                float dropToClap = Math.Clamp(hookPos.Y - clapPos.Y, TubeCordLen, TubeCordLen + TubeLengths[i]);
                Vector2 tubeAtClapXZ = new Vector2(hookPos.X, hookPos.Z) + _tubeAng[i] * dropToClap;
                Vector2 delta = clapXZ - tubeAtClapXZ;
                float dist = delta.Length();
                float minDist = ClapperRadius + TubeRadius;

                if (dist < minDist && dist > 1e-5f)
                {
                    Vector2 n = delta / dist;
                    float overlap = minDist - dist;
                    Vector2 vClapLin = _clapVel * ClapperCordLen;
                    Vector2 vTubeLin = _tubeVel[i] * dropToClap;
                    float vRelN = Vector2.Dot(vClapLin - vTubeLin, n);

                    _clapAng += n * (overlap * 0.65f / ClapperCordLen);
                    _tubeAng[i] -= n * (overlap * 0.35f / dropToClap);

                    if (vRelN < 0f)
                    {
                        float impactSpeed = -vRelN;
                        float mClap = 0.38f, mTube = 0.65f * massScale;
                        float j = -(1f + 0.58f) * vRelN / (1f / mClap + 1f / mTube);
                        _clapVel = (vClapLin + (j / mClap) * n) / ClapperCordLen;
                        _tubeVel[i] = (vTubeLin - (j / mTube) * n) / dropToClap;

                        if (impactSpeed > 0.035f && _strikeCooldown[i] <= 0f)
                        {
                            _strikeCooldown[i] = 0.085f;
                            _tubeGlow[i] = Math.Clamp(impactSpeed * 2.2f, 0.25f, 1.0f);
                            float pan = Math.Clamp(_ceilingAnchor.X * 0.55f, -0.75f, 0.75f);
                            onStrike?.Invoke(i, impactSpeed, pan);
                        }
                    }
                }
            }
        }
    }

    private Vector3 CanopyCenter()
    {
        Vector3 dir = Vector3.Normalize(new Vector3(_canopyAng.X, -1f, _canopyAng.Y));
        return _ceilingAnchor + dir * CanopyCordLen;
    }

    private Vector3 ClapperCenter(Vector3 canopy)
    {
        Vector3 dir = Vector3.Normalize(new Vector3(_clapAng.X, -1f, _clapAng.Y));
        return canopy + dir * ClapperCordLen;
    }

    private Vector3 SailCenter(Vector3 clap)
    {
        Vector3 dir = Vector3.Normalize(new Vector3(_sailAng.X, -1f, _sailAng.Y));
        return clap + dir * SailCordLen;
    }

    private static Vector2 ClampMag(Vector2 v, float maxLen)
    {
        float l = v.Length();
        return l > maxLen ? v * (maxLen / l) : v;
    }

    public void AppendMesh(List<GpuMeshVertex> verts, List<uint> indices)
    {
        Vector3 canopy = CanopyCenter();
        Vector3 clap = ClapperCenter(canopy);
        Vector3 sail = SailCenter(clap);

        MeshPrimitives.AddCylinder(verts, indices, _ceilingAnchor, canopy, 0.0016f, 6, bronze: false);
        MeshPrimitives.AddCylinder(verts, indices, canopy, clap, 0.0013f, 5, bronze: false);
        MeshPrimitives.AddCylinder(verts, indices, clap, sail + new Vector3(0f, SailHalfH, 0f), 0.0012f, 5, bronze: false);
        MeshPrimitives.AddDiscCylinder(verts, indices, canopy + new Vector3(0f, 0.004f, 0f), canopy - new Vector3(0f, 0.004f, 0f), CanopyRadius + 0.004f, 18, bronze: true);
        MeshPrimitives.AddDiscCylinder(verts, indices, clap + new Vector3(0f, 0.005f, 0f), clap - new Vector3(0f, 0.005f, 0f), ClapperRadius, 16, bronze: false);

        Vector3 sailRight = new(-MathF.Sin(_sailYaw), 0f, MathF.Cos(_sailYaw));
        Vector3 sailNorm  = new( MathF.Cos(_sailYaw), 0f, MathF.Sin(_sailYaw));
        Vector3 sailTilt  = Vector3.Normalize(new Vector3(_sailAng.X, -1f, _sailAng.Y));
        MeshPrimitives.AddThinPlate(verts, indices, sail - sailTilt * SailHalfH, sail + sailTilt * SailHalfH, sailRight * SailHalfW, sailNorm, 0.0014f);

        for (int i = 0; i < TubeCount; i++)
        {
            float phi = i * (MathF.PI * 2f / TubeCount) + 0.25f;
            Vector3 hook = canopy + new Vector3(MathF.Cos(phi) * CanopyRadius, 0f, MathF.Sin(phi) * CanopyRadius);
            Vector3 axis = Vector3.Normalize(new Vector3(_tubeAng[i].X, -1f, _tubeAng[i].Y));
            Vector3 tubeTop = hook + axis * TubeCordLen;
            Vector3 tubeBot = tubeTop + axis * TubeLengths[i];

            MeshPrimitives.AddCylinder(verts, indices, hook, tubeTop, 0.0011f, 5, bronze: false);
            MeshPrimitives.AddDiscCylinder(verts, indices, tubeTop, tubeBot, TubeRadius, 12, bronze: true, glow: _tubeGlow[i]);
        }
    }
}

/// <summary>
/// XPBD cloth coastal marker standard planted on the upper foreshore berm (+X), pairing
/// a maritime Roman Vexillum with classical busts and a salt-weathered linen Pennant elsewhere.
/// </summary>
internal sealed class CoastalBanner
{
    private const int Cols = 20;
    private const int Rows = 18;
    private const int NodeCount = Cols * Rows;
    private const float StaffRadius = 0.0072f;
    private const float StaffHeight = 0.78f;

    private struct Constraint
    {
        public int A, B;
        public float RestLen;
        public float Compliance;
    }

    private ShoreBannerStyle _style = ShoreBannerStyle.Vexillum;
    private Vector3 _basePos = new(0.80f, 0.26f, 0.56f);
    private float _barYaw;
    private double _time;

    private readonly Vector3[] _pos = new Vector3[NodeCount];
    private readonly Vector3[] _prevPos = new Vector3[NodeCount];
    private readonly Vector3[] _normals = new Vector3[NodeCount];
    private readonly float[] _invMass = new float[NodeCount];
    private readonly List<Constraint> _constraints = new(NodeCount * 6);

    public ShoreBannerStyle Style => _style;

    public void Reset(IReadOnlyList<PlacedInstance> placed, int seed)
    {
        bool hasClassicalBust = placed.Any(p =>
            p.Model.Asset.Name.Contains("Caesar", StringComparison.OrdinalIgnoreCase) ||
            p.Model.Asset.Name.Contains("Socrates", StringComparison.OrdinalIgnoreCase) ||
            p.Model.Asset.Name.Contains("Napoleon", StringComparison.OrdinalIgnoreCase));

        _style = hasClassicalBust ? ShoreBannerStyle.Vexillum : ShoreBannerStyle.Pennant;

        // Upper foreshore flank spots (+X, +/-Z, well clear of central sculpture silhouettes!)
        ReadOnlySpan<Vector2> spots = stackalloc Vector2[]
        {
            new(0.84f,  0.68f),
            new(0.84f, -0.68f),
            new(0.92f,  0.52f),
        };

        Vector2 bestXZ = spots[0];
        float bestD = -10f;
        foreach (var sp in spots)
        {
            float minSep = 10f;
            foreach (var inst in placed)
            {
                float d = Vector2.Distance(sp, new Vector2(inst.Position.X, inst.Position.Z))
                        - (inst.Model.HorizontalRadius * inst.Scale + 0.16f);
                if (d < minSep) minSep = d;
            }
            if (minSep > bestD) { bestD = minSep; bestXZ = sp; }
        }

        float bedY = LittoralScene.BaselineBedHeight(bestXZ.X, bestXZ.Y, seed) - 0.02f;
        _basePos = new Vector3(bestXZ.X, bedY, bestXZ.Y);
        _barYaw = 0f;
        _time = 0.0;
        BuildCloth();
    }

    private void BuildCloth()
    {
        _constraints.Clear();
        for (int r = 0; r < Rows; r++)
        {
            float v = (float)r / (Rows - 1);
            for (int c = 0; c < Cols; c++)
            {
                float u = (float)c / (Cols - 1);
                int idx = r * Cols + c;
                Vector3 p;
                if (_style == ShoreBannerStyle.Vexillum)
                {
                    p = _basePos + new Vector3(0.014f, 0.71f - v * 0.34f, (u - 0.5f) * 0.26f);
                    _invMass[idx] = (r == 0) ? 0f : (v > 0.82f ? 0.35f : 0.90f);
                }
                else
                {
                    float halfH = 0.5f * float.Lerp(0.18f, 0.032f, u);
                    p = _basePos + new Vector3(StaffRadius * 1.3f + u * 0.40f, 0.66f + (0.5f - v) * (halfH * 2f), 0f);
                    _invMass[idx] = (c == 0) ? 0f : (0.75f + 0.65f * u);
                }
                _pos[idx] = p;
                _prevPos[idx] = p;
                _normals[idx] = Vector3.UnitZ;
            }
        }

        void AddCon(int r0, int c0, int r1, int c1, float comp)
        {
            int a = r0 * Cols + c0, b = r1 * Cols + c1;
            _constraints.Add(new Constraint { A = a, B = b, RestLen = Vector3.Distance(_pos[a], _pos[b]), Compliance = comp });
        }

        for (int r = 0; r < Rows; r++)
        for (int c = 0; c < Cols; c++)
        {
            if (c + 1 < Cols) AddCon(r, c, r, c + 1, 0f);
            if (r + 1 < Rows) AddCon(r, c, r + 1, c, 0f);
            if (r + 1 < Rows && c + 1 < Cols) { AddCon(r, c, r + 1, c + 1, 0.0002f); AddCon(r + 1, c, r, c + 1, 0.0002f); }
            if (c + 2 < Cols) AddCon(r, c, r, c + 2, 0.004f);
            if (r + 2 < Rows) AddCon(r, c, r + 2, c, 0.004f);
        }
    }

    public void Step(float dt, Vector3 breezeDir, float breezeSpeed, float turbulence)
    {
        const int Substeps = 3;
        float subDt = dt / Substeps;
        _time += dt;
        Vector3 avgWind = breezeDir * breezeSpeed;

        if (_style == ShoreBannerStyle.Vexillum)
        {
            float targetYaw = Math.Clamp(MathF.Atan2(avgWind.Z, MathF.Max(0.2f, avgWind.X)), -0.95f, 0.95f);
            _barYaw += (targetYaw - _barYaw) * Math.Clamp(dt * 2.2f, 0f, 1f);
        }

        Vector3 barRight = new(-MathF.Sin(_barYaw), 0f, MathF.Cos(_barYaw));
        Vector3 barFwd   = new( MathF.Cos(_barYaw), 0f, MathF.Sin(_barYaw));

        for (int s = 0; s < Substeps; s++)
        {
            if (_style == ShoreBannerStyle.Vexillum)
            {
                Vector3 barCenter = _basePos + new Vector3(0f, 0.71f, 0f) + barFwd * 0.014f;
                for (int c = 0; c < Cols; c++)
                {
                    float u = (float)c / (Cols - 1);
                    _pos[c] = _prevPos[c] = barCenter + barRight * ((u - 0.5f) * 0.26f);
                }
            }
            else
            {
                Vector2 w2 = new(avgWind.X, avgWind.Z);
                Vector2 luff = w2.LengthSquared() > 1e-4f ? Vector2.Normalize(w2) : new Vector2(1f, 0f);
                for (int r = 0; r < Rows; r++)
                {
                    float v = (float)r / (Rows - 1);
                    int idx = r * Cols;
                    _pos[idx] = _prevPos[idx] = _basePos + new Vector3(luff.X * StaffRadius * 1.25f, 0.66f + (0.5f - v) * 0.18f, luff.Y * StaffRadius * 1.25f);
                }
            }

            RecomputeNormals();

            for (int r = 0; r < Rows; r++)
            {
                float v = (float)r / (Rows - 1);
                for (int c = 0; c < Cols; c++)
                {
                    int idx = r * Cols + c;
                    float im = _invMass[idx];
                    if (im <= 0f) continue;
                    float u = (float)c / (Cols - 1);
                    Vector3 vel = (_pos[idx] - _prevPos[idx]) / subDt;
                    Vector3 n = _normals[idx];

                    float flPhase = (float)(_time * (5.8 + breezeSpeed * 3.4)) - (u + v * 0.6f) * 9.0f;
                    Vector3 wLocal = avgWind + n * (MathF.Sin(flPhase) * (0.14f + 0.30f * turbulence) * Math.Clamp(breezeSpeed * 0.5f, 0f, 1.3f));
                    Vector3 rel = wLocal - vel;
                    float vn = Vector3.Dot(rel, n);
                    Vector3 aero = n * (vn * MathF.Abs(vn) * (_style == ShoreBannerStyle.Vexillum ? 3.8f : 6.0f)) + (rel - vn * n) * (rel.Length() * 1.1f);
                    Vector3 grav = new(0f, _style == ShoreBannerStyle.Vexillum ? -4.8f : -3.1f, 0f);

                    Vector3 next = _pos[idx] + vel * (subDt * 0.990f) + (grav + aero * im) * (subDt * subDt);
                    _prevPos[idx] = _pos[idx];
                    _pos[idx] = next;
                }
            }

            float dtSq = subDt * subDt;
            for (int it = 0; it < 5; it++)
            {
                for (int k = 0; k < _constraints.Count; k++)
                {
                    var con = _constraints[k];
                    float wA = _invMass[con.A], wB = _invMass[con.B];
                    float wSum = wA + wB;
                    if (wSum <= 0f) continue;
                    Vector3 diff = _pos[con.B] - _pos[con.A];
                    float len = diff.Length();
                    if (len < 1e-6f) continue;
                    float corr = (len - con.RestLen) / (wSum + con.Compliance / dtSq);
                    Vector3 d = diff / len;
                    if (wA > 0f) _pos[con.A] += d * (wA * corr);
                    if (wB > 0f) _pos[con.B] -= d * (wB * corr);
                }

                for (int i = 0; i < NodeCount; i++)
                {
                    if (_invMass[i] <= 0f) continue;
                    Vector3 p = _pos[i];
                    if (p.Y < _basePos.Y + 0.04f) p.Y = _basePos.Y + 0.04f;
                    if (p.X > 1.32f) p.X = 1.32f;
                    float dx = p.X - _basePos.X, dz = p.Z - _basePos.Z;
                    float rSq = dx * dx + dz * dz;
                    const float minR = StaffRadius + 0.005f;
                    if (p.Y < _basePos.Y + StaffHeight && rSq < minR * minR)
                    {
                        float r = MathF.Sqrt(MathF.Max(1e-8f, rSq));
                        p.X = _basePos.X + (dx / r) * minR;
                        p.Z = _basePos.Z + (dz / r) * minR;
                    }
                    _pos[i] = p;
                }
            }
        }
    }

    private void RecomputeNormals()
    {
        Array.Clear(_normals, 0, NodeCount);
        for (int r = 0; r < Rows - 1; r++)
        for (int c = 0; c < Cols - 1; c++)
        {
            int i00 = r * Cols + c, i10 = i00 + 1, i01 = i00 + Cols, i11 = i01 + 1;
            Vector3 n1 = Vector3.Cross(_pos[i10] - _pos[i00], _pos[i01] - _pos[i00]);
            Vector3 n2 = Vector3.Cross(_pos[i11] - _pos[i10], _pos[i01] - _pos[i10]);
            _normals[i00] += n1; _normals[i10] += n1 + n2; _normals[i01] += n1 + n2; _normals[i11] += n2;
        }
        for (int i = 0; i < NodeCount; i++)
        {
            float l = _normals[i].Length();
            _normals[i] = l > 1e-6f ? _normals[i] / l : Vector3.UnitZ;
        }
    }

    public void AppendStaffMesh(List<GpuMeshVertex> verts, List<uint> indices)
    {
        Vector3 top = _basePos + new Vector3(0f, StaffHeight, 0f);
        MeshPrimitives.AddDiscCylinder(verts, indices, top, _basePos - new Vector3(0f, 0.04f, 0f), StaffRadius, 12, bronze: true);
        MeshPrimitives.AddDiscCylinder(verts, indices, top + new Vector3(0f, 0.022f, 0f), top, StaffRadius * 1.4f, 10, bronze: true);

        if (_style == ShoreBannerStyle.Vexillum)
        {
            Vector3 barRight = new(-MathF.Sin(_barYaw), 0f, MathF.Cos(_barYaw));
            Vector3 barFwd   = new( MathF.Cos(_barYaw), 0f, MathF.Sin(_barYaw));
            Vector3 barCenter = _basePos + new Vector3(0f, 0.71f, 0f) + barFwd * 0.014f;
            Vector3 bL = barCenter - barRight * 0.148f;
            Vector3 bR = barCenter + barRight * 0.148f;
            MeshPrimitives.AddDiscCylinder(verts, indices, bL, bR, 0.0048f, 10, bronze: true);
            MeshPrimitives.AddCylinder(verts, indices, top - new Vector3(0f, 0.01f, 0f), bL + barRight * 0.02f, 0.0014f, 5, bronze: false);
            MeshPrimitives.AddCylinder(verts, indices, top - new Vector3(0f, 0.01f, 0f), bR - barRight * 0.02f, 0.0014f, 5, bronze: false);
        }
    }

    public void AppendClothMesh(List<GpuMeshVertex> verts, List<uint> indices)
    {
        uint baseIdx = (uint)verts.Count;
        for (int r = 0; r < Rows; r++)
        {
            float v = (float)r / (Rows - 1);
            for (int c = 0; c < Cols; c++)
            {
                float u = (float)c / (Cols - 1);
                int idx = r * Cols + c;
                float edgeDist = MathF.Min(MathF.Min(u, 1f - u), MathF.Min(v, 1f - v));
                verts.Add(new GpuMeshVertex
                {
                    Position = _pos[idx],
                    Normal = _normals[idx],
                    Ao = 0.86f,
                    Curvature = edgeDist,
                });
            }
        }
        for (int r = 0; r < Rows - 1; r++)
        for (int c = 0; c < Cols - 1; c++)
        {
            uint i00 = baseIdx + (uint)(r * Cols + c), i10 = i00 + 1, i01 = i00 + Cols, i11 = i01 + 1;
            indices.Add(i00); indices.Add(i10); indices.Add(i01);
            indices.Add(i10); indices.Add(i11); indices.Add(i01);
        }
    }
}

internal static class MeshPrimitives
{
    public static void AddCylinder(List<GpuMeshVertex> verts, List<uint> indices, Vector3 a, Vector3 b, float r, int segs, bool bronze)
    {
        Vector3 axis = b - a;
        float len = axis.Length();
        if (len < 1e-5f) return;
        axis /= len;
        Vector3 refUp = MathF.Abs(axis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        Vector3 u = Vector3.Normalize(Vector3.Cross(refUp, axis));
        Vector3 v = Vector3.Cross(axis, u);
        float signedAo = bronze ? 0.85f : -0.85f;

        uint baseIdx = (uint)verts.Count;
        for (int s = 0; s <= segs; s++)
        {
            float ang = s * (MathF.PI * 2f / segs);
            Vector3 n = MathF.Cos(ang) * u + MathF.Sin(ang) * v;
            verts.Add(new GpuMeshVertex { Position = a + n * r, Normal = n, Ao = signedAo, Curvature = 0f });
            verts.Add(new GpuMeshVertex { Position = b + n * r, Normal = n, Ao = signedAo, Curvature = 0f });
        }
        for (int s = 0; s < segs; s++)
        {
            uint i0 = baseIdx + (uint)(s * 2), i1 = i0 + 1, i2 = i0 + 2, i3 = i0 + 3;
            indices.Add(i0); indices.Add(i2); indices.Add(i1);
            indices.Add(i2); indices.Add(i3); indices.Add(i1);
        }
    }

    public static void AddDiscCylinder(List<GpuMeshVertex> verts, List<uint> indices, Vector3 top, Vector3 bot, float r, int segs, bool bronze, float glow = 0f)
    {
        AddCylinder(verts, indices, top, bot, r, segs, bronze);
        Vector3 axis = Vector3.Normalize(top - bot);
        Vector3 refUp = MathF.Abs(axis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        Vector3 u = Vector3.Normalize(Vector3.Cross(refUp, axis));
        Vector3 v = Vector3.Cross(axis, u);
        float signedAo = bronze ? 0.92f : -0.92f;

        uint cTop = (uint)verts.Count;
        verts.Add(new GpuMeshVertex { Position = top, Normal = axis, Ao = signedAo, Curvature = glow });
        for (int s = 0; s <= segs; s++)
        {
            float ang = s * (MathF.PI * 2f / segs);
            Vector3 radial = MathF.Cos(ang) * u + MathF.Sin(ang) * v;
            verts.Add(new GpuMeshVertex { Position = top + radial * r, Normal = axis, Ao = signedAo, Curvature = glow });
        }
        for (int s = 0; s < segs; s++)
        {
            indices.Add(cTop); indices.Add(cTop + 1 + (uint)(s + 1)); indices.Add(cTop + 1 + (uint)s);
        }
    }

    public static void AddThinPlate(List<GpuMeshVertex> verts, List<uint> indices, Vector3 top, Vector3 bot, Vector3 halfWidthVec, Vector3 normal, float halfThick)
    {
        for (int side = -1; side <= 1; side += 2)
        {
            Vector3 n = normal * side;
            Vector3 off = n * halfThick;
            uint b = (uint)verts.Count;
            verts.Add(new GpuMeshVertex { Position = top - halfWidthVec + off, Normal = n, Ao = 0.90f, Curvature = 0f });
            verts.Add(new GpuMeshVertex { Position = top + halfWidthVec + off, Normal = n, Ao = 0.90f, Curvature = 0f });
            verts.Add(new GpuMeshVertex { Position = bot + halfWidthVec + off, Normal = n, Ao = 0.90f, Curvature = 0f });
            verts.Add(new GpuMeshVertex { Position = bot - halfWidthVec + off, Normal = n, Ao = 0.90f, Curvature = 0f });
            if (side > 0) { indices.Add(b); indices.Add(b + 1); indices.Add(b + 2); indices.Add(b); indices.Add(b + 2); indices.Add(b + 3); }
            else          { indices.Add(b); indices.Add(b + 2); indices.Add(b + 1); indices.Add(b); indices.Add(b + 3); indices.Add(b + 2); }
        }
    }
}
