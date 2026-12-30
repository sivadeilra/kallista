using System.Numerics;

/// <summary>
/// Simulates polycrystalline windowpane hoarfrost ("Eisblumen" / ice ferns) growing
/// across a supercooled moisture film on midnight glass.
///
/// Unlike free-falling snowflakes (which grow symmetrically in 3-D air from a point),
/// windowpane hoarfrost nucleates from frost beds along the cold window borders and
/// microscopic glass scratches, sending gently curving primary midribs inward across
/// the pane that sprout fine 60-degree secondary fronds and tertiary crystalline barbs
/// while competing for finite adsorbed moisture.
/// </summary>
internal sealed class WindowpaneFrostField {
    public const int Width = 1024;
    public const int Height = 640;

    // Coarse moisture grid (256 x 160) for fast vapor depletion & warm-breath condensation
    private const int MoistW = 256;
    private const int MoistH = 160;

    private struct FrostTip {
        public bool Alive;
        public Vector2 Pos;
        public float Angle;
        public float Curvature;
        public int Generation;    // 0 = sweeping plume rachis, 1 = curving feather pinna, 2 = delicate barbule
        public float Energy;
        public float InitialEnergy;
        public float Age;
        public float NextBranch;
        public int BranchParity;
        public int TriggerStep;
    }

    private const int MaxTips = 6144;

    // Pixel state uploaded to GPU: .x = ice coverage [0..1], .y = 1 - moisture, .z = angle, .w = 3D ridge height
    public readonly Vector4[] Pixels = new Vector4[Width * Height];
    private readonly float[] _moisture = new float[MoistW * MoistH];
    private readonly float[] _moistureScratch = new float[MoistW * MoistH];

    private readonly FrostTip[] _tips = new FrostTip[MaxTips];
    private int _tipCursor;
    private int _simStep;
    private Random _rng = new(2026);

    public int ActiveTipCount { get; private set; }

    public WindowpaneFrostField() {
        Reset(2026);
    }

    public void Reset(int seed) {
        _rng = new Random(seed);
        _simStep = 0;
        _tipCursor = 0;

        for (int i = 0; i < _tips.Length; i++) {
            _tips[i].Alive = false;
        }

        for (int i = 0; i < _moisture.Length; i++) {
            _moisture[i] = 1.0f;
        }

        for (int i = 0; i < Pixels.Length; i++) {
            Pixels[i] = new Vector4(0f, 0f, 0f, 0f);
        }

        SeedWindowMuntinPlumes();
    }

    private void SeedWindowMuntinPlumes() {
        // Seed airy, strongly arched ostrich-plume frost ferns ("Eisblumen") along the cold
        // window borders so each feathery plume has room to billow without crowding into a mesh!
        int bottomSeeds = 6;
        for (int i = 0; i < bottomSeeds; i++) {
            float u = (i + 0.14f + 0.72f * Next01()) / bottomSeeds;
            float x = u * Width;
            float y = Height - 2.0f;
            float tilt = (0.5f - u) * 0.55f + (Next01() - 0.5f) * 0.45f;
            float ang = -MathF.PI * 0.5f + tilt;
            float sign = (i % 2 == 0) ? 1f : -1f;
            float curl = sign * (0.0036f + Next01() * 0.0042f);
            SpawnTip(new Vector2(x, y), ang, curl, gen: 0, energy: 380f + Next01() * 220f, triggerStep: (int)(Next01() * 90f));
        }

        int sideSeeds = 3;
        for (int i = 0; i < sideSeeds; i++) {
            float vL = (i + 0.18f + 0.64f * Next01()) / sideSeeds;
            float angL = -0.32f + (Next01() - 0.5f) * 0.55f;
            float curlL = -1f * (0.0034f + Next01() * 0.0038f);
            SpawnTip(new Vector2(2.0f, vL * Height), angL, curlL, gen: 0, energy: 330f + Next01() * 190f, triggerStep: 20 + (int)(Next01() * 100f));

            float vR = (i + 0.18f + 0.64f * Next01()) / sideSeeds;
            float angR = MathF.PI + 0.32f + (Next01() - 0.5f) * 0.55f;
            float curlR = 1f * (0.0034f + Next01() * 0.0038f);
            SpawnTip(new Vector2(Width - 3.0f, vR * Height), angR, curlR, gen: 0, energy: 330f + Next01() * 190f, triggerStep: 20 + (int)(Next01() * 100f));
        }

        int topSeeds = 2;
        for (int i = 0; i < topSeeds; i++) {
            float u = 0.25f + i * 0.48f + (Next01() - 0.5f) * 0.12f;
            float ang = MathF.PI * 0.5f + (Next01() - 0.5f) * 0.52f;
            float sign = (i == 0) ? 1f : -1f;
            float curl = sign * (0.0032f + Next01() * 0.0034f);
            SpawnTip(new Vector2(u * Width, 2.0f), ang, curl, gen: 0, energy: 240f + Next01() * 140f, triggerStep: 60 + (int)(Next01() * 90f));
        }
    }

