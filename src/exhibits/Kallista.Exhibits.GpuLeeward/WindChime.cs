using System.Numerics;

namespace Kallista.Exhibits.GpuLeeward;

/// <summary>
/// A physical 3-D five-tube bronze wind-chime suspended from the upper plane of the vitrine.
/// Driven by actual local 3-D fluid velocity at the sail and tube ring:
/// - Canopy suspension ring sways gently on a top wire from y = 1.25.
/// - Five tuned cylindrical bronze tubes (lengths matched to 1/sqrt(f_k)) swing independently
///   as 2-axis spherical pendulums.
/// - A central walnut striker disc + hanging patinated wind-sail (tanzaku) form a compound
///   double pendulum; when wind drives the clapper against a tube, momentum transfers to the
///   tube (visibly kicking it outward) and fires a velocity-scaled modal audio strike.
/// </summary>
internal sealed class WindChime
{
    public const int TubeCount = 5;

    // Tube lengths proportional to 1/sqrt(f) for {D5, E5, A5, B5, E6}
    private static readonly float[] TubeLengths = { 0.255f, 0.240f, 0.208f, 0.196f, 0.170f };

    private const float TetherLen = 0.115f;
    private const float CanopyRadius = 0.048f;
    private const float TubeCordLen = 0.055f;
    private const float TubeRadius = 0.0062f;
    private const float ClapperCordLen = 0.150f;
    private const float ClapperRadius = 0.0175f;
    private const float SailCordLen = 0.155f;
    private const float SailHalfW = 0.018f;
    private const float SailHalfH = 0.046f;
    private const float Gravity = 9.81f;

    private Vector3 _ceilingAnchor = new(-0.56f, 1.25f, -0.62f);

    // Canopy 2D pendulum angles (rad)
    private Vector2 _canopyAng, _canopyVel;

    // Each tube's 2D pendulum angles (rad) relative to its canopy attachment point
    private readonly Vector2[] _tubeAng = new Vector2[TubeCount];
    private readonly Vector2[] _tubeVel = new Vector2[TubeCount];
    private readonly float[] _strikeCooldown = new float[TubeCount];
    private readonly float[] _tubeGlow = new float[TubeCount];

    // Central clapper + lower wind-sail double pendulum
    private Vector2 _clapAng, _clapVel;
    private Vector2 _sailAng, _sailVel;
    private float _sailYaw = 0.35f;
    private float _sailYawVel;

    public Vector3 CeilingAnchor => _ceilingAnchor;

    public Vector3 SailProbeWorldPos
    {
        get
        {
            Vector3 canopy = CanopyCenter();
            Vector3 clap = ClapperCenter(canopy);
            return SailCenter(clap);
        }
    }

    public Vector3 RingProbeWorldPos => CanopyCenter() - new Vector3(0f, 0.16f, 0f);

