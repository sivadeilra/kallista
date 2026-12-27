using System.Numerics;
using Kallista.Exhibits.GpuLeeward;

namespace Kallista.Exhibits.GpuLittoral;

/// <summary>
/// A persistent intertidal sea star (Asterias) witness that creeps slowly (~1.8 cm/s)
/// across the wet swash zone throughout every tableau and never resets between scenes.
///
/// Its five tapering arms flex via slow coordinated tube-foot waves, conform to 6 live
/// GPU sand-bed elevation probes (center + 5 arm tips), flatten tightly against the bed
/// when a fast wave bore surges over it, and retain a glossy wet sheen after submergence.
/// </summary>
internal sealed class SeaStar
{
    public const int ArmCount = 5;
    private const int SpineSegs = 13;
    private const int RingSegs = 10;
    private const float ArmLength = 0.130f;
    private const float DiscRadius = 0.034f;

    private bool _initialized;
    private Vector2 _posXZ = new(-0.14f, -0.32f);
    private float _heading = 0.35f;      // direction of slow tube-foot travel in XZ
    private float _bodyYaw = 0.12f;      // orientation of arm 0 (sea stars lead with whichever arm points along heading!)
    private double _gaitPhase;
    private float _hunker;               // [0..1] flattens body & tips when fast surf washes over it
    private float _wetness = 0.85f;      // [0..1] glossy wet aboral skin sheen

    // Smoothed live bed elevations at center [0] + 5 arm tips [1..5]
    private readonly float[] _bedH = new float[6];
    private bool _bedInitialized;

    public Vector2 PositionXZ => _posXZ;
    public float Wetness => _wetness;

    public void EnsureInitialized(int seed)
    {
        if (_initialized) return;
        _initialized = true;
        var rng = new Random(seed * 48271 + 11);
        // Start on the upper-mid foreground intertidal slope where waves advance over it & retreat to expose it clearly!
        _posXZ = new Vector2(0.08f + (float)rng.NextDouble() * 0.24f, -0.44f);
        _heading = (float)(rng.NextDouble() * Math.PI * 2.0);
        _bodyYaw = (float)(rng.NextDouble() * Math.PI * 2.0);
        for (int i = 0; i < 6; i++)
            _bedH[i] = LittoralScene.BaselineBedHeight(_posXZ.X, _posXZ.Y);
    }

    /// <summary>Writes 6 world XZ probe points (center + 5 arm tips) for GPU bed &amp; water readback.</summary>
    public void FillProbePoints(Span<Vector4> dst6)
    {
        dst6[0] = new Vector4(_posXZ.X, 0f, _posXZ.Y, 0f);
        for (int a = 0; a < ArmCount; a++)
        {
            float ang = _bodyYaw + a * (MathF.PI * 2f / ArmCount);
            Vector2 tip = _posXZ + new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * (ArmLength * 0.88f);
            dst6[1 + a] = new Vector4(tip.X, 0f, tip.Y, 0f);
        }
    }