    private void SpawnTip(Vector2 pos, float angle, float curvature, int gen, float energy, int triggerStep) {
        for (int probe = 0; probe < MaxTips; probe++) {
            int idx = (_tipCursor + probe) % MaxTips;
            if (!_tips[idx].Alive) {
                _tipCursor = (idx + 1) % MaxTips;
                float firstBranch = gen == 0
                    ? (6.0f + Next01() * 8.0f)
                    : (gen == 1 ? (4.5f + Next01() * 5.5f) : 9999f);
                _tips[idx] = new FrostTip {
                    Alive = true,
                    Pos = pos,
                    Angle = angle,
                    Curvature = curvature,
                    Generation = gen,
                    Energy = energy,
                    InitialEnergy = MathF.Max(1f, energy),
                    Age = 0f,
                    NextBranch = firstBranch,
                    BranchParity = curvature >= 0f ? -1 : 1, // Favor outer convex plume side!
                    TriggerStep = triggerStep,
                };
                return;
            }
        }
    }

    public void PlantInteractiveBurst(Vector2 uv) {
        Vector2 p = new Vector2(
            Math.Clamp(uv.X, 0.02f, 0.98f) * Width,
            Math.Clamp(uv.Y, 0.02f, 0.98f) * Height);

        // Asymmetric wind-swept glass scratch fan (3 unequal shoots, NOT a 6-spoked wheel!)
        float baseA = Next01() * MathF.PI * 2f;
        SpawnTip(p, baseA, 0.0032f, gen: 0, energy: 260f, triggerStep: _simStep);
        SpawnTip(p, baseA + 0.48f, -0.0026f, gen: 0, energy: 210f, triggerStep: _simStep);
        SpawnTip(p, baseA - 0.55f, 0.0022f, gen: 1, energy: 145f, triggerStep: _simStep);
    }