    public void Reset(IReadOnlyList<PlacedInstance> placed, Random rng)
    {
        // Choose a clean ceiling suspension point in the vitrine with clear air below y = 0.65
        Vector3 best = new(-0.52f, 1.25f, -0.60f);
        float bestClearance = -1f;

        ReadOnlySpan<Vector2> candidates = stackalloc Vector2[]
        {
            new(-0.54f, -0.60f),
            new(-0.46f,  0.60f),
            new( 0.36f, -0.60f),
            new( 0.34f,  0.58f),
            new(-0.68f,  0.05f),
        };

        foreach (var cand in candidates)
        {
            float minD = 10f;
            foreach (var inst in placed)
            {
                // Only tall sculptures (>0.55) reach near the chime's lower sail (y ~ 0.76)
                float clearanceNeed = inst.Scale > 0.52f ? (inst.Model.HorizontalRadius * inst.Scale + 0.16f) : 0.10f;
                float d = Vector2.Distance(cand, new Vector2(inst.Position.X, inst.Position.Z)) - clearanceNeed;
                if (d < minD) minD = d;
            }
            if (minD > bestClearance)
            {
                bestClearance = minD;
                best = new Vector3(cand.X, 1.25f, cand.Y);
            }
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

    private float _flutterPhase;

    public void Step(float dt, Vector3 windAtSail, Vector3 windAtRing, float turbulence, Action<int, float, float>? onStrike)
    {
        const int Substeps = 4;
        float subDt = dt / Substeps;

        for (int s = 0; s < Substeps; s++)
        {
            for (int i = 0; i < TubeCount; i++)
            {
                if (_strikeCooldown[i] > 0f) _strikeCooldown[i] -= subDt;
                _tubeGlow[i] *= MathF.Exp(-subDt * 4.5f);
            }

            // 1. Subtle canopy sway driven by ring-level wind
            Vector2 windRingXZ = new(windAtRing.X, windAtRing.Z);
            Vector2 canopyRestoring = -(Gravity / 0.45f) * _canopyAng;
            Vector2 canopyAero = windRingXZ * 0.28f;
            _canopyVel += (canopyRestoring + canopyAero - _canopyVel * 2.6f) * subDt;
            _canopyAng = ClampMag(_canopyAng + _canopyVel * subDt, 0.16f);

            // 2. Sail twist, aerodynamic drag & von Karman transverse flutter in gusts/gales!
            Vector3 sailNormal = new(MathF.Cos(_sailYaw), 0f, MathF.Sin(_sailYaw));
            Vector3 sailCenterVel = new(_clapVel.X * ClapperCordLen + _sailVel.X * SailCordLen, 0f,
                                        _clapVel.Y * ClapperCordLen + _sailVel.Y * SailCordLen);
            Vector3 relSail = windAtSail - sailCenterVel;
            float relSpd = relSail.Length();

            // Drive sail vortex-shedding near the double-pendulum's natural band (~3..5 rad/s) so gusts excite real orbits!
            _flutterPhase += subDt * (2.4f + relSpd * 0.95f);

            float crossTorque = sailNormal.X * relSail.Z - sailNormal.Z * relSail.X;
            float flutterTorque = MathF.Sin(_flutterPhase) * (0.25f + turbulence) * relSpd * 1.2f;
            _sailYawVel += (crossTorque * 2.6f + flutterTorque - _sailYawVel * 1.6f) * subDt;
            _sailYaw += _sailYawVel * subDt;

            // Mean wind drag + resonant elliptical vortex-shedding when wind exceeds ~1.45 m/s
            // (LaminarCalm ~1.0-1.3 m/s sways quietly inside the ring with 0 strikes; Squalls & DryGales ring across all 5 tubes!)
            Vector2 windSailXZ = new(relSail.X, relSail.Z);
            Vector2 perpWindXZ = windSailXZ.LengthSquared() > 1e-4f
                ? Vector2.Normalize(new Vector2(-windSailXZ.Y, windSailXZ.X))
                : new Vector2(0f, 1f);
            float galeExcite = Math.Clamp((relSpd - 1.45f) * 1.15f, 0f, 2.8f) * (0.35f + 0.85f * turbulence);
            Vector2 vortexKick = perpWindXZ * (MathF.Sin(_flutterPhase) * galeExcite * 4.6f)
                               + (windSailXZ / MathF.Max(0.2f, windSailXZ.Length())) * (MathF.Cos(_flutterPhase * 0.71f) * galeExcite * 3.8f);

            float vnSail = Vector3.Dot(relSail, sailNormal);
            Vector3 fSail3 = sailNormal * (vnSail * MathF.Abs(vnSail) * 0.85f) + relSail * (relSpd * 0.28f);
            Vector2 fSailXZ = new Vector2(fSail3.X, fSail3.Z) + vortexKick;

            Vector2 diffAng = _sailAng - _clapAng;
            Vector2 clapAccel = -(Gravity / (ClapperCordLen * 3.8f)) * _clapAng
                              + diffAng * 12.5f
                              + windRingXZ * 0.24f
                              - _clapVel * 0.42f;
            Vector2 sailAccel = -(Gravity / (SailCordLen * 3.4f)) * _sailAng
                              - diffAng * 4.8f
                              + fSailXZ * 1.45f
                              - _sailVel * 0.65f;

            _clapVel += clapAccel * subDt;
            _sailVel += sailAccel * subDt;
            _clapAng = ClampMag(_clapAng + _clapVel * subDt, 0.30f);
            _sailAng = ClampMag(_sailAng + _sailVel * subDt, 0.68f);

            // 3. Five heavy bronze tubes (hang nearly plumb in wind, kicking outward visibly when struck!)
            Vector3 canopyPos = CanopyCenter();
            Vector3 clapPos = ClapperCenter(canopyPos);
            Vector2 clapXZ = new(clapPos.X, clapPos.Z);

            for (int i = 0; i < TubeCount; i++)
            {
                float phi = i * (MathF.PI * 2f / TubeCount) + 0.25f;
                Vector3 hookPos = canopyPos + new Vector3(MathF.Cos(phi) * CanopyRadius, 0f, MathF.Sin(phi) * CanopyRadius);

                float effLen = (TubeCordLen + TubeLengths[i] * 0.55f) * 3.8f;
                float massScale = TubeLengths[i] / TubeLengths[0];
                Vector3 tubeLinearVel = new(_tubeVel[i].X * TubeCordLen, 0f, _tubeVel[i].Y * TubeCordLen);
                Vector3 relTube = windAtRing - tubeLinearVel;
                Vector2 fTubeAero = new Vector2(relTube.X, relTube.Z) * (relTube.Length() * 0.045f / massScale);

                Vector2 tAcc = -(Gravity / effLen) * _tubeAng[i] + fTubeAero - _tubeVel[i] * 0.65f;
                _tubeVel[i] += tAcc * subDt;
                _tubeAng[i] = ClampMag(_tubeAng[i] + _tubeVel[i] * subDt, 0.45f);

                // Tube centerline position at clapper's elevation
                float dropToClap = Math.Clamp(hookPos.Y - clapPos.Y, TubeCordLen, TubeCordLen + TubeLengths[i]);
                Vector2 dirXZ = _tubeAng[i];
                Vector2 tubeAtClapXZ = new Vector2(hookPos.X, hookPos.Z) + dirXZ * dropToClap;

                Vector2 delta = clapXZ - tubeAtClapXZ; // points from tube -> clapper
                float dist = delta.Length();
                float minDist = ClapperRadius + TubeRadius;

                if (dist < minDist && dist > 1e-5f)
                {
                    Vector2 n = delta / dist;
                    float overlap = minDist - dist;

                    // Linear horizontal velocities at contact point
                    Vector2 vClapLin = _clapVel * ClapperCordLen;
                    Vector2 vTubeLin = _tubeVel[i] * dropToClap;
                    float vRelN = Vector2.Dot(vClapLin - vTubeLin, n);

                    // Separate overlap so clapper never tunnels through tube ring
                    _clapAng += n * (overlap * 0.65f / ClapperCordLen);
                    _tubeAng[i] -= n * (overlap * 0.35f / dropToClap);

                    if (vRelN < 0f)
                    {
                        float impactSpeed = -vRelN;
                        const float Restitution = 0.58f;
                        // Clapper mass ~ 0.38, tube effective mass ~ 0.62 * massScale
                        float mClap = 0.38f;
                        float mTube = 0.65f * massScale;
                        float j = -(1f + Restitution) * vRelN / (1f / mClap + 1f / mTube);

                        Vector2 vClapAfter = vClapLin + (j / mClap) * n;
                        Vector2 vTubeAfter = vTubeLin - (j / mTube) * n;

                        _clapVel = vClapAfter / ClapperCordLen;
                        _tubeVel[i] = vTubeAfter / dropToClap;

                        if (impactSpeed > 0.035f && _strikeCooldown[i] <= 0f)
                        {
                            _strikeCooldown[i] = 0.075f;
                            _tubeGlow[i] = Math.Clamp(impactSpeed * 2.2f, 0.25f, 1.0f);
                            float pan = Math.Clamp(_ceilingAnchor.X * 0.55f, -0.75f, 0.75f);
                            onStrike?.Invoke(i, impactSpeed, pan);
                        }
                    }
                }
            }
        }
    }

    public void AppendMesh(List<GpuMeshVertex> verts, List<uint> indices)
    {
        Vector3 canopy = CanopyCenter();
        Vector3 clap = ClapperCenter(canopy);
        Vector3 sail = SailCenter(clap);

        // 1. Hair-thin top suspension tether + central cords (Mat = 4 -> dark cord/walnut)
        AddCylinder(verts, indices, _ceilingAnchor, canopy, 0.0016f, 6, matTag: 4f);
        AddCylinder(verts, indices, canopy, clap, 0.0013f, 5, matTag: 4f);
        AddCylinder(verts, indices, clap, sail + new Vector3(0f, SailHalfH, 0f), 0.0012f, 5, matTag: 4f);

        // 2. Brushed bronze suspension canopy ring / cap (Mat = 3 -> patinated bronze)
        AddDiscCylinder(verts, indices, canopy + new Vector3(0f, 0.004f, 0f), canopy - new Vector3(0f, 0.004f, 0f), CanopyRadius + 0.004f, 18, matTag: 3f);

        // 3. Central walnut striker disc (Mat = 4)
        AddDiscCylinder(verts, indices, clap + new Vector3(0f, 0.005f, 0f), clap - new Vector3(0f, 0.005f, 0f), ClapperRadius, 16, matTag: 4f);

        // 4. Hanging wind-sail (tanzaku) in thin hammered bronze sheet (Mat = 3)
        Vector3 sailRight = new(-MathF.Sin(_sailYaw), 0f, MathF.Cos(_sailYaw));
        Vector3 sailNorm  = new( MathF.Cos(_sailYaw), 0f, MathF.Sin(_sailYaw));
        Vector3 sailTilt  = Vector3.Normalize(new Vector3(_sailAng.X, -1f, _sailAng.Y));
        Vector3 sailTop   = sail - sailTilt * SailHalfH;
        Vector3 sailBot   = sail + sailTilt * SailHalfH;
        AddThinPlate(verts, indices, sailTop, sailBot, sailRight * SailHalfW, sailNorm, 0.0014f, matTag: 3f);

        // 5. Five tuned bronze chime tubes (Mat = 3, with subtle vibration shimmer in Curvature when struck!)
        for (int i = 0; i < TubeCount; i++)
        {
            float phi = i * (MathF.PI * 2f / TubeCount) + 0.25f;
            Vector3 hook = canopy + new Vector3(MathF.Cos(phi) * CanopyRadius, 0f, MathF.Sin(phi) * CanopyRadius);
            Vector3 axis = Vector3.Normalize(new Vector3(_tubeAng[i].X, -1f, _tubeAng[i].Y));
            Vector3 tubeTop = hook + axis * TubeCordLen;
            Vector3 tubeBot = tubeTop + axis * TubeLengths[i];

            AddCylinder(verts, indices, hook, tubeTop, 0.0011f, 5, matTag: 4f);
            AddDiscCylinder(verts, indices, tubeTop, tubeBot, TubeRadius, 12, matTag: 3f, glow: _tubeGlow[i]);
        }
    }

    private Vector3 CanopyCenter()
    {
        Vector3 dir = Vector3.Normalize(new Vector3(_canopyAng.X, -1f, _canopyAng.Y));
        return _ceilingAnchor + dir * TetherLen;
    }

    private Vector3 ClapperCenter(Vector3 canopy)
    {
        Vector3 dir = Vector3.Normalize(new Vector3(_clapAng.X, -1f, _clapAng.Y));
        return canopy + dir * ClapperCordLen;
    }

    private Vector3 SailCenter(Vector3 clapper)
    {
        Vector3 dir = Vector3.Normalize(new Vector3(_sailAng.X, -1f, _sailAng.Y));
        return clapper + dir * SailCordLen;
    }

    private static Vector2 ClampMag(Vector2 v, float maxLen)
    {
        float l = v.Length();
        return l > maxLen ? v * (maxLen / l) : v;
    }

    internal static void AddCylinder(
        List<GpuMeshVertex> verts, List<uint> indices,
        Vector3 p0, Vector3 p1, float radius, int segs, float matTag, float glow = 0f)
    {
        Vector3 axis = p1 - p0;
        float len = axis.Length();
        if (len < 1e-5f) return;
        axis /= len;

        Vector3 helper = MathF.Abs(axis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        Vector3 u = Vector3.Normalize(Vector3.Cross(helper, axis));
        Vector3 v = Vector3.Cross(axis, u);

        float sign = matTag > 3.5f ? -1f : 1f;
        uint baseIdx = (uint)verts.Count;
        for (int s = 0; s < segs; s++)
        {
            float a = s * (MathF.PI * 2f / segs);
            Vector3 radial = MathF.Cos(a) * u + MathF.Sin(a) * v;
            verts.Add(new GpuMeshVertex { Position = p0 + radial * radius, Normal = radial, Ao = 0.92f * sign, Curvature = glow });
            verts.Add(new GpuMeshVertex { Position = p1 + radial * radius, Normal = radial, Ao = 0.88f * sign, Curvature = glow });
        }

        for (int s = 0; s < segs; s++)
        {
            uint i0 = baseIdx + (uint)(s * 2);
            uint i1 = baseIdx + (uint)(s * 2 + 1);
            uint i2 = baseIdx + (uint)(((s + 1) % segs) * 2);
            uint i3 = baseIdx + (uint)(((s + 1) % segs) * 2 + 1);
            indices.Add(i0); indices.Add(i2); indices.Add(i1);
            indices.Add(i2); indices.Add(i3); indices.Add(i1);
        }
    }

    internal static void AddDiscCylinder(
        List<GpuMeshVertex> verts, List<uint> indices,
        Vector3 p0, Vector3 p1, float radius, int segs, float matTag, float glow = 0f)
    {
        AddCylinder(verts, indices, p0, p1, radius, segs, matTag, glow);

        Vector3 axis = Vector3.Normalize(p1 - p0);
        Vector3 helper = MathF.Abs(axis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        Vector3 u = Vector3.Normalize(Vector3.Cross(helper, axis));
        Vector3 v = Vector3.Cross(axis, u);

        float sign = matTag > 3.5f ? -1f : 1f;
        // Top & bottom caps
        uint cTop = (uint)verts.Count;
        verts.Add(new GpuMeshVertex { Position = p0, Normal = -axis, Ao = 0.95f * sign, Curvature = glow });
        for (int s = 0; s < segs; s++)
        {
            float a = s * (MathF.PI * 2f / segs);
            Vector3 r = MathF.Cos(a) * u + MathF.Sin(a) * v;
            verts.Add(new GpuMeshVertex { Position = p0 + r * radius, Normal = -axis, Ao = 0.95f * sign, Curvature = glow });
        }
        for (int s = 0; s < segs; s++)
        {
            indices.Add(cTop);
            indices.Add(cTop + 1 + (uint)((s + 1) % segs));
            indices.Add(cTop + 1 + (uint)s);
        }

        uint cBot = (uint)verts.Count;
        verts.Add(new GpuMeshVertex { Position = p1, Normal = axis, Ao = 0.85f * sign, Curvature = glow });
        for (int s = 0; s < segs; s++)
        {
            float a = s * (MathF.PI * 2f / segs);
            Vector3 r = MathF.Cos(a) * u + MathF.Sin(a) * v;
            verts.Add(new GpuMeshVertex { Position = p1 + r * radius, Normal = axis, Ao = 0.85f * sign, Curvature = glow });
        }
        for (int s = 0; s < segs; s++)
        {
            indices.Add(cBot);
            indices.Add(cBot + 1 + (uint)s);
            indices.Add(cBot + 1 + (uint)((s + 1) % segs));
        }
    }

    private static void AddThinPlate(
        List<GpuMeshVertex> verts, List<uint> indices,
        Vector3 topCenter, Vector3 botCenter, Vector3 halfSpan, Vector3 normal, float halfThick, float matTag)
    {
        for (int side = -1; side <= 1; side += 2)
        {
            Vector3 n = normal * side;
            Vector3 off = n * halfThick;
            uint b = (uint)verts.Count;
            verts.Add(new GpuMeshVertex { Position = topCenter - halfSpan + off, Normal = n, Ao = 0.94f, Curvature = 0f });
            verts.Add(new GpuMeshVertex { Position = topCenter + halfSpan + off, Normal = n, Ao = 0.94f, Curvature = 0f });
            verts.Add(new GpuMeshVertex { Position = botCenter + halfSpan + off, Normal = n, Ao = 0.90f, Curvature = 0f });
            verts.Add(new GpuMeshVertex { Position = botCenter - halfSpan + off, Normal = n, Ao = 0.90f, Curvature = 0f });

            if (side > 0)
            {
                indices.Add(b); indices.Add(b + 1); indices.Add(b + 2);
                indices.Add(b); indices.Add(b + 2); indices.Add(b + 3);
            }
            else
            {
                indices.Add(b); indices.Add(b + 2); indices.Add(b + 1);
                indices.Add(b); indices.Add(b + 3); indices.Add(b + 2);
            }
        }
    }
}