    /// <summary>
    /// Advances the starfish's slow tube-foot creep, obstacle avoidance, and surf hunkering.
    /// Each probe is (z_bed, waterDepth, u_water, v_water).
    /// </summary>
    public void Step(float dt, ReadOnlySpan<Vector4> probes6, IReadOnlyList<PlacedInstance> placed)
    {
        // Smooth bed height probes so sand-bed scouring/slumping never makes the arms jitter
        for (int i = 0; i < 6; i++)
        {
            float rawBed = probes6[i].X;
            if (!float.IsFinite(rawBed) || rawBed <= -1f)
                rawBed = LittoralScene.BaselineBedHeight(_posXZ.X, _posXZ.Y);

            if (!_bedInitialized)
                _bedH[i] = rawBed;
            else
                _bedH[i] += (rawBed - _bedH[i]) * Math.Clamp(dt * 7.5f, 0f, 1f);
        }
        _bedInitialized = true;

        float waterDepth = float.IsFinite(probes6[0].Y) ? MathF.Max(0f, probes6[0].Y) : 0f;
        Vector2 waterVel = (float.IsFinite(probes6[0].Z) && float.IsFinite(probes6[0].W))
            ? new Vector2(probes6[0].Z, probes6[0].W) : Vector2.Zero;
        float flowSpd = waterVel.Length();

        // Cling flat when a fast swash bore or strong backwash rushes over the sea star
        float targetHunker = Math.Clamp((flowSpd - 0.28f) / 0.85f, 0f, 1f);
        _hunker += (targetHunker - _hunker) * Math.Clamp(dt * (targetHunker > _hunker ? 8.0f : 1.6f), 0f, 1f);

        // Wetness saturates immediately under water and dries very slowly in air
        if (waterDepth > 0.002f)
            _wetness = MathF.Min(1f, _wetness + dt * 6.0f);
        else
            _wetness *= MathF.Exp(-dt / 24.0f);

        // Slow, patient intertidal wander (~1.7 cm/s, pausing slightly while hunkered under a heavy bore)
        _gaitPhase += dt * (1.0 - 0.55 * _hunker);
        float wanderTurn = MathF.Sin((float)(_gaitPhase * 0.19)) * 0.11f
                         + MathF.Sin((float)(_gaitPhase * 0.07 + 1.3)) * 0.08f;

        // Keep the starfish wandering on the visible foreground intertidal beach [+0.02..+0.54] x [-0.68..-0.22]
        Vector2 steer = Vector2.Zero;
        if (_posXZ.X <  0.02f) steer.X += ( 0.02f - _posXZ.X) * 3.0f;
        if (_posXZ.X >  0.54f) steer.X -= (_posXZ.X -  0.54f) * 3.0f;
        if (_posXZ.Y < -0.68f) steer.Y += (-0.68f - _posXZ.Y) * 3.0f;
        if (_posXZ.Y > -0.22f) steer.Y -= (_posXZ.Y - -0.22f) * 3.0f;

        // Gently curve around placed sculptures & basalt polyhedra
        foreach (var inst in placed)
        {
            Vector2 c = new(inst.Position.X, inst.Position.Z);
            Vector2 d = _posXZ - c;
            float dist = d.Length();
            float clearR = inst.Model.HorizontalRadius * inst.Scale + ArmLength + 0.055f;
            if (dist < clearR && dist > 1e-4f)
            {
                float push = (clearR - dist) / clearR;
                steer += (d / dist) * (push * 3.8f);
                // If a newly faded-in statue happened to land close, glide gently clear
                if (dist < clearR - 0.03f)
                    _posXZ += (d / dist) * ((clearR - 0.03f - dist) * Math.Clamp(dt * 3.0f, 0f, 0.5f));
            }
        }

        Vector2 dir = new(MathF.Cos(_heading), MathF.Sin(_heading));
        Vector2 sumDir = dir + steer * 0.65f;
        Vector2 desired = sumDir.LengthSquared() > 1e-6f ? Vector2.Normalize(sumDir) : dir;
        float desiredAng = MathF.Atan2(desired.Y, desired.X);
        float deltaAng = WrapAngle(desiredAng - _heading);
        _heading = WrapAngle(_heading + deltaAng * Math.Clamp(dt * 1.1f, 0f, 1f) + wanderTurn * dt);

        float creepSpeed = 0.0175f * (1f - 0.68f * _hunker);
        _posXZ += new Vector2(MathF.Cos(_heading), MathF.Sin(_heading)) * (creepSpeed * dt);
        _posXZ.X = Math.Clamp(_posXZ.X, -0.82f, 0.72f);
        _posXZ.Y = Math.Clamp(_posXZ.Y, -0.82f, 0.82f);

        // Very slow whole-disc rotation (~0.004 rad/s)
        _bodyYaw = WrapAngle(_bodyYaw + MathF.Sin((float)(_gaitPhase * 0.11)) * 0.0045f * dt);
    }

    private static float WrapAngle(float a)
    {
        while (a > MathF.PI) a -= MathF.PI * 2f;
        while (a < -MathF.PI) a += MathF.PI * 2f;
        return a;
    }

