using System.Numerics;

namespace Kallista.Exhibits.GpuLeeward;

internal enum BannerStyle
{
    Vexillum, // Roman crossbar standard (oxide-crimson square banner hung from weathervaning patibulum)
    Pennant,  // Minimalist vertical-hoist tapered linen standard
}

/// <summary>
/// A physical XPBD / Verlet cloth standard planted on the vitrine floor and driven by
/// live 3-D fluid velocity probes across its surface.
/// Automatically pairs a Roman Vexillum (crossbar standard) with classical busts
/// (Caesar, Socrates &amp; Seneca, Napoleon) and a minimalist raw-linen pennant elsewhere.
/// </summary>
internal sealed class WindBanner
{
    private const int Cols = 22;
    private const int Rows = 20;
    private const int NodeCount = Cols * Rows;

    private struct Constraint
    {
        public int A, B;
        public float RestLen;
        public float Compliance;
    }

    private readonly Vector3[] _pos = new Vector3[NodeCount];
    private readonly Vector3[] _prevPos = new Vector3[NodeCount];
    private readonly Vector3[] _normals = new Vector3[NodeCount];
    private readonly float[] _invMass = new float[NodeCount];
    private readonly List<Constraint> _constraints = new(NodeCount * 6);

    private Vector3 _basePos = new(-0.34f, 0f, 0.44f);
    private BannerStyle _style = BannerStyle.Vexillum;

    private const float StaffHeight = 0.88f;
    private const float StaffRadius = 0.0085f;
    private const float CrossbarY = 0.73f;
    private const float CrossbarHalfW = 0.155f;
    private const float VexWidth = 0.28f;
    private const float VexHeight = 0.45f;

    private const float PenTopY = 0.80f;
    private const float PenLuffH = 0.23f;
    private const float PenFlyH = 0.105f;
    private const float PenLength = 0.40f;

    // Crossbar yaw angle for Vexillum (rotates around staff into shifting winds with cord restoring torque)
    private float _barYaw;
    private float _barYawVel;
    private double _time;

    public BannerStyle Style => _style;
    public float ClothMaterialKind => _style == BannerStyle.Vexillum ? 5f : 6f;
    public Vector3 BasePos => _basePos;

    /// <summary>Returns 12 probe world positions (4x3 grid) spanning the banner's active flight volume.</summary>
    public void FillFluidProbePoints(Span<Vector3> dst12)
    {
        for (int r = 0; r < 3; r++)
        {
            int rowIdx = (r * (Rows - 1)) / 2;
            for (int c = 0; c < 4; c++)
            {
                int colIdx = (c * (Cols - 1)) / 3;
                dst12[r * 4 + c] = _pos[rowIdx * Cols + colIdx];
            }
        }
    }

    public void Reset(IReadOnlyList<PlacedInstance> placed, Vector3 chimeAnchor, Random rng)
    {
        bool hasRomanBust = placed.Any(p =>
            p.Model.Asset.Name.Contains("Caesar", StringComparison.OrdinalIgnoreCase) ||
            p.Model.Asset.Name.Contains("Socrates", StringComparison.OrdinalIgnoreCase) ||
            p.Model.Asset.Name.Contains("Napoleon", StringComparison.OrdinalIgnoreCase));

        _style = hasRomanBust ? BannerStyle.Vexillum : BannerStyle.Pennant;

        // Pick a gallery-flank floor position with generous downwind fly clearance across all tableaux and away from the chime
        ReadOnlySpan<Vector2> spots = stackalloc Vector2[]
        {
            new(-0.22f,  0.60f),
            new(-0.24f, -0.60f),
            new( 0.08f,  0.62f),
            new( 0.10f, -0.62f),
            new(-0.74f, -0.02f),
        };

        Vector2 bestXZ = spots[0];
        float bestScore = -100f;
        foreach (var sp in spots)
        {
            float minSep = 10f;
            foreach (var inst in placed)
            {
                float d = Vector2.Distance(sp, new Vector2(inst.Position.X, inst.Position.Z))
                        - (inst.Model.HorizontalRadius * inst.Scale + 0.17f);
                if (d < minSep) minSep = d;
            }
            float chimeDist = Vector2.Distance(sp, new Vector2(chimeAnchor.X, chimeAnchor.Z));
            float score = minSep + MathF.Min(0.35f, chimeDist * 0.25f);
            if (score > bestScore)
            {
                bestScore = score;
                bestXZ = sp;
            }
        }

        _basePos = new Vector3(bestXZ.X, 0f, bestXZ.Y);
        _barYaw = 0f;
        _barYawVel = 0f;
        _time = 0.0;

        BuildClothTopology();
    }