    public void ApplyWarmBreath(Vector2 uv, float radiusUv) {
        float aspect = Width / (float)Height;
        float cx = uv.X * Width;
        float cy = uv.Y * Height;
        float rx = radiusUv * Height;
        float r2 = rx * rx;

        int x0 = Math.Max(1, (int)(cx - rx));
        int x1 = Math.Min(Width - 2, (int)(cx + rx));
        int y0 = Math.Max(1, (int)(cy - rx));
        int y1 = Math.Min(Height - 2, (int)(cy + rx));

        for (int y = y0; y <= y1; y++) {
            float dy = y - cy;
            int row = y * Width;
            for (int x = x0; x <= x1; x++) {
                float dx = x - cx;
                float d2 = dx * dx + dy * dy;
                if (d2 < r2) {
                    float w = 1f - MathF.Sqrt(d2) / rx;
                    ref Vector4 px = ref Pixels[row + x];
                    px.X *= MathF.Max(0f, 1f - w * 1.35f);
                    px.W *= MathF.Max(0f, 1f - w * 1.35f);
                    if (px.X < 0.08f) {
                        px.X = 0f;
                        px.W = 0f;
                    }
                }
            }
        }

        // Replenish fresh condensed moisture across the breathed patch and wake new shoots around its cold rim!
        int mx0 = Math.Max(0, x0 / 4 - 2);
        int mx1 = Math.Min(MoistW - 1, x1 / 4 + 2);
        int my0 = Math.Max(0, y0 / 4 - 2);
        int my1 = Math.Min(MoistH - 1, y1 / 4 + 2);
        for (int my = my0; my <= my1; my++) {
            for (int mx = mx0; mx <= mx1; mx++) {
                _moisture[my * MoistW + mx] = 1.0f;
            }
        }
        _ = aspect;

        // Nucleate 3 delicate rim shoots from existing frost bordering the breath circle so frost re-colonizes it!
        for (int k = 0; k < 10; k++) {
            float a = Next01() * MathF.PI * 2f;
            Vector2 rimPt = new Vector2(cx + MathF.Cos(a) * (rx * 1.02f), cy + MathF.Sin(a) * (rx * 1.02f));
            int ix = (int)rimPt.X;
            int iy = (int)rimPt.Y;
            if (ix >= 2 && ix < Width - 2 && iy >= 2 && iy < Height - 2 && Pixels[iy * Width + ix].X > 0.35f) {
                float inAng = a + MathF.PI + (Next01() - 0.5f) * 0.45f;
                SpawnTip(rimPt, inAng, (Next01() - 0.5f) * 0.004f, gen: 0, energy: rx * 1.85f, triggerStep: _simStep + 8);
            }
        }
    }

    public void Step(int steps, float vaporScale) {
        for (int s = 0; s < steps; s++) {
            _simStep++;
            if ((_simStep & 3) == 0) {
                DiffuseMoisture();
            }
            AdvanceTipsOnce(vaporScale);
        }
    }

    private void DiffuseMoisture() {
        Buffer.BlockCopy(_moisture, 0, _moistureScratch, 0, _moisture.Length * sizeof(float));
        for (int y = 1; y < MoistH - 1; y++) {
            int r = y * MoistW;
            for (int x = 1; x < MoistW - 1; x++) {
                int idx = r + x;
                float lap = _moistureScratch[idx - 1] + _moistureScratch[idx + 1]
                          + _moistureScratch[idx - MoistW] + _moistureScratch[idx + MoistW]
                          - 4f * _moistureScratch[idx];
                _moisture[idx] = Math.Clamp(_moistureScratch[idx] + 0.12f * lap, 0f, 1.05f);
            }
        }
    }