    /// <summary>
    /// Appends the 3-D articulated 5-arm sea star mesh conformed to the live foreshore bed.
    /// Encodes Ao in [0..1] and Curvature = dermal ossicle ridge mask + wetness hint.
    /// </summary>
    public void AppendMesh(List<GpuMeshVertex> verts, List<uint> indices)
    {
        Vector2 moveDir = new(MathF.Cos(_heading), MathF.Sin(_heading));
        float flatten = 1f - 0.28f * _hunker;
        float centerBed = _bedH[0] + 0.0015f;

        // Build each of the 5 tapering arms from central disc rim out to sensory tip
        for (int a = 0; a < ArmCount; a++)
        {
            float baseAng = _bodyYaw + a * (MathF.PI * 2f / ArmCount);
            Vector2 armDir = new(MathF.Cos(baseAng), MathF.Sin(baseAng));
            Vector2 armPerp = new(-armDir.Y, armDir.X);

            // How much this arm leads the current travel direction [-1..+1]
            float leadAlign = Vector2.Dot(armDir, moveDir);
            float armPhase = (float)(_gaitPhase * 1.35) - a * 1.2566f;

            uint armBaseV = (uint)verts.Count;

            for (int s = 0; s <= SpineSegs; s++)
            {
                float u = (float)s / SpineSegs; // 0 = central disc center, 1 = arm tip
                float rDist = u * ArmLength;

                // Subtle S-curve tube-foot lateral reach + exploratory tip curl on leading arm
                float swayAmp = 0.0095f * u * u * (0.65f + 0.55f * MathF.Max(0f, leadAlign));
                float latOff = MathF.Sin(armPhase - u * 2.6f) * swayAmp;
                float reachExt = (leadAlign > 0.2f ? 0.0045f * leadAlign : 0f) * MathF.Sin(armPhase) * u;

                Vector2 spineXZ = _posXZ + armDir * (rDist + reachExt) + armPerp * latOff;

                // Leading arm tip lifts ~3 mm in calm water to taste the current, hunkering flat in surf!
                // (MeshVS adds the exact current-frame GPU BedIn height so the starfish NEVER sinks into moving sand!)
                float tipLift = MathF.Max(0f, leadAlign) * MathF.Pow(MathF.Max(0f, u - 0.68f) / 0.32f, 1.6f)
                              * (0.0042f * (0.55f + 0.45f * MathF.Sin(armPhase + 0.8f))) * (1f - _hunker);

                // Organic Asterias cross-section width & aboral arch height
                float halfW = float.Lerp(0.025f, 0.0035f, MathF.Pow(u, 0.82f)) * (1f + 0.08f * MathF.Sin(u * MathF.PI));
                float archH = float.Lerp(0.022f, 0.0035f, MathF.Pow(u, 0.76f)) * flatten;

                Vector2 tangXZ = armDir;
                Vector2 normXZ = armPerp;

                for (int k = 0; k <= RingSegs; k++)
                {
                    float th = (float)k / RingSegs * MathF.PI * 2f; // 0..2pi around arm cross-section
                    float cT = MathF.Cos(th);
                    float sT = MathF.Sin(th);

                    float yRel;
                    if (sT >= 0f)
                    {
                        float carinalPeak = MathF.Pow(sT, 0.78f) + 0.14f * MathF.Pow(MathF.Max(0f, 1f - MathF.Abs(cT) * 2.2f), 2f);
                        yRel = archH * (0.22f + 0.78f * carinalPeak);
                    }
                    else
                    {
                        yRel = archH * (0.22f + 0.14f * sT);
                    }

                    Vector3 pos = new(
                        spineXZ.X + normXZ.X * (cT * halfW),
                        tipLift + yRel,
                        spineXZ.Y + normXZ.Y * (cT * halfW));

                    Vector3 nrm = Vector3.Normalize(new Vector3(
                        normXZ.X * cT * 0.85f + tangXZ.X * (u > 0.85f ? 0.35f : 0.06f),
                        sT >= 0f ? (0.35f + 0.85f * sT) : -0.65f,
                        normXZ.Y * cT * 0.85f + tangXZ.Y * (u > 0.85f ? 0.35f : 0.06f)));

                    float ao = sT >= 0f ? float.Lerp(0.58f, 1.0f, sT) : 0.22f;
                    // Encode carinal tubercle ridge prominence in [0..1] (plus wetness read from cbuffer)
                    float ridge = sT > 0.25f ? MathF.Pow(sT, 1.5f) * (1f - 0.5f * u) : 0f;

                    verts.Add(new GpuMeshVertex
                    {
                        Position = pos,
                        Normal = nrm,
                        Ao = ao,
                        Curvature = ridge,
                    });
                }
            }

            int ringStride = RingSegs + 1;
            for (int s = 0; s < SpineSegs; s++)
            {
                for (int k = 0; k < RingSegs; k++)
                {
                    uint i00 = armBaseV + (uint)(s * ringStride + k);
                    uint i10 = armBaseV + (uint)((s + 1) * ringStride + k);
                    uint i11 = armBaseV + (uint)((s + 1) * ringStride + k + 1);
                    uint i01 = armBaseV + (uint)(s * ringStride + k + 1);

                    indices.Add(i00); indices.Add(i10); indices.Add(i11);
                    indices.Add(i00); indices.Add(i11); indices.Add(i01);
                }
            }
        }

        // Smooth central aboral dome cap uniting the 5 arm bases (relative to GPU bed!)
        uint capCenterIdx = (uint)verts.Count;
        float discTopY = 0.0245f * flatten;
        verts.Add(new GpuMeshVertex
        {
            Position = new Vector3(_posXZ.X, discTopY, _posXZ.Y),
            Normal = Vector3.UnitY,
            Ao = 1.0f,
            Curvature = 0.95f,
        });

        const int CapRim = 20;
        uint capRimStart = (uint)verts.Count;
        for (int i = 0; i <= CapRim; i++)
        {
            float ang = _bodyYaw + (float)i / CapRim * MathF.PI * 2f;
            float starWave = 1f + 0.18f * MathF.Cos((ang - _bodyYaw) * ArmCount);
            float r = DiscRadius * 0.96f * starWave;
            Vector2 p2 = _posXZ + new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * r;
            Vector3 nrm = Vector3.Normalize(new Vector3(MathF.Cos(ang) * 0.42f, 1.0f, MathF.Sin(ang) * 0.42f));
            verts.Add(new GpuMeshVertex
            {
                Position = new Vector3(p2.X, 0.0165f * flatten, p2.Y),
                Normal = nrm,
                Ao = 0.86f,
                Curvature = 0.55f,
            });
        }

        for (int i = 0; i < CapRim; i++)
        {
            indices.Add(capCenterIdx);
            indices.Add(capRimStart + (uint)(i + 1));
            indices.Add(capRimStart + (uint)i);
        }
    }
}