    private void BuildClothTopology()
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
                if (_style == BannerStyle.Vexillum)
                {
                    // Hung from horizontal crossbar along +Z (facing +X wind!)
                    float zOff = (u - 0.5f) * VexWidth;
                    float yOff = CrossbarY - v * VexHeight;
                    p = _basePos + new Vector3(0.014f, yOff, zOff);
                    // Top row pinned to crossbar; lower hem weighted like fringed Roman wool so gales belly it into a 3D sail!
                    float hemWeight = v > 0.82f ? 0.32f : (0.95f - 0.25f * v);
                    _invMass[idx] = (r == 0) ? 0f : hemWeight;
                }
                else
                {
                    // Side-hoisted tapered pennant streaming along +X from vertical staff
                    float xOff = StaffRadius * 1.3f + u * PenLength;
                    float halfH = 0.5f * (PenLuffH + (PenFlyH - PenLuffH) * u);
                    float yMid = PenTopY - PenLuffH * 0.5f;
                    float yOff = yMid + (0.5f - v) * (halfH * 2f);
                    p = _basePos + new Vector3(xOff, yOff, 0f);
                    // Left column (c == 0) pinned to staff luff rings
                    _invMass[idx] = (c == 0) ? 0f : 1.0f;
                }

                _pos[idx] = p;
                _prevPos[idx] = p;
            }
        }

        void AddSpring(int i0, int i1, float compliance)
        {
            float rest = Vector3.Distance(_pos[i0], _pos[i1]);
            _constraints.Add(new Constraint { A = i0, B = i1, RestLen = rest, Compliance = compliance });
        }

        for (int r = 0; r < Rows; r++)
        {
            for (int c = 0; c < Cols; c++)
            {
                int i = r * Cols + c;
                // Structural
                if (c + 1 < Cols) AddSpring(i, i + 1, 0f);
                if (r + 1 < Rows) AddSpring(i, i + Cols, 0f);
                // Shear
                if (c + 1 < Cols && r + 1 < Rows)
                {
                    AddSpring(i, i + Cols + 1, 0.0002f);
                    AddSpring(i + 1, i + Cols, 0.0002f);
                }
                // 2-hop Bending (gives authentic woven cloth body instead of crinkly foil)
                if (c + 2 < Cols) AddSpring(i, i + 2, 0.0018f);
                if (r + 2 < Rows) AddSpring(i, i + 2 * Cols, 0.0018f);
            }
        }

        RecomputeNormals();
    }

    public void Step(float dt, ReadOnlySpan<Vector4> windAndSandProbes12, float turbulence)
    {
        _time += dt;
        const int Substeps = 3;
        const int SolverIters = 6;
        float subDt = dt / Substeps;

        // Average wind at banner to weathervane the Vexillum crossbar gently
        Vector3 avgWind = Vector3.Zero;
        for (int i = 0; i < 12; i++)
            avgWind += new Vector3(windAndSandProbes12[i].X, windAndSandProbes12[i].Y, windAndSandProbes12[i].Z);
        avgWind /= 12f;

        if (_style == BannerStyle.Vexillum)
        {
            float targetYaw = Math.Clamp(MathF.Atan2(avgWind.Z, MathF.Max(0.2f, avgWind.X)), -1.05f, 1.05f);
            float torque = (targetYaw - _barYaw) * 5.5f * Math.Clamp(avgWind.Length() * 0.55f, 0.15f, 1.4f)
                         - _barYaw * 0.85f; // cord suspension centering
            _barYawVel += (torque - _barYawVel * 3.2f) * dt;
            _barYaw = Math.Clamp(_barYaw + _barYawVel * dt, -1.10f, 1.10f);
        }

        Vector3 barRight = new(-MathF.Sin(_barYaw), 0f, MathF.Cos(_barYaw));
        Vector3 barFwd   = new( MathF.Cos(_barYaw), 0f, MathF.Sin(_barYaw));

        for (int sub = 0; sub < Substeps; sub++)
        {
            // 1. Update pinned attachment nodes
            if (_style == BannerStyle.Vexillum)
            {
                Vector3 barCenter = _basePos + new Vector3(0f, CrossbarY, 0f) + barFwd * 0.014f;
                for (int c = 0; c < Cols; c++)
                {
                    float u = (float)c / (Cols - 1);
                    Vector3 pin = barCenter + barRight * ((u - 0.5f) * VexWidth);
                    _pos[c] = pin;
                    _prevPos[c] = pin;
                }
            }
            else
            {
                float yMid = PenTopY - PenLuffH * 0.5f;
                Vector2 wDir2 = new(avgWind.X, avgWind.Z);
                Vector2 luffDir = wDir2.LengthSquared() > 1e-4f ? Vector2.Normalize(wDir2) : new Vector2(1f, 0f);
                for (int r = 0; r < Rows; r++)
                {
                    float v = (float)r / (Rows - 1);
                    int idx = r * Cols;
                    Vector3 pin = _basePos + new Vector3(
                        luffDir.X * StaffRadius * 1.25f,
                        yMid + (0.5f - v) * PenLuffH,
                        luffDir.Y * StaffRadius * 1.25f);
                    _pos[idx] = pin;
                    _prevPos[idx] = pin;
                }
            }

            // 2. Compute aerodynamic lift/drag + gravity per node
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
                    Vector4 probe = SampleBilinearProbe(windAndSandProbes12, u, v);
                    Vector3 wind = new(probe.X, probe.Y, probe.Z);

                    // Add traveling vortex-shedding flutter wave along cloth so flags ripple authentically in fast streams
                    float windSpd = wind.Length();
                    float flutterPhase = (float)(_time * (6.5 + windSpd * 3.8)) - (u + v * 0.6f) * 9.5f;
                    float flutterAmp = (0.14f + 0.34f * turbulence) * Math.Clamp((windSpd - 0.55f) * 0.7f, 0f, 1.5f);
                    Vector3 n = _normals[idx];
                    wind += n * (MathF.Sin(flutterPhase) * flutterAmp);

                    Vector3 rel = wind - vel;
                    float relSpd = rel.Length();
                    float vn = Vector3.Dot(rel, n);
                    Vector3 vTang = rel - vn * n;

                    // Normal pressure (bluff cloth drag/lift) + tangential skin drag + gravity
                    float clothAeroScale = _style == BannerStyle.Vexillum ? 3.8f : 6.4f;
                    Vector3 aeroAcc = n * (vn * MathF.Abs(vn) * clothAeroScale)
                                    + vTang * (relSpd * 1.15f);
                    Vector3 gravity = new(0f, _style == BannerStyle.Vexillum ? -4.8f : -3.1f, 0f);

                    Vector3 next = _pos[idx] + vel * (subDt * 0.992f) + (gravity + aeroAcc * im) * (subDt * subDt);
                    _prevPos[idx] = _pos[idx];
                    _pos[idx] = next;
                }
            }

            // 3. XPBD distance constraints + staff cylinder & floor collision
            float dtSq = subDt * subDt;
            for (int it = 0; it < SolverIters; it++)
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

                    float alpha = con.Compliance / dtSq;
                    float corr = (len - con.RestLen) / (wSum + alpha);
                    Vector3 dir = diff / len;

                    if (wA > 0f) _pos[con.A] += dir * (wA * corr);
                    if (wB > 0f) _pos[con.B] -= dir * (wB * corr);
                }

                // Keep cloth outside vertical staff cylinder, above vitrine floor, AND resting on live 3-D sand drifts!
                for (int r = 0; r < Rows; r++)
                {
                    float v = (float)r / (Rows - 1);
                    for (int c = 0; c < Cols; c++)
                    {
                        int i = r * Cols + c;
                        if (_invMass[i] <= 0f) continue;
                        Vector3 p = _pos[i];
                        if (p.Y < 0.02f) p.Y = 0.02f;

                        float u = (float)c / (Cols - 1);
                        float dSand = SampleBilinearProbe(windAndSandProbes12, u, v).W;
                        if (dSand < 0.015f)
                        {
                            // Drape & drag hem softly across the top of the sand/snow dune with dry granular friction
                            p.Y += (0.015f - dSand) * 0.55f;
                            _prevPos[i] = Vector3.Lerp(_prevPos[i], p, 0.20f);
                        }

                        float dx = p.X - _basePos.X;
                        float dz = p.Z - _basePos.Z;
                        float rSq = dx * dx + dz * dz;
                        const float minR = StaffRadius + 0.005f;
                        if (p.Y < StaffHeight && rSq < minR * minR)
                        {
                            float rad = MathF.Sqrt(rSq);
                            if (rad > 1e-5f) { dx /= rad; dz /= rad; } else { dx = 1f; dz = 0f; }
                            p.X = _basePos.X + dx * minR;
                            p.Z = _basePos.Z + dz * minR;
                        }
                        _pos[i] = p;
                    }
                }
            }
        }

        RecomputeNormals();
    }

    public void AppendStaffMesh(List<GpuMeshVertex> verts, List<uint> indices)
    {
        Vector3 top = _basePos + new Vector3(0f, StaffHeight, 0f);
        // Slender bronze staff + subtle base plinth disc + spear finial tip (Mat = 3)
        WindChime.AddDiscCylinder(verts, indices, _basePos + new Vector3(0f, 0.012f, 0f), _basePos, 0.036f, 16, matTag: 3f);
        WindChime.AddCylinder(verts, indices, _basePos, top, StaffRadius, 12, matTag: 3f);
        // Finial cone
        WindChime.AddDiscCylinder(verts, indices, top + new Vector3(0f, 0.038f, 0f), top, 0.002f, 8, matTag: 3f);

        if (_style == BannerStyle.Vexillum)
        {
            Vector3 barRight = new(-MathF.Sin(_barYaw), 0f, MathF.Cos(_barYaw));
            Vector3 barFwd   = new( MathF.Cos(_barYaw), 0f, MathF.Sin(_barYaw));
            Vector3 barCenter = _basePos + new Vector3(0f, CrossbarY, 0f) + barFwd * 0.014f;
            Vector3 bL = barCenter - barRight * CrossbarHalfW;
            Vector3 bR = barCenter + barRight * CrossbarHalfW;

            WindChime.AddDiscCylinder(verts, indices, bL, bR, 0.0055f, 10, matTag: 3f);
            // Diagonal suspension cords from staff finial to crossbar ends
            Vector3 cordApex = _basePos + new Vector3(0f, StaffHeight - 0.02f, 0f);
            WindChime.AddCylinder(verts, indices, cordApex, bL + barRight * 0.015f, 0.0014f, 5, matTag: 4f);
            WindChime.AddCylinder(verts, indices, cordApex, bR - barRight * 0.015f, 0.0014f, 5, matTag: 4f);
        }
    }

    public void AppendClothMesh(List<GpuMeshVertex> verts, List<uint> indices)
    {
        // Emit front & back faces with properly oriented normals so lighting, self-shadowing,
        // and translucent key-light sheen read cleanly from every orbit angle!
        for (int side = 0; side < 2; side++)
        {
            float nSign = side == 0 ? 1f : -1f;
            uint baseIdx = (uint)verts.Count;

            for (int r = 0; r < Rows; r++)
            {
                float v = (float)r / (Rows - 1);
                for (int c = 0; c < Cols; c++)
                {
                    float u = (float)c / (Cols - 1);
                    int idx = r * Cols + c;
                    Vector3 n = _normals[idx] * nSign;
                    // Pack border/hem distance into Curvature so shader can render subtle woven hem border!
                    float border = MathF.Min(MathF.Min(u, 1f - u), MathF.Min(v, 1f - v));
                    verts.Add(new GpuMeshVertex
                    {
                        Position = _pos[idx] + n * 0.0008f,
                        Normal = n,
                        Ao = 0.88f + 0.12f * (1f - v),
                        Curvature = border,
                    });
                }
            }

            for (int r = 0; r < Rows - 1; r++)
            {
                for (int c = 0; c < Cols - 1; c++)
                {
                    uint i0 = baseIdx + (uint)(r * Cols + c);
                    uint i1 = i0 + 1;
                    uint i2 = i0 + Cols;
                    uint i3 = i2 + 1;

                    if (side == 0)
                    {
                        indices.Add(i0); indices.Add(i2); indices.Add(i1);
                        indices.Add(i1); indices.Add(i2); indices.Add(i3);
                    }
                    else
                    {
                        indices.Add(i0); indices.Add(i1); indices.Add(i2);
                        indices.Add(i1); indices.Add(i3); indices.Add(i2);
                    }
                }
            }
        }
    }

    private void RecomputeNormals()
    {
        Array.Clear(_normals, 0, NodeCount);
        for (int r = 0; r < Rows - 1; r++)
        {
            for (int c = 0; c < Cols - 1; c++)
            {
                int i0 = r * Cols + c, i1 = i0 + 1, i2 = i0 + Cols, i3 = i2 + 1;
                Vector3 nA = Vector3.Cross(_pos[i2] - _pos[i0], _pos[i1] - _pos[i0]);
                Vector3 nB = Vector3.Cross(_pos[i2] - _pos[i1], _pos[i3] - _pos[i1]);
                _normals[i0] += nA; _normals[i2] += nA; _normals[i1] += nA;
                _normals[i1] += nB; _normals[i2] += nB; _normals[i3] += nB;
            }
        }
        for (int i = 0; i < NodeCount; i++)
        {
            float l = _normals[i].Length();
            _normals[i] = l > 1e-8f ? _normals[i] / l : Vector3.UnitZ;
        }
    }

    private static Vector4 SampleBilinearProbe(ReadOnlySpan<Vector4> p12, float u, float v)
    {
        float gx = Math.Clamp(u * 3f, 0f, 3f);
        float gy = Math.Clamp(v * 2f, 0f, 2f);
        int x0 = Math.Min(2, (int)gx), x1 = x0 + 1;
        int y0 = Math.Min(1, (int)gy), y1 = y0 + 1;
        float tx = gx - x0, ty = gy - y0;

        Vector4 top = Vector4.Lerp(p12[y0 * 4 + x0], p12[y0 * 4 + x1], tx);
        Vector4 bot = Vector4.Lerp(p12[y1 * 4 + x0], p12[y1 * 4 + x1], tx);
        return Vector4.Lerp(top, bot, ty);
    }
}