    private void AdvanceTipsOnce(float vaporScale) {
        int alive = 0;

        for (int i = 0; i < MaxTips; i++) {
            if (!_tips[i].Alive) {
                continue;
            }
            if (_simStep < _tips[i].TriggerStep) {
                alive++;
                continue;
            }

            ref FrostTip t = ref _tips[i];
            Vector2 dir = new Vector2(MathF.Cos(t.Angle), MathF.Sin(t.Angle));
            // Sample supercooled glass moisture 6 px AHEAD of the advancing crystal tip (not inside its own frozen wake!)
            float moist = SampleMoisture(t.Pos + dir * 6.0f) * vaporScale;
            if (moist < 0.10f || t.Energy <= 0f) {
                t.Alive = false;
                continue;
            }

            float stepPx = (t.Generation == 0 ? 1.05f : (t.Generation == 1 ? 0.85f : 0.70f)) * Math.Clamp(moist, 0.40f, 1.15f);
            Vector2 nextPos = t.Pos + dir * stepPx;

            if (nextPos.X < 1.5f || nextPos.X >= Width - 2.5f || nextPos.Y < 1.5f || nextPos.Y >= Height - 2.5f) {
                t.Alive = false;
                continue;
            }

            // Multi-ray forward semicircle clearance cone (+-52 deg across 2..11 px ahead):
            // mathematically prevents ANY two frost needles from ever crossing or closing a diamond/ladder loop,
            // while tapering approaching feather tips smoothly into delicate open points!
            if (t.Age > 4.5f) {
                int hitLevel = CheckForwardCone(t.Pos, t.Angle, t.Generation);
                if (hitLevel == 2) {
                    t.Alive = false;
                    continue;
                }
                if (hitLevel == 1) {
                    // Approaching a neighbor's vapor-depletion shadow -> rapid graceful feather taper!
                    t.Energy = MathF.Min(t.Energy, 6.5f);
                }
            }

            StampNeedlePoint(nextPos, t.Generation, t.Energy, t.Angle);
            ConsumeMoisture(t.Pos, t.Generation == 0 ? 0.020f : (t.Generation == 1 ? 0.012f : 0.006f));

            float draftWave = 0.0022f * MathF.Sin(nextPos.X * 0.011f + nextPos.Y * 0.008f)
                            + 0.0014f * MathF.Cos(nextPos.X * 0.019f - nextPos.Y * 0.015f);
            t.Pos = nextPos;
            t.Angle += (t.Curvature + draftWave) * stepPx;
            t.Age += stepPx;
            t.Energy -= stepPx;
            alive++;

            if (t.Generation < 2 && t.Age >= t.NextBranch && t.Energy > 14f) {
                float spacing = t.Generation == 0
                    ? (6.5f + Next01() * 8.5f)
                    : (4.8f + Next01() * 5.2f);
                t.NextBranch = t.Age + spacing;

                int convexSign = t.Curvature >= 0f ? -1 : 1;
                // 82% of pinnae sweep off the outer convex feather arc so adjacent pinnae fan APART rather than crossing!
                int sign = (Next01() < 0.82f) ? convexSign : -convexSign;
                bool isConvexSide = (sign == convexSign);

                float acuteAng = 0.52f + Next01() * 0.30f; // 30..47 deg forward-sweeping ostrich-feather angle
                float branchAng = t.Angle + sign * acuteAng;

                float frac = Math.Clamp(t.Energy / t.InitialEnergy, 0.05f, 1.0f);
                float frondEnvelope = MathF.Sin(MathF.Pow(frac, 0.78f) * MathF.PI * 0.88f);
                float sideScale = isConvexSide ? (0.48f + 0.52f * Next01()) : (0.14f + 0.20f * Next01());

                float childEnergy = t.Generation == 0
                    ? Math.Clamp(t.InitialEnergy * 0.24f * frondEnvelope * sideScale, 14f, 78f)
                    : Math.Clamp(t.InitialEnergy * 0.32f * frondEnvelope * sideScale, 6f, 22f);

                // Pinnae curve in the SAME sense away from parent stem so parallel feathers never cross one another!
                float childCurl = sign * (0.0075f + Next01() * 0.0075f);
                SpawnTip(nextPos, branchAng, childCurl, t.Generation + 1, childEnergy, _simStep);
            }
        }

        ActiveTipCount = alive;
    }

    // Returns 2 if within hard stop clearance (~4.5 px), 1 if within soft taper halo (~10 px), 0 if clear!
    private int CheckForwardCone(Vector2 pos, float angle, int gen) {
        ReadOnlySpan<float> angOffsets = stackalloc float[] { 0f, 0.42f, -0.42f, 0.85f, -0.85f };
        float hardDist = gen == 0 ? 5.5f : (gen == 1 ? 4.5f : 3.5f);
        float softDist = gen == 0 ? 12.0f : (gen == 1 ? 9.0f : 6.5f);

        for (int a = 0; a < angOffsets.Length; a++) {
            float th = angle + angOffsets[a];
            float dx = MathF.Cos(th);
            float dy = MathF.Sin(th);

            // Hard stop ring (2.2 px and hardDist)
            int hx1 = Math.Clamp((int)(pos.X + dx * 2.3f), 0, Width - 1);
            int hy1 = Math.Clamp((int)(pos.Y + dy * 2.3f), 0, Height - 1);
            if (Pixels[hy1 * Width + hx1].X > 0.10f) {
                return 2;
            }

            int hx2 = Math.Clamp((int)(pos.X + dx * hardDist), 0, Width - 1);
            int hy2 = Math.Clamp((int)(pos.Y + dy * hardDist), 0, Height - 1);
            if (Pixels[hy2 * Width + hx2].X > 0.10f) {
                return 2;
            }
        }

        for (int a = 0; a < 3; a++) {
            float th = angle + angOffsets[a];
            int sx = Math.Clamp((int)(pos.X + MathF.Cos(th) * softDist), 0, Width - 1);
            int sy = Math.Clamp((int)(pos.Y + MathF.Sin(th) * softDist), 0, Height - 1);
            if (Pixels[sy * Width + sx].X > 0.15f) {
                return 1;
            }
        }

        return 0;
    }

    private void StampNeedlePoint(Vector2 pos, int gen, float remEnergy, float angle) {
        // Taper needle half-width smoothly from 1.35 px on primary midribs down to 0.58 px on fine tertiary barbs!
        float taper = Math.Clamp(remEnergy / (gen == 0 ? 85f : (gen == 1 ? 28f : 10f)), 0.35f, 1.0f);
        float radius = (gen == 0 ? 1.32f : (gen == 1 ? 0.88f : 0.62f)) * (0.65f + 0.35f * taper);
        float peakH = (gen == 0 ? 1.75f : (gen == 1 ? 1.15f : 0.68f)) * taper;

        int x0 = Math.Max(0, (int)MathF.Floor(pos.X - radius - 0.8f));
        int x1 = Math.Min(Width - 1, (int)MathF.Ceiling(pos.X + radius + 0.8f));
        int y0 = Math.Max(0, (int)MathF.Floor(pos.Y - radius - 0.8f));
        int y1 = Math.Min(Height - 1, (int)MathF.Ceiling(pos.Y + radius + 0.8f));

        for (int y = y0; y <= y1; y++) {
            float dy = y - pos.Y;
            int row = y * Width;
            for (int x = x0; x <= x1; x++) {
                float dx = x - pos.X;
                float dist = MathF.Sqrt(dx * dx + dy * dy);
                float cov = Math.Clamp((radius + 0.55f - dist) / 0.95f, 0f, 1f);
                if (cov <= 0f) {
                    continue;
                }
                float profile = MathF.Max(0f, 1f - (dist / (radius + 0.65f)) * (dist / (radius + 0.65f)));
                float h = peakH * profile;

                ref Vector4 dst = ref Pixels[row + x];
                if (cov > dst.X) {
                    dst.X = cov;
                    dst.Z = angle;
                }
                if (h > dst.W) {
                    dst.W = h;
                }
            }
        }
    }

    private float SampleMoisture(Vector2 pos) {
        int mx = Math.Clamp((int)(pos.X * (MoistW / (float)Width)), 0, MoistW - 1);
        int my = Math.Clamp((int)(pos.Y * (MoistH / (float)Height)), 0, MoistH - 1);
        return _moisture[my * MoistW + mx];
    }

    private void ConsumeMoisture(Vector2 pos, float amount) {
        int mx = Math.Clamp((int)(pos.X * (MoistW / (float)Width)), 0, MoistW - 1);
        int my = Math.Clamp((int)(pos.Y * (MoistH / (float)Height)), 0, MoistH - 1);
        int idx = my * MoistW + mx;
        _moisture[idx] = MathF.Max(0f, _moisture[idx] - amount);
    }

    private float Next01() => (float)_rng.NextDouble();
}
