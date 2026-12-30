using System.Numerics;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential)]
internal struct CrackSegGpu {
    public Vector2 P0;
    public Vector2 P1;
    public float Opening;      // Physical normal displacement jump + base micron width
    public float Generation;   // 0 = primary highway ("Iron Wire"), 1+ = secondary/tertiary ("Gold Thread")
    public float StainDark;    // Iron-oxide / cobalt ink saturation [0..1]
    public float StainGold;    // 24k Kintsugi gold / amber tea / magma heat [0..1]
}

[StructLayout(LayoutKind.Sequential)]
internal struct TileRangeGpu {
    public uint Start;
    public uint Count;
}

internal enum GlazePreset {
    SongGeCeladon = 0,
    KintsugiUrushi = 1,
    ColumnarBasalt = 2,
    BlancDeChine = 3,
}

/// <summary>
/// Coupled 2-D isotropic Cauchy–Born continuum elastic solver (8-neighbor lattice with
/// k_diag = 0.5 * k_axial for exact fourth-order tensor isotropy) and Lagrangian Griffith
/// fracture wavefront propagator.
///
/// Open cracks sever spring bonds across their exact sub-cell trajectory, creating
/// traction-free faces (sigma · n = 0). As a younger crack approaches an older crack,
/// normal stress perpendicular to the older crack vanishes while parallel stress remains
/// tensile, rotating the principal stress eigenvector e_1 parallel to the older crack
/// and steering the approaching tip into an emergent 90-degree T-junction.
/// </summary>
internal sealed class GlazeElasticSolver {
    public const int GridW = 224;
    public const int GridH = 140;
    public const float Aspect = (float)GridW / GridH; // 1.60
    public const float ViewHalfW = Aspect;            // Visible camera [-1.60, +1.60]
    public const float ViewHalfH = 1.00f;             // Visible camera [-1.00, +1.00]
    public const float HalfW = 2.16f;                 // Free-rim ceramic slab [-2.16, +2.16] (35% overscan!)
    public const float HalfH = 1.35f;                 // Free-rim ceramic slab [-1.35, +1.35]
    public const float CellH = (2.0f * HalfH) / (GridH - 1);

    public const int TileCols = 64;
    public const int TileRows = 40;
    public const int MaxSegments = 16_384;
    public const int MaxTileRefs = 262_144;

    // 8-neighbor offsets: 0..3 axial (k=1.0), 4..7 diagonal (k=0.5 for exact Cauchy-Born isotropy!)
    private static readonly int[] Dx = { 1, -1, 0, 0, 1, -1, 1, -1 };
    private static readonly int[] Dy = { 0, 0, 1, -1, 1, 1, -1, -1 };
    private static readonly int[] OppBit = { 1, 0, 3, 2, 7, 6, 5, 4 };

    // Elastic displacement field u(x,y) and intact bond bitmask
    private readonly float[] _ux = new float[GridW * GridH];
    private readonly float[] _uy = new float[GridW * GridH];
    private readonly byte[] _bonds = new byte[GridW * GridH];
    private readonly float[] _flawStrength = new float[GridW * GridH];
    private readonly float[] _thermalShock = new float[GridW * GridH];

    // Virial stress & photoelastic texture data: (ux, uy, sigma1, sigma1 - sigma2)
    public readonly Vector4[] FieldTexData = new Vector4[GridW * GridH];
    private readonly float[] _sxx = new float[GridW * GridH];
    private readonly float[] _syy = new float[GridW * GridH];
    private readonly float[] _sxy = new float[GridW * GridH];
    private readonly float[] _rawDiff = new float[GridW * GridH];

    // Crack graph (nodes & segments) for exact T-junction intersection & capillary stain diffusion
    private struct CrackNode {
        public Vector2 Pos;
        public float StainDark;
        public float StainGold;
        public int Degree;
    }

    private struct CrackSegment {
        public int NodeA;
        public int NodeB;
        public Vector2 P0;
        public Vector2 P1;
        public Vector2 Normal;
        public float Length;
        public float Opening;
        public float Generation;
        public float BirthTime;
    }

    private struct ActiveTip {
        public bool Alive;
        public int NodeIndex;
        public Vector2 Pos;
        public Vector2 Dir;
        public float Generation;
        public float RunLength;
        public int ParentSeg;
        public floatLowPassHeading SteerFilter;
    }

    private struct floatLowPassHeading {
        public Vector2 SmoothedDir;
    }

    private struct BasaltJoint {
        public Vector2 A;
        public Vector2 B;
        public float TriggerTime;
        public float Progress;
        public int CurrentNode;
        public bool Started;
        public bool Finished;
    }

    private readonly List<BasaltJoint> _basaltJoints = new(256);

    private readonly CrackNode[] _nodes = new CrackNode[MaxSegments + 512];
    private int _nodeCount;

    private readonly CrackSegment[] _segs = new CrackSegment[MaxSegments];
    private int _segCount;

    private readonly ActiveTip[] _tips = new ActiveTip[224];
    private int _activeTipCount;

    // Spatial grid for fast exact segment-segment intersection & pointer staining
    private readonly List<int>[] _segBuckets = new List<int>[TileCols * TileRows];

    // Packed GPU buffers
    public readonly CrackSegGpu[] GpuSegments = new CrackSegGpu[MaxSegments];
    public readonly TileRangeGpu[] GpuTileRanges = new TileRangeGpu[TileCols * TileRows];
    public readonly uint[] GpuTileIndices = new uint[MaxTileRefs];
    public int GpuTileIndexCount { get; private set; }
    public int SegmentCount => _segCount;
    public int ActiveTipCount => _activeTipCount;

    public string GetTelemetry() {
        int g0 = 0;
        int g1 = 0;
        int g2 = 0;
        for (int i = 0; i < _segCount; i++) {
            if (_segs[i].Generation < 0.5f) g0++;
            else if (_segs[i].Generation < 1.5f) g1++;
            else g2++;
        }
        float centerSig = FieldTexData[(GridH / 2) * GridW + (GridW / 2)].Z;
        return $"segs={_segCount} (g0={g0}, g1={g1}, g2={g2}), tips={_activeTipCount}, eps={_coolingStrain:F2}, centerSig1={centerSig:F2}";
    }

    public struct PingEvent {
        public float ShardScale;
        public float Pan;
        public float Intensity;
    }

    private readonly Queue<PingEvent> _pendingPings = new();

    private Random _rng = new(1672);
    private GlazePreset _preset = GlazePreset.SongGeCeladon;
    private float _simTime;
    private float _coolingStrain;
    private float _targetStrain = 1.0f;
    private float _substrateKappa = 0.011f;
    private float _nucleationTimer;
    private float _stainRate = 1.0f;
    private float _coolingSpeed = 1.0f;
    private bool _autoRefire;
    private float _quietTimer;

    public float SimTime => _simTime;
    public float MeanActiveStress { get; private set; }

    public GlazeElasticSolver() {
        for (int i = 0; i < _segBuckets.Length; i++) {
            _segBuckets[i] = new List<int>(16);
        }
        Reset(GlazePreset.SongGeCeladon, seed: 1087);
    }

    public void SetParameters(float coolingSpeed, float targetTension, float stainRate, bool autoRefire) {
        _coolingSpeed = Math.Clamp(coolingSpeed, 0.1f, 3.0f);
        _targetStrain = Math.Clamp(targetTension, 0.35f, 2.0f);
        _stainRate = Math.Clamp(stainRate, 0.0f, 2.5f);
        _autoRefire = autoRefire;
    }

    public bool TryDequeuePing(out PingEvent ev) {
        return _pendingPings.TryDequeue(out ev);
    }

    public void Reset(GlazePreset preset, int seed = -1) {
        _preset = preset;
        _rng = seed >= 0 ? new Random(seed) : new Random();
        _simTime = 0f;
        _coolingStrain = 0.18f;
        _nucleationTimer = 0.08f;
        _quietTimer = 0f;
        _nodeCount = 0;
        _segCount = 0;
        _activeTipCount = 0;
        _basaltJoints.Clear();
        _pendingPings.Clear();

        for (int i = 0; i < _segBuckets.Length; i++) {
            _segBuckets[i].Clear();
        }

        Array.Clear(_ux);
        Array.Clear(_uy);
        Array.Clear(_thermalShock);

        for (int y = 0; y < GridH; y++) {
            for (int x = 0; x < GridW; x++) {
                int idx = y * GridW + x;
                // True traction-free outer ceramic slab rim at +-2.16 x +-1.35 (35% outside camera!):
                // outer edges relax inward naturally so peak biaxial tension stays centered in the interior!
                byte mask = 0;
                for (int d = 0; d < 8; d++) {
                    int nx = x + Dx[d];
                    int ny = y + Dy[d];
                    if (nx >= 0 && nx < GridW && ny >= 0 && ny < GridH) {
                        mask |= (byte)(1 << d);
                    }
                }
                _bonds[idx] = mask;

                float u = MathF.Max(1e-4f, (float)_rng.NextDouble());
                float weibull = MathF.Pow(-MathF.Log(u), 0.24f);
                _flawStrength[idx] = 0.28f + 0.42f * weibull;
            }
        }

        SeedInitialPresetFractures();
        RelaxElasticField(iterations: 24);
        UpdateStressAndFieldTexture();
        PackGpuData();
    }

    private void SeedInitialPresetFractures() {
        switch (_preset) {
            case GlazePreset.SongGeCeladon: {
                _substrateKappa = 0.145f;
                _coolingStrain = 0.34f;
                SpawnBilateralFlaw(new Vector2(-1.12f, 0.48f), -0.42f, gen: 0f, darkStain: 0.96f, goldStain: 0.0f);
                SpawnBilateralFlaw(new Vector2(0.92f, -0.52f), 2.42f, gen: 0f, darkStain: 0.96f, goldStain: 0.0f);
                SpawnBilateralFlaw(new Vector2(-0.22f, -0.68f), 1.24f, gen: 0f, darkStain: 0.95f, goldStain: 0.0f);
                SpawnBilateralFlaw(new Vector2(0.38f, 0.66f), -1.82f, gen: 0f, darkStain: 0.94f, goldStain: 0.0f);
                SpawnBilateralFlaw(new Vector2(-0.62f, -0.12f), 0.22f, gen: 0f, darkStain: 0.94f, goldStain: 0.0f);
                break;
            }

            case GlazePreset.KintsugiUrushi: {
                _substrateKappa = 0.140f;
                _coolingStrain = 0.78f;
                // Asymmetric impact star + 2 secondary gold-pooled repair centers
                Vector2 impact = new Vector2(-0.36f, 0.14f);
                ApplyColdShock(impact, radius: 0.55f, strength: 0.55f);
                int spokes = 6;
                int centerNode = AddNode(impact, dark: 0.2f, gold: 1.0f);
                for (int k = 0; k < spokes; k++) {
                    float a = k * (MathF.PI * 2f / spokes) + 0.24f + ((float)_rng.NextDouble() - 0.5f) * 0.28f;
                    Vector2 dir = new Vector2(MathF.Cos(a), MathF.Sin(a));
                    Vector2 p1 = impact + dir * (CellH * 1.5f);
                    int tipNode = AddNode(p1, dark: 0.15f, gold: 1.0f);
                    int segIdx = AddSegment(centerNode, tipNode, gen: 0f);
                    SpawnTip(tipNode, p1, dir, gen: 0f, parentSeg: segIdx);
                }
                SpawnBilateralFlaw(new Vector2(0.88f, -0.42f), 2.15f, gen: 0f, darkStain: 0.2f, goldStain: 1.0f);
                break;
            }

            case GlazePreset.ColumnarBasalt: {
                _substrateKappa = 0.140f;
                _coolingStrain = 0.95f;
                BuildBasaltColumnJoints();
                break;
            }

            case GlazePreset.BlancDeChine: {
                _substrateKappa = 0.150f;
                _coolingStrain = 0.72f;
                // Sweeping unstained ivory primary arcs + two localized cobalt-indigo ink drops!
                SpawnBilateralFlaw(new Vector2(-0.85f, 0.28f), -0.32f, gen: 0f, darkStain: 0.98f, goldStain: 0.0f);
                SpawnBilateralFlaw(new Vector2(0.72f, -0.38f), 2.38f, gen: 0f, darkStain: 0.95f, goldStain: 0.0f);
                SpawnBilateralFlaw(new Vector2(0.12f, 0.55f), -1.48f, gen: 0f, darkStain: 0.0f, goldStain: 0.0f);
                SpawnBilateralFlaw(new Vector2(-0.35f, -0.58f), 1.12f, gen: 0f, darkStain: 0.0f, goldStain: 0.0f);
                break;
            }
        }
    }

    private int AddNode(Vector2 pos, float dark, float gold) {
        if (_nodeCount >= _nodes.Length) {
            return _nodeCount - 1;
        }
        int idx = _nodeCount++;
        _nodes[idx] = new CrackNode {
            Pos = pos,
            StainDark = dark,
            StainGold = gold,
            Degree = 0,
        };
        return idx;
    }

    private int AddSegment(int nodeA, int nodeB, float gen) {
        if (_segCount >= MaxSegments) {
            return -1;
        }
        Vector2 p0 = _nodes[nodeA].Pos;
        Vector2 p1 = _nodes[nodeB].Pos;
        Vector2 d = p1 - p0;
        float len = d.Length();
        if (len < 1e-6f) {
            return -1;
        }

        Vector2 nrm = new Vector2(-d.Y / len, d.X / len);
        int idx = _segCount++;
        _segs[idx] = new CrackSegment {
            NodeA = nodeA,
            NodeB = nodeB,
            P0 = p0,
            P1 = p1,
            Normal = nrm,
            Length = len,
            Opening = gen < 0.5f ? 1.0f : (gen < 1.5f ? 0.62f : 0.38f),
            Generation = gen,
            BirthTime = _simTime,
        };
        _nodes[nodeA].Degree++;
        _nodes[nodeB].Degree++;

        SeverElasticBondsAlongSegment(p0, p1);
        InsertSegmentIntoBuckets(idx, p0, p1);
        return idx;
    }

    private void SpawnTip(int nodeIdx, Vector2 pos, Vector2 dir, float gen, int parentSeg) {
        for (int i = 0; i < _tips.Length; i++) {
            if (!_tips[i].Alive) {
                Vector2 nd = Vector2.Normalize(dir);
                _tips[i] = new ActiveTip {
                    Alive = true,
                    NodeIndex = nodeIdx,
                    Pos = pos,
                    Dir = nd,
                    Generation = gen,
                    RunLength = 0f,
                    ParentSeg = parentSeg,
                    SteerFilter = new floatLowPassHeading { SmoothedDir = nd },
                };
                return;
            }
        }
    }

    private int CountFreeTipSlots() {
        int free = 0;
        for (int i = 0; i < _tips.Length; i++) {
            if (!_tips[i].Alive) {
                free++;
            }
        }
        return free;
    }

    private void SpawnBilateralFlaw(Vector2 center, float angle, float gen, float darkStain, float goldStain) {
        if (CountFreeTipSlots() < 2) {
            return;
        }
        Vector2 dir = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
        Vector2 pA = center - dir * (CellH * 0.9f);
        Vector2 pB = center + dir * (CellH * 0.9f);
        int nA = AddNode(pA, darkStain, goldStain);
        int nB = AddNode(pB, darkStain, goldStain);
        int seg = AddSegment(nA, nB, gen);
        if (seg >= 0) {
            SpawnTip(nB, pB, dir, gen, seg);
            SpawnTip(nA, pA, -dir, gen, seg);
        }
    }

    private void SpawnTripleStar(Vector2 center, float baseAngle, float gen, float goldStain) {
        if (CountFreeTipSlots() < 3) {
            return;
        }
        int cNode = AddNode(center, dark: 0.25f, gold: goldStain);
        for (int k = 0; k < 3; k++) {
            float a = baseAngle + k * (MathF.PI * 2f / 3f) + ((float)_rng.NextDouble() - 0.5f) * 0.14f;
            Vector2 dir = new Vector2(MathF.Cos(a), MathF.Sin(a));
            Vector2 tipPos = center + dir * (CellH * 1.25f);
            int tNode = AddNode(tipPos, dark: 0.25f, gold: goldStain);
            int seg = AddSegment(cNode, tNode, gen);
            if (seg >= 0) {
                SpawnTip(tNode, tipPos, dir, gen, seg);
            }
        }
    }

    // =========================================================================
    // Pointer Interaction:
    //   - Click -> Cold-drop thermal shock + immediate crazing star + porcelain ping!
    //   - Drag  -> Brush liquid Kintsugi gold / iron tea / cobalt stain into cracks!
    // =========================================================================
    public void OnPointerDown(Vector2 worldPt) {
        if (MathF.Abs(worldPt.X) > HalfW - 0.04f || MathF.Abs(worldPt.Y) > HalfH - 0.04f) {
            return;
        }

        ApplyColdShock(worldPt, radius: 0.28f, strength: 0.55f);
        DepositStainBrush(worldPt, radius: 0.22f, amount: 1.0f);

        // Nucleate a crisp fracture from the thermal shock if not right on top of an existing crack
        if (DistanceToNearestSegment(worldPt, out _) > CellH * 2.2f && _segCount < MaxSegments - 16) {
            float baseAng = (float)_rng.NextDouble() * MathF.PI * 2f;
            if (_preset == GlazePreset.ColumnarBasalt) {
                SpawnTripleStar(worldPt, baseAng, gen: 0.5f, goldStain: 1.0f);
            } else {
                float dark = _preset == GlazePreset.KintsugiUrushi ? 0.15f : 0.90f;
                float gold = _preset == GlazePreset.KintsugiUrushi ? 1.0f : 0.65f;
                SpawnBilateralFlaw(worldPt, baseAng, gen: 0.5f, darkStain: dark, goldStain: gold);
            }
            _pendingPings.Enqueue(new PingEvent {
                ShardScale = 0.72f,
                Pan = worldPt.X / HalfW,
                Intensity = 0.95f,
            });
        }
    }

    public void OnPointerDrag(Vector2 worldPt) {
        DepositStainBrush(worldPt, radius: 0.20f, amount: 0.85f);
        ApplyColdShock(worldPt, radius: 0.16f, strength: 0.14f);
    }

    private void ApplyColdShock(Vector2 worldPt, float radius, float strength) {
        float r2 = radius * radius;
        for (int y = 0; y < GridH; y++) {
            float wy = GridToWorldY(y);
            float dy = wy - worldPt.Y;
            if (dy * dy > r2) {
                continue;
            }
            for (int x = 0; x < GridW; x++) {
                float wx = GridToWorldX(x);
                float dx = wx - worldPt.X;
                float d2 = dx * dx + dy * dy;
                if (d2 < r2) {
                    float falloff = MathF.Exp(-d2 / (r2 * 0.36f));
                    int idx = y * GridW + x;
                    _thermalShock[idx] = MathF.Min(0.85f, _thermalShock[idx] + strength * falloff);
                }
            }
        }
    }

    private void DepositStainBrush(Vector2 worldPt, float radius, float amount) {
        float r2 = radius * radius;
        for (int i = 0; i < _nodeCount; i++) {
            float d2 = Vector2.DistanceSquared(_nodes[i].Pos, worldPt);
            if (d2 < r2) {
                float w = (1f - d2 / r2) * amount;
                if (_preset == GlazePreset.KintsugiUrushi || _preset == GlazePreset.ColumnarBasalt) {
                    _nodes[i].StainGold = Math.Clamp(_nodes[i].StainGold + w, 0f, 1f);
                } else if (_preset == GlazePreset.SongGeCeladon) {
                    _nodes[i].StainGold = Math.Clamp(_nodes[i].StainGold + w * 0.9f, 0f, 1f);
                    _nodes[i].StainDark = Math.Clamp(_nodes[i].StainDark + w * 0.4f, 0f, 1f);
                } else {
                    _nodes[i].StainDark = Math.Clamp(_nodes[i].StainDark + w, 0f, 1f);
                }
            }
        }
    }

    // =========================================================================
    // Main Simulation Step
    // =========================================================================
    public void Step(float dt, bool allowNucleation = true) {
        float scaledDt = Math.Clamp(dt, 0.001f, 0.04f) * _coolingSpeed;
        _simTime += scaledDt;

        // 1. Progressive multi-scale kiln cooling curve:
        //    Elastic stress-transfer length l = h * sqrt(2 / kappa) shrinks across cooling stages:
        //      Stage 0 (kappa ~ 0.012, l ~ 13h): wide-spaced primary Iron Wire avenues
        //      Stage 1 (kappa ~ 0.110, l ~ 4.2h): secondary 90-degree Gold Thread subdivisions
        //      Stage 2 (kappa ~ 0.360, l ~ 2.4h): dense tertiary porcelain filigree crazing!
        float targetEps = 1.75f * _targetStrain;
        _coolingStrain += (targetEps - _coolingStrain) * (1f - MathF.Exp(-scaledDt * 0.32f));

        float s1 = Math.Clamp((_simTime - 1.8f) / 4.2f, 0f, 1f);
        float s2 = Math.Clamp((_simTime - 6.0f) / 6.5f, 0f, 1f);
        if (_preset == GlazePreset.SongGeCeladon) {
            _substrateKappa = 0.145f + 0.095f * s1 + 0.120f * s2;
        } else if (_preset == GlazePreset.KintsugiUrushi) {
            _substrateKappa = 0.140f + 0.090f * s1 + 0.110f * s2;
        } else if (_preset == GlazePreset.ColumnarBasalt) {
            _substrateKappa = 0.160f + 0.200f * s1;
        } else {
            _substrateKappa = 0.150f + 0.100f * s1 + 0.130f * s2;
        }

        // Decay transient cold-drop shock gently into permanent contraction
        for (int i = 0; i < _thermalShock.Length; i++) {
            _thermalShock[i] *= MathF.Exp(-scaledDt * 0.35f);
        }

        // 2. Relax 2-D isotropic Cauchy-Born elastic displacement u(x,y) via Red-Black SOR
        RelaxElasticField(iterations: 16);

        // 3. Compute exact intact-bond Cauchy virial stress tensor (sxx, syy, sxy)
        UpdateStressAndFieldTexture();

        // 4. Advance fractures (Voronoi joint cooling front in Columnar Basalt; principal-eigenvector tips in glazes)
        if (_preset == GlazePreset.ColumnarBasalt) {
            StepBasaltColumnFront(scaledDt);
        } else {
            AdvanceCrackTips(scaledDt);

            // 5. Spontaneous Griffith flaw nucleation where local sigma_1 exceeds flaw toughness
            _nucleationTimer -= scaledDt;
            if (allowNucleation && _nucleationTimer <= 0f && _segCount < MaxSegments - 128) {
                _nucleationTimer = 0.055f;
                int bursts = _simTime < 15.0f ? 3 : 1;
                for (int b = 0; b < bursts; b++) {
                    TryNucleateStressPeak();
                }
            }
        }

        // 6. Capillary wicking of gold lacquer / iron-oxide / cobalt ink along connected cracks
        StepCapillaryStainAndOpenings(scaledDt);

        // 7. Optional gallery auto-refire after long meditative repose
        if (_activeTipCount == 0) {
            _quietTimer += dt;
            if (_autoRefire && _quietTimer > 14.0f) {
                Reset(_preset);
            }
        } else {
            _quietTimer = 0f;
        }

        // 8. Pack segment & 64x40 spatial tile buffers for sub-pixel GPU rendering
        PackGpuData();
    }

    // =========================================================================
    // Isotropic 8-Neighbor Cauchy-Born Red-Black SOR Elastic Solver
    // =========================================================================
    private void RelaxElasticField(int iterations) {
        float epsBase = _coolingStrain * CellH;
        float kappa = _substrateKappa;
        const float omega = 1.35f;
        float maxDisp = CellH * 8.0f;

        for (int iter = 0; iter < iterations; iter++) {
            for (int parity = 0; parity < 2; parity++) {
                float eps = epsBase;
                float kap = kappa;
                Parallel.For(0, GridH, y => {
                    int yN = (y + 1 < GridH) ? (y + 1) : 0;
                    int yS = (y > 0) ? (y - 1) : (GridH - 1);
                    int rowOff = y * GridW;
                    int rowN = yN * GridW;
                    int rowS = yS * GridW;

                    int xStart = (y + parity) & 1;
                    for (int x = xStart; x < GridW; x += 2) {
                        int idx = rowOff + x;
                        byte mask = _bonds[idx];
                        if (mask == 0) {
                            continue;
                        }

                        int xE = (x + 1 < GridW) ? (x + 1) : 0;
                        int xW = (x > 0) ? (x - 1) : (GridW - 1);

                        float ux0 = _ux[idx];
                        float uy0 = _uy[idx];
                        float localEps = eps * (1f + _thermalShock[idx]);

                        float fx = -kap * ux0;
                        float fy = -kap * uy0;
                        float kxx = kap;
                        float kyy = kap;

                        // 0: E (+1, 0)
                        if ((mask & 1) != 0) {
                            fx += (_ux[rowOff + xE] - ux0) + localEps;
                            kxx += 1.0f;
                        }
                        // 1: W (-1, 0)
                        if ((mask & 2) != 0) {
                            fx += (_ux[rowOff + xW] - ux0) - localEps;
                            kxx += 1.0f;
                        }
                        // 2: N (0, +1)
                        if ((mask & 4) != 0) {
                            fy += (_uy[rowN + x] - uy0) + localEps;
                            kyy += 1.0f;
                        }
                        // 3: S (0, -1)
                        if ((mask & 8) != 0) {
                            fy += (_uy[rowS + x] - uy0) - localEps;
                            kyy += 1.0f;
                        }
                        // 4: NE (+1, +1) — Gershgorin 2x2 block eigenvalue is 0.25 + 0.25 = 0.50!
                        if ((mask & 16) != 0) {
                            int nIdx = rowN + xE;
                            float dux = _ux[nIdx] - ux0;
                            float duy = _uy[nIdx] - uy0;
                            float proj = 0.25f * (dux + duy) + 0.5f * localEps;
                            fx += proj;
                            fy += proj;
                            kxx += 0.50f;
                            kyy += 0.50f;
                        }
                        // 5: NW (-1, +1)
                        if ((mask & 32) != 0) {
                            int nIdx = rowN + xW;
                            float dux = _ux[nIdx] - ux0;
                            float duy = _uy[nIdx] - uy0;
                            float proj = 0.25f * (-dux + duy) + 0.5f * localEps;
                            fx -= proj;
                            fy += proj;
                            kxx += 0.50f;
                            kyy += 0.50f;
                        }
                        // 6: SE (+1, -1)
                        if ((mask & 64) != 0) {
                            int nIdx = rowS + xE;
                            float dux = _ux[nIdx] - ux0;
                            float duy = _uy[nIdx] - uy0;
                            float proj = 0.25f * (dux - duy) + 0.5f * localEps;
                            fx += proj;
                            fy -= proj;
                            kxx += 0.50f;
                            kyy += 0.50f;
                        }
                        // 7: SW (-1, -1)
                        if ((mask & 128) != 0) {
                            int nIdx = rowS + xW;
                            float dux = _ux[nIdx] - ux0;
                            float duy = _uy[nIdx] - uy0;
                            float proj = 0.25f * (-dux - duy) + 0.5f * localEps;
                            fx -= proj;
                            fy -= proj;
                            kxx += 0.50f;
                            kyy += 0.50f;
                        }

                        _ux[idx] = Math.Clamp(ux0 + omega * (fx / kxx), -maxDisp, maxDisp);
                        _uy[idx] = Math.Clamp(uy0 + omega * (fy / kyy), -maxDisp, maxDisp);
                    }
                });
            }
        }
    }

    private void UpdateStressAndFieldTexture() {
        float epsBase = _coolingStrain * CellH;
        float invH = 1.0f / CellH;

        Parallel.For(0, GridH, y => {
            int yN = (y + 1 < GridH) ? (y + 1) : 0;
            int yS = (y > 0) ? (y - 1) : (GridH - 1);
            int rowOff = y * GridW;
            int rowN = yN * GridW;
            int rowS = yS * GridW;

            for (int x = 0; x < GridW; x++) {
                int idx = rowOff + x;
                int xE = (x + 1 < GridW) ? (x + 1) : 0;
                int xW = (x > 0) ? (x - 1) : (GridW - 1);

                byte mask = _bonds[idx];
                float ux0 = _ux[idx];
                float uy0 = _uy[idx];
                float localEps = epsBase * (1f + _thermalShock[idx]);

                float sxx = 0f;
                float syy = 0f;
                float sxy = 0f;

                if ((mask & 1) != 0) {
                    float f = ((_ux[rowOff + xE] - ux0) + localEps) * invH;
                    sxx += 0.25f * f;
                }
                if ((mask & 2) != 0) {
                    float f = ((ux0 - _ux[rowOff + xW]) + localEps) * invH;
                    sxx += 0.25f * f;
                }
                if ((mask & 4) != 0) {
                    float f = ((_uy[rowN + x] - uy0) + localEps) * invH;
                    syy += 0.25f * f;
                }
                if ((mask & 8) != 0) {
                    float f = ((uy0 - _uy[rowS + x]) + localEps) * invH;
                    syy += 0.25f * f;
                }
                if ((mask & 16) != 0) {
                    int nIdx = rowN + xE;
                    float f = (0.5f * ((_ux[nIdx] - ux0) + (_uy[nIdx] - uy0)) + localEps) * invH;
                    float c = 0.125f * f;
                    sxx += c;
                    syy += c;
                    sxy += c;
                }
                if ((mask & 32) != 0) {
                    int nIdx = rowN + xW;
                    float f = (0.5f * ((ux0 - _ux[nIdx]) + (_uy[nIdx] - uy0)) + localEps) * invH;
                    float c = 0.125f * f;
                    sxx += c;
                    syy += c;
                    sxy -= c;
                }
                if ((mask & 64) != 0) {
                    int nIdx = rowS + xE;
                    float f = (0.5f * ((_ux[nIdx] - ux0) + (uy0 - _uy[nIdx])) + localEps) * invH;
                    float c = 0.125f * f;
                    sxx += c;
                    syy += c;
                    sxy -= c;
                }
                if ((mask & 128) != 0) {
                    int nIdx = rowS + xW;
                    float f = (0.5f * ((ux0 - _ux[nIdx]) + (uy0 - _uy[nIdx])) + localEps) * invH;
                    float c = 0.125f * f;
                    sxx += c;
                    syy += c;
                    sxy += c;
                }

                _sxx[idx] = sxx;
                _syy[idx] = syy;
                _sxy[idx] = sxy;

                float mean = 0.5f * (sxx + syy);
                float diff = 0.5f * (sxx - syy);
                float tauMax = MathF.Sqrt(diff * diff + sxy * sxy);
                float sig1 = MathF.Max(0f, mean + tauMax);
                _rawDiff[idx] = 2.0f * tauMax;
                FieldTexData[idx] = new Vector4(ux0 * invH, uy0 * invH, sig1, 2.0f * tauMax);
            }
        });

        Parallel.For(0, GridH, y => {
            int y0 = (y > 0) ? (y - 1) : (GridH - 1);
            int y1 = (y + 1 < GridH) ? (y + 1) : 0;
            int r = y * GridW;
            int r0 = y0 * GridW;
            int r1 = y1 * GridW;
            for (int x = 0; x < GridW; x++) {
                int x0 = (x > 0) ? (x - 1) : (GridW - 1);
                int x1 = (x + 1 < GridW) ? (x + 1) : 0;
                float sum = _rawDiff[r + x] * 4.0f
                    + (_rawDiff[r + x0] + _rawDiff[r + x1] + _rawDiff[r0 + x] + _rawDiff[r1 + x]) * 2.0f
                    + (_rawDiff[r0 + x0] + _rawDiff[r0 + x1] + _rawDiff[r1 + x0] + _rawDiff[r1 + x1]);
                FieldTexData[r + x].W = sum * (1.0f / 16.0f);
            }
        });
    }

    // =========================================================================
    // Principal-Eigenvector Crack-Tip Propagation & Exact T-Junction Arrest
    // =========================================================================
    private void AdvanceCrackTips(float dt) {
        int aliveCount = 0;
        float stressSum = 0f;
        float stepLen = CellH * 0.85f;
        bool isBasalt = _preset == GlazePreset.ColumnarBasalt;

        for (int i = 0; i < _tips.Length; i++) {
            if (!_tips[i].Alive) {
                continue;
            }
            if (_segCount >= MaxSegments - 4 || tipTooLong(in _tips[i])) {
                _tips[i].Alive = false;
                continue;
            }

            ref ActiveTip tip = ref _tips[i];

            SampleProcessZoneStress(tip.Pos, tip.Dir, out float sxx, out float syy, out float sxy);

            float mean = 0.5f * (sxx + syy);
            float diff = 0.5f * (sxx - syy);
            float tauMax = MathF.Sqrt(diff * diff + sxy * sxy);
            float sigma1 = MathF.Max(0f, mean + tauMax);
            float sigma2 = mean - tauMax;

            // Maximum principal tensile eigenvector e_1 has angle phi1 = 0.5 * atan2(2*sxy, sxx - syy).
            // Mode-I tensile fracture propagates strictly PERPENDICULAR to e_1 (angle phi1 + pi/2)!
            // Keep max per-step turn rate gentle (<= 0.22 rad) far from walls so cracks never self-spiral!
            Vector2 targetDir = tip.Dir;
            if (tauMax > 0.018f) {
                float phi1 = 0.5f * MathF.Atan2(2f * sxy, sxx - syy);
                float propAngle = phi1 + MathF.PI * 0.5f;
                Vector2 cand = new Vector2(MathF.Cos(propAngle), MathF.Sin(propAngle));
                if (Vector2.Dot(cand, tip.Dir) < 0f) {
                    cand = -cand;
                }

                float aniso = Math.Clamp(tauMax / MathF.Max(0.10f, sigma1), 0f, 1f);
                float turnBlend = 0.08f + 0.24f * aniso;
                targetDir = Vector2.Normalize(Vector2.Lerp(tip.Dir, cand, turnBlend));
            } else {
                float wander = ((float)_rng.NextDouble() - 0.5f) * 0.035f;
                float curA = MathF.Atan2(tip.Dir.Y, tip.Dir.X) + wander;
                targetDir = new Vector2(MathF.Cos(curA), MathF.Sin(curA));
            }

            // Analytical continuum traction-free wall boundary layer (sigma_nn -> 0 within 4.2 * CellH):
            // smoothly aligns approaching cracks at 90 degrees to older cracks without self-chasing!
            if (!isBasalt && tip.RunLength > CellH * 2.0f) {
                Vector2 probeAhead = tip.Pos + targetDir * (CellH * 1.6f);
                float dNear = DistanceToNearestOtherSegment(probeAhead, tip.NodeIndex, tip.ParentSeg, out int nearSeg);
                if (nearSeg >= 0 && dNear < CellH * 4.2f) {
                    // Ignore segments belonging to our own recent wake (within 8 segment indices if sequential)
                    Vector2 toWall = ClosestPointOnSegment(tip.Pos, _segs[nearSeg].P0, _segs[nearSeg].P1) - tip.Pos;
                    if (Vector2.Dot(toWall, tip.Dir) > 0f) {
                        Vector2 wallN = _segs[nearSeg].Normal;
                        if (Vector2.Dot(wallN, targetDir) < 0f) {
                            wallN = -wallN;
                        }
                        float wallAlpha = Math.Clamp(1.0f - dNear / (CellH * 4.2f), 0f, 1f);
                        targetDir = Vector2.Normalize(Vector2.Lerp(targetDir, wallN, wallAlpha * 0.78f));
                    }
                }
            }

            float speed = 0.65f + 0.95f * Math.Clamp(sigma1, 0f, 1.4f);
            int subSteps = Math.Clamp((int)MathF.Ceiling((speed * dt) / stepLen), 2, 6);

            bool stillAlive = true;
            for (int s = 0; s < subSteps; s++) {
                if (_segCount >= MaxSegments - 4) {
                    stillAlive = false;
                    break;
                }

                Vector2 p0 = tip.Pos;
                Vector2 p1 = p0 + targetDir * stepLen;

                // Outer glaze border arrest
                if (MathF.Abs(p1.X) >= HalfW - 0.008f || MathF.Abs(p1.Y) >= HalfH - 0.008f) {
                    p1.X = Math.Clamp(p1.X, -HalfW + 0.004f, HalfW - 0.004f);
                    p1.Y = Math.Clamp(p1.Y, -HalfH + 0.004f, HalfH - 0.004f);
                    int borderNode = AddNode(p1, _nodes[tip.NodeIndex].StainDark, _nodes[tip.NodeIndex].StainGold);
                    AddSegment(tip.NodeIndex, borderNode, tip.Generation);
                    stillAlive = false;
                    break;
                }

                // Exact segment-segment intersection & T-junction weld!
                if (TryFindCrackHit(p0, p1, tip.NodeIndex, tip.ParentSeg, out Vector2 hitPt, out int hitSegIdx)) {
                    ref CrackSegment hitSeg = ref _segs[hitSegIdx];
                    float myDark = _nodes[tip.NodeIndex].StainDark;
                    float myGold = _nodes[tip.NodeIndex].StainGold;

                    // Preserve generation-distinct staining in Song Ge Celadon ("Gold Thread & Iron Wire"):
                    // dried Gen-0 Iron Wire never bleeds black into later Gold Thread craze lines!
                    if (_preset == GlazePreset.KintsugiUrushi) {
                        float parentGold = 0.5f * (_nodes[hitSeg.NodeA].StainGold + _nodes[hitSeg.NodeB].StainGold);
                        myGold = MathF.Max(myGold, parentGold * 0.92f);
                    } else if (_preset == GlazePreset.BlancDeChine) {
                        float parentDark = 0.5f * (_nodes[hitSeg.NodeA].StainDark + _nodes[hitSeg.NodeB].StainDark);
                        myDark = MathF.Max(myDark, parentDark * 0.78f);
                    }

                    int juncNode = AddNode(hitPt, myDark, myGold);
                    AddSegment(tip.NodeIndex, juncNode, tip.Generation);

                    float chordScale = Math.Clamp(tip.RunLength / 1.15f, 0.05f, 1.0f);
                    _pendingPings.Enqueue(new PingEvent {
                        ShardScale = chordScale,
                        Pan = hitPt.X / HalfW,
                        Intensity = 0.40f + 0.48f * chordScale,
                    });

                    stillAlive = false;
                    break;
                }

                // Advance normally (keep Kintsugi gold 100% continuous so no gold seam ever fragments into flecks!)
                float attenDark = _preset == GlazePreset.BlancDeChine ? 0.972f : 0.996f;
                float attenGold = _preset == GlazePreset.KintsugiUrushi ? 1.0f : 0.997f;
                int nextNode = AddNode(p1, _nodes[tip.NodeIndex].StainDark * attenDark, _nodes[tip.NodeIndex].StainGold * attenGold);
                int newSeg = AddSegment(tip.NodeIndex, nextNode, tip.Generation);
                tip.NodeIndex = nextNode;
                tip.Pos = p1;
                tip.Dir = targetDir;
                tip.ParentSeg = newSeg;
                tip.RunLength += stepLen;

                // Columnar Basalt Yoffe / 120-degree hexagonal bifurcation in equibiaxial zones
                if (isBasalt
                    && tip.RunLength > 0.20f
                    && sigma1 > 0.42f
                    && sigma2 > 0.74f * sigma1
                    && _rng.NextDouble() < 0.055) {
                    float baseA = MathF.Atan2(tip.Dir.Y, tip.Dir.X);
                    Vector2 branchA = new Vector2(MathF.Cos(baseA + 0.98f), MathF.Sin(baseA + 0.98f));
                    Vector2 branchB = new Vector2(MathF.Cos(baseA - 0.98f), MathF.Sin(baseA - 0.98f));
                    tip.Dir = branchA;
                    tip.RunLength = 0f;
                    SpawnTip(nextNode, p1, branchB, tip.Generation + 0.35f, newSeg);
                    break;
                }
            }

            tip.Alive = stillAlive;
            if (stillAlive) {
                aliveCount++;
                stressSum += sigma1;
            }
        }

        _activeTipCount = aliveCount;
        MeanActiveStress = aliveCount > 0 ? Math.Clamp(stressSum / aliveCount, 0f, 1f) : 0f;
    }

    private static bool tipTooLong(in ActiveTip tip) => tip.RunLength > 5.5f;

    // =========================================================================
    // Columnar Basalt: Lloyd-Relaxed Centroidal Voronoi Straight-Faceted Columns
    // =========================================================================
    private void BuildBasaltColumnJoints() {
        // Generate ~76 jittered volcanic contraction centers across [-HalfW-0.35, +HalfW+0.35] x [-HalfH-0.35, +HalfH+0.35]
        // and apply 2 rounds of partial Lloyd relaxation (preserving natural 5-, 6-, and 7-sided Giant's Causeway columns!)
        int nx = 11;
        int ny = 7;
        int siteCount = nx * ny;
        Vector2[] sites = new Vector2[siteCount];
        float spanX = 2.0f * HalfW + 0.72f;
        float spanY = 2.0f * HalfH + 0.72f;
        float dx = spanX / nx;
        float dy = spanY / ny;

        for (int r = 0; r < ny; r++) {
            for (int c = 0; c < nx; c++) {
                float sx = -HalfW - 0.36f + (c + 0.5f * (r & 1) + 0.25f) * dx + ((float)_rng.NextDouble() - 0.5f) * dx * 0.58f;
                float sy = -HalfH - 0.36f + (r + 0.5f) * dy + ((float)_rng.NextDouble() - 0.5f) * dy * 0.58f;
                sites[r * nx + c] = new Vector2(sx, sy);
            }
        }

        List<Vector2> poly = new(24);
        List<Vector2> nextPoly = new(24);
        List<int> edgeOwner = new(24);
        List<int> nextOwner = new(24);

        // 2 gentle partial Lloyd steps (alpha = 0.58) -> balanced ~120-deg junctions while keeping natural 5/6/7-gons!
        for (int pass = 0; pass < 2; pass++) {
            Vector2[] nextSites = new Vector2[siteCount];
            for (int i = 0; i < siteCount; i++) {
                ComputeVoronoiCell(i, sites, poly, nextPoly, edgeOwner, nextOwner);
                if (poly.Count >= 3) {
                    Vector2 centroid = ComputePolygonCentroid(poly);
                    nextSites[i] = Vector2.Lerp(sites[i], centroid, 0.58f);
                } else {
                    nextSites[i] = sites[i];
                }
            }
            sites = nextSites;
        }

        // Extract unique interior Voronoi joint facets (canonical i < owner) and schedule progressive cooling front!
        Vector2 epicenterA = new Vector2(-0.85f, 0.35f);
        Vector2 epicenterB = new Vector2(0.95f, -0.30f);

        for (int i = 0; i < siteCount; i++) {
            ComputeVoronoiCell(i, sites, poly, nextPoly, edgeOwner, nextOwner);
            int m = poly.Count;
            for (int e = 0; e < m; e++) {
                int j = edgeOwner[e];
                if (j <= i) {
                    continue;
                }
                Vector2 a = poly[e];
                Vector2 b = poly[(e + 1) % m];
                if ((MathF.Abs(a.X) > HalfW + 0.05f && MathF.Abs(b.X) > HalfW + 0.05f) ||
                    (MathF.Abs(a.Y) > HalfH + 0.05f && MathF.Abs(b.Y) > HalfH + 0.05f)) {
                    continue;
                }
                if (Vector2.DistanceSquared(a, b) < 1e-5f) {
                    continue;
                }

                Vector2 mid = 0.5f * (a + b);
                float dWave = MathF.Min(Vector2.Distance(mid, epicenterA), Vector2.Distance(mid, epicenterB));
                float tTrig = dWave * 2.8f + (float)_rng.NextDouble() * 0.65f;

                _basaltJoints.Add(new BasaltJoint {
                    A = a,
                    B = b,
                    TriggerTime = tTrig,
                    Progress = 0f,
                    CurrentNode = -1,
                    Started = false,
                    Finished = false,
                });
            }
        }
    }

    private static void ComputeVoronoiCell(
        int siteIdx,
        Vector2[] sites,
        List<Vector2> poly,
        List<Vector2> nextPoly,
        List<int> edgeOwner,
        List<int> nextOwner) {
        float bx = HalfW + 0.45f;
        float by = HalfH + 0.45f;
        poly.Clear();
        edgeOwner.Clear();
        poly.Add(new Vector2(-bx, -by));
        poly.Add(new Vector2( bx, -by));
        poly.Add(new Vector2( bx,  by));
        poly.Add(new Vector2(-bx,  by));
        edgeOwner.Add(-1);
        edgeOwner.Add(-1);
        edgeOwner.Add(-1);
        edgeOwner.Add(-1);

        Vector2 si = sites[siteIdx];
        for (int j = 0; j < sites.Length; j++) {
            if (j == siteIdx || poly.Count < 3) {
                continue;
            }
            Vector2 sj = sites[j];
            Vector2 diff = sj - si;
            if (diff.LengthSquared() > 1.85f) {
                continue;
            }
            Vector2 mid = 0.5f * (si + sj);

            // Clip polygon to half-plane dot(p - mid, diff) <= 0
            nextPoly.Clear();
            nextOwner.Clear();
            int count = poly.Count;
            for (int k = 0; k < count; k++) {
                Vector2 cur = poly[k];
                Vector2 nxt = poly[(k + 1) % count];
                int curOwn = edgeOwner[k];

                float dCur = Vector2.Dot(cur - mid, diff);
                float dNxt = Vector2.Dot(nxt - mid, diff);
                bool curIn = dCur <= 0f;
                bool nxtIn = dNxt <= 0f;

                if (curIn && nxtIn) {
                    nextPoly.Add(nxt);
                    nextOwner.Add(curOwn);
                } else if (curIn && !nxtIn) {
                    float t = dCur / (dCur - dNxt);
                    nextPoly.Add(Vector2.Lerp(cur, nxt, t));
                    nextOwner.Add(j);
                } else if (!curIn && nxtIn) {
                    float t = dCur / (dCur - dNxt);
                    nextPoly.Add(Vector2.Lerp(cur, nxt, t));
                    nextOwner.Add(curOwn);
                    nextPoly.Add(nxt);
                    nextOwner.Add(curOwn);
                }
            }

            poly.Clear();
            poly.AddRange(nextPoly);
            edgeOwner.Clear();
            edgeOwner.AddRange(nextOwner);
        }
    }

    private static Vector2 ComputePolygonCentroid(List<Vector2> poly) {
        float area2 = 0f;
        Vector2 sum = Vector2.Zero;
        int n = poly.Count;
        for (int i = 0; i < n; i++) {
            Vector2 p0 = poly[i];
            Vector2 p1 = poly[(i + 1) % n];
            float cross = p0.X * p1.Y - p1.X * p0.Y;
            area2 += cross;
            sum += (p0 + p1) * cross;
        }
        if (MathF.Abs(area2) < 1e-7f) {
            Vector2 avg = Vector2.Zero;
            for (int i = 0; i < n; i++) {
                avg += poly[i];
            }
            return avg / Math.Max(1, n);
        }
        return sum / (3.0f * area2);
    }

    private void StepBasaltColumnFront(float dt) {
        int active = 0;
        for (int i = 0; i < _basaltJoints.Count; i++) {
            BasaltJoint j = _basaltJoints[i];
            if (j.Finished || _simTime < j.TriggerTime) {
                continue;
            }
            if (_segCount >= MaxSegments - 4) {
                j.Finished = true;
                _basaltJoints[i] = j;
                continue;
            }

            if (!j.Started) {
                j.Started = true;
                j.CurrentNode = AddNode(j.A, dark: 0.35f, gold: 1.0f);
            }

            float len = Vector2.Distance(j.A, j.B);
            float stepFrac = Math.Clamp((dt * 1.35f) / MathF.Max(0.04f, len), 0.14f, 0.55f);
            float nextProg = MathF.Min(1.0f, j.Progress + stepFrac);
            Vector2 nextPt = Vector2.Lerp(j.A, j.B, nextProg);

            // Subtle micro-crystalline mineral facet irregularity (<= 0.12 * CellH) while staying straight-edged!
            if (nextProg < 0.999f) {
                Vector2 ab = Vector2.Normalize(j.B - j.A);
                Vector2 perp = new Vector2(-ab.Y, ab.X);
                nextPt += perp * (((float)_rng.NextDouble() - 0.5f) * CellH * 0.12f);
            }

            int nextNode = AddNode(nextPt, dark: 0.35f, gold: 1.0f);
            AddSegment(j.CurrentNode, nextNode, gen: 0.35f);
            j.CurrentNode = nextNode;
            j.Progress = nextProg;

            if (nextProg >= 0.999f) {
                j.Finished = true;
                _pendingPings.Enqueue(new PingEvent {
                    ShardScale = 0.55f,
                    Pan = Math.Clamp(nextPt.X / HalfW, -0.85f, 0.85f),
                    Intensity = 0.62f,
                });
            } else {
                active++;
            }

            _basaltJoints[i] = j;
        }

        _activeTipCount = active;
        MeanActiveStress = active > 0 ? 0.65f : 0f;
    }

    private void SampleProcessZoneStress(Vector2 tipPos, Vector2 dir, out float sxx, out float syy, out float sxy) {
        sxx = 0f;
        syy = 0f;
        sxy = 0f;
        float wSum = 0f;

        Vector2 perp = new Vector2(-dir.Y, dir.X);
        // Sample 5 points in a forward semicircle (1.6 to 3.4 cells ahead) so the tip smoothly
        // anticipates the relaxed stress boundary layer of any crack ahead!
        ReadOnlySpan<(float fwd, float side, float weight)> probes = stackalloc (float, float, float)[] {
            (1.6f,  0.0f, 1.3f),
            (2.8f,  0.0f, 1.4f),
            (2.4f,  1.5f, 0.9f),
            (2.4f, -1.5f, 0.9f),
            (3.6f,  0.0f, 1.0f),
        };

        for (int k = 0; k < probes.Length; k++) {
            var pr = probes[k];
            Vector2 sp = tipPos + dir * (pr.fwd * CellH) + perp * (pr.side * CellH);
            SampleBilinearStress(sp, out float xx, out float yy, out float xy);
            sxx += xx * pr.weight;
            syy += yy * pr.weight;
            sxy += xy * pr.weight;
            wSum += pr.weight;
        }

        float invW = 1f / wSum;
        sxx *= invW;
        syy *= invW;
        sxy *= invW;
    }

    private void SampleBilinearStress(Vector2 worldPt, out float sxx, out float syy, out float sxy) {
        float gx = Math.Clamp((worldPt.X + HalfW) / (2f * HalfW) * (GridW - 1), 0f, GridW - 1.001f);
        float gy = Math.Clamp((worldPt.Y + HalfH) / (2f * HalfH) * (GridH - 1), 0f, GridH - 1.001f);
        int x0 = (int)gx;
        int y0 = (int)gy;
        int x1 = Math.Min(x0 + 1, GridW - 1);
        int y1 = Math.Min(y0 + 1, GridH - 1);
        float tx = gx - x0;
        float ty = gy - y0;

        int i00 = y0 * GridW + x0;
        int i10 = y0 * GridW + x1;
        int i01 = y1 * GridW + x0;
        int i11 = y1 * GridW + x1;

        float w00 = (1f - tx) * (1f - ty);
        float w10 = tx * (1f - ty);
        float w01 = (1f - tx) * ty;
        float w11 = tx * ty;

        sxx = _sxx[i00] * w00 + _sxx[i10] * w10 + _sxx[i01] * w01 + _sxx[i11] * w11;
        syy = _syy[i00] * w00 + _syy[i10] * w10 + _syy[i01] * w01 + _syy[i11] * w11;
        sxy = _sxy[i00] * w00 + _sxy[i10] * w10 + _sxy[i01] * w01 + _sxy[i11] * w11;
    }

    private void SampleBilinearDisplacement(Vector2 worldPt, out Vector2 u) {
        float gx = Math.Clamp((worldPt.X + HalfW) / (2f * HalfW) * (GridW - 1), 0f, GridW - 1.001f);
        float gy = Math.Clamp((worldPt.Y + HalfH) / (2f * HalfH) * (GridH - 1), 0f, GridH - 1.001f);
        int x0 = (int)gx;
        int y0 = (int)gy;
        int x1 = Math.Min(x0 + 1, GridW - 1);
        int y1 = Math.Min(y0 + 1, GridH - 1);
        float tx = gx - x0;
        float ty = gy - y0;

        int i00 = y0 * GridW + x0;
        int i10 = y0 * GridW + x1;
        int i01 = y1 * GridW + x0;
        int i11 = y1 * GridW + x1;

        float w00 = (1f - tx) * (1f - ty);
        float w10 = tx * (1f - ty);
        float w01 = (1f - tx) * ty;
        float w11 = tx * ty;

        float ux = _ux[i00] * w00 + _ux[i10] * w10 + _ux[i01] * w01 + _ux[i11] * w11;
        float uy = _uy[i00] * w00 + _uy[i10] * w10 + _uy[i01] * w01 + _uy[i11] * w11;
        u = new Vector2(ux, uy);
    }

    // =========================================================================
    // Spontaneous Griffith Flaw Nucleation inside Unrelaxed Glaze Islands
    // =========================================================================
    private void TryNucleateStressPeak() {
        if (_activeTipCount > 64) {
            return;
        }

        // Stratified random sector scan across the interior glaze so every unrelaxed shard
        // (central and outer alike!) nucleates secondary & tertiary crazing once sigma_1 > flawStrength!
        int secX = _rng.Next(0, 5);
        int secY = _rng.Next(0, 4);
        int xMin = 18 + secX * ((GridW - 36) / 5);
        int xMax = Math.Min(GridW - 18, xMin + ((GridW - 36) / 5));
        int yMin = 14 + secY * ((GridH - 28) / 4);
        int yMax = Math.Min(GridH - 14, yMin + ((GridH - 28) / 4));

        int bestIdx = -1;
        float bestClearanceScore = 0f;

        float lateClearance = _preset == GlazePreset.KintsugiUrushi ? (CellH * 6.8f) : (CellH * 3.8f);
        float minClearance = _simTime < 2.0f
            ? (CellH * 13.0f)
            : (_simTime < 6.0f ? (CellH * 6.2f) : lateClearance);

        for (int probe = 0; probe < 72; probe++) {
            int x = _rng.Next(xMin, xMax);
            int y = _rng.Next(yMin, yMax);
            int idx = y * GridW + x;
            if (_bonds[idx] != 0xFF) {
                continue;
            }

            float sig1 = FieldTexData[idx].Z;
            float ratio = sig1 / _flawStrength[idx];
            if (ratio > 0.96f) {
                Vector2 wp = new Vector2(GridToWorldX(x), GridToWorldY(y));
                float dist = DistanceToNearestSegment(wp, out _);
                if (dist > minClearance) {
                    // Prefer the largest unsubdivided shard in this sector weighted by overstress!
                    float score = ratio * MathF.Min(dist, CellH * 18.0f);
                    if (score > bestClearanceScore) {
                        bestClearanceScore = score;
                        bestIdx = idx;
                    }
                }
            }
        }

        if (bestIdx < 0) {
            return;
        }

        int bx = bestIdx % GridW;
        int by = bestIdx / GridW;
        _flawStrength[bestIdx] = 99f;

        Vector2 pos = new Vector2(GridToWorldX(bx), GridToWorldY(by));
        float sxx = _sxx[bestIdx];
        float syy = _syy[bestIdx];
        float sxy = _sxy[bestIdx];
        float phi1 = 0.5f * MathF.Atan2(2f * sxy, sxx - syy);
        float crackAngle = phi1 + MathF.PI * 0.5f;

        float gen = (_segCount < 520 && _simTime < 1.8f) ? 0f : (_simTime < 7.5f ? 1f : 2f);

        if (_preset == GlazePreset.ColumnarBasalt && gen < 0.5f) {
            SpawnTripleStar(pos, crackAngle, gen, goldStain: 0.85f);
        } else {
            float dark = 0f;
            float gold = 0f;
            if (_preset == GlazePreset.SongGeCeladon) {
                // Jin Si Tie Xian: Gen-0 primary highways are Iron Wire; ALL interior subdivisions (Gen 1 & 2) are Gold Thread!
                dark = gen < 0.5f ? 0.95f : 0.0f;
                gold = gen >= 0.5f ? (gen < 1.5f ? 0.96f : 0.86f) : 0.0f;
            } else if (_preset == GlazePreset.KintsugiUrushi) {
                dark = 0.16f;
                gold = 1.0f;
            } else if (_preset == GlazePreset.BlancDeChine) {
                // Keep most secondary/tertiary porcelain craze pure white-on-white; only ~15% carry light cobalt!
                bool hasCobalt = _rng.NextDouble() < 0.12;
                dark = hasCobalt ? 0.65f : 0.0f;
                gold = 0.0f;
            }
            SpawnBilateralFlaw(pos, crackAngle, gen, dark, gold);
        }

        float scale = Math.Clamp(1.0f - gen * 0.38f, 0.15f, 1.0f);
        _pendingPings.Enqueue(new PingEvent {
            ShardScale = scale,
            Pan = pos.X / HalfW,
            Intensity = 0.50f + 0.35f * scale,
        });
    }

    // =========================================================================
    // Capillary Stain Diffusion & Physical Elastic Crack-Lip Yawn Measurement
    // =========================================================================
    private void StepCapillaryStainAndOpenings(float dt) {
        float wickRate = Math.Clamp(dt * 1.8f * _stainRate, 0f, 0.35f);
        bool isBasalt = _preset == GlazePreset.ColumnarBasalt;
        bool isCeladon = _preset == GlazePreset.SongGeCeladon;

        for (int s = 0; s < _segCount; s++) {
            ref CrackSegment seg = ref _segs[s];
            int a = seg.NodeA;
            int b = seg.NodeB;

            if (isBasalt) {
                // Basalt fissures glow magma-orange only while freshly fractured, cooling into dark stone chasms!
                float age = _simTime - seg.BirthTime;
                float magma = MathF.Exp(-age * 0.34f);
                _nodes[a].StainGold = MathF.Max(_nodes[a].StainGold * MathF.Exp(-dt * 0.28f), magma);
                _nodes[b].StainGold = MathF.Max(_nodes[b].StainGold * MathF.Exp(-dt * 0.28f), magma);
            } else if (wickRate > 0f && !isCeladon) {
                // Mass-conserving Fickian diffusion for Kintsugi & Cobalt (preserves spatial ink gradients!)
                float avgDark = 0.5f * (_nodes[a].StainDark + _nodes[b].StainDark);
                float avgGold = 0.5f * (_nodes[a].StainGold + _nodes[b].StainGold);
                float targetGold = _preset == GlazePreset.KintsugiUrushi
                    ? (0.55f * avgGold + 0.45f * MathF.Max(_nodes[a].StainGold, _nodes[b].StainGold))
                    : avgGold;

                _nodes[a].StainDark += (avgDark - _nodes[a].StainDark) * wickRate;
                _nodes[b].StainDark += (avgDark - _nodes[b].StainDark) * wickRate;
                _nodes[a].StainGold += (targetGold - _nodes[a].StainGold) * wickRate;
                _nodes[b].StainGold += (targetGold - _nodes[b].StainGold) * wickRate;
            }

            // Measure true physical crack-opening displacement jump (u^+ - u^-) · n across the crack!
            Vector2 mid = 0.5f * (seg.P0 + seg.P1);
            Vector2 offset = seg.Normal * (CellH * 1.15f);
            SampleBilinearDisplacement(mid + offset, out Vector2 uPlus);
            SampleBilinearDisplacement(mid - offset, out Vector2 uMinus);
            float normalJump = MathF.Max(0f, Vector2.Dot(uPlus - uMinus, seg.Normal)) / CellH;

            // Pronounced hierarchical width contrast: Iron Wire (~1.55) vs Gold Thread (~0.52) vs Filigree (~0.32)!
            float baseHierarchy = seg.Generation < 0.5f ? 0.95f : (seg.Generation < 1.5f ? 0.42f : 0.26f);
            float jumpScale = seg.Generation < 0.5f ? 0.72f : 0.25f;
            seg.Opening = Math.Clamp(baseHierarchy + normalJump * jumpScale, 0.24f, 1.85f);
        }
    }

    // =========================================================================
    // Exact Sub-Cell Bond Severing & Spatial-Hash Segment Intersection
    // =========================================================================
    private void SeverElasticBondsAlongSegment(Vector2 p0, Vector2 p1) {
        int gx0 = Math.Clamp(WorldToGridX(MathF.Min(p0.X, p1.X)) - 2, 0, GridW - 1);
        int gx1 = Math.Clamp(WorldToGridX(MathF.Max(p0.X, p1.X)) + 2, 0, GridW - 1);
        int gy0 = Math.Clamp(WorldToGridY(MathF.Min(p0.Y, p1.Y)) - 2, 0, GridH - 1);
        int gy1 = Math.Clamp(WorldToGridY(MathF.Max(p0.Y, p1.Y)) + 2, 0, GridH - 1);

        ReadOnlySpan<int> fwdDirs = stackalloc int[] { 0, 2, 4, 5 };

        for (int y = gy0; y <= gy1; y++) {
            float ay = GridToWorldY(y);
            for (int x = gx0; x <= gx1; x++) {
                int idx = y * GridW + x;
                byte mask = _bonds[idx];
                if (mask == 0) {
                    continue;
                }
                float ax = GridToWorldX(x);
                Vector2 a = new Vector2(ax, ay);

                // Only test the 4 forward bonds (E:0, N:2, NE:4, NW:5) and clear symmetrically!
                for (int k = 0; k < fwdDirs.Length; k++) {
                    int d = fwdDirs[k];
                    if ((mask & (1 << d)) == 0) {
                        continue;
                    }
                    int nx = x + Dx[d];
                    int ny = y + Dy[d];
                    if (nx < 0 || nx >= GridW || ny < 0 || ny >= GridH) {
                        continue;
                    }
                    Vector2 b = new Vector2(GridToWorldX(nx), GridToWorldY(ny));
                    if (SegmentsCross(p0, p1, a, b, out _)) {
                        _bonds[idx] = (byte)(_bonds[idx] & ~(1 << d));
                        int nIdx = ny * GridW + nx;
                        int opp = OppBit[d];
                        _bonds[nIdx] = (byte)(_bonds[nIdx] & ~(1 << opp));
                        mask = _bonds[idx];
                    }
                }
            }
        }
    }

    private bool TryFindCrackHit(
        Vector2 p0,
        Vector2 p1,
        int ignoreNode,
        int ignoreSeg,
        out Vector2 hitPt,
        out int hitSegIdx) {
        hitPt = p1;
        hitSegIdx = -1;
        float bestT = 1.0001f;
        float snapRadius = CellH * 0.72f;
        float snapR2 = snapRadius * snapRadius;

        WorldToTile(Vector2.Min(p0, p1) - new Vector2(snapRadius), out int tx0, out int ty0);
        WorldToTile(Vector2.Max(p0, p1) + new Vector2(snapRadius), out int tx1, out int ty1);

        for (int ty = ty0; ty <= ty1; ty++) {
            for (int tx = tx0; tx <= tx1; tx++) {
                List<int> bucket = _segBuckets[ty * TileCols + tx];
                for (int k = 0; k < bucket.Count; k++) {
                    int sIdx = bucket[k];
                    if (sIdx == ignoreSeg) {
                        continue;
                    }
                    ref CrackSegment seg = ref _segs[sIdx];
                    if (seg.NodeA == ignoreNode || seg.NodeB == ignoreNode) {
                        continue;
                    }

                    // 1. Exact crossing test
                    if (SegmentsCross(p0, p1, seg.P0, seg.P1, out float tCross)) {
                        if (tCross < bestT) {
                            bestT = tCross;
                            hitPt = Vector2.Lerp(p0, p1, tCross);
                            hitSegIdx = sIdx;
                        }
                        continue;
                    }

                    // 2. Endpoint proximity weld so grazing/nearly-touching T-junctions never leave microscopic gaps!
                    Vector2 closest = ClosestPointOnSegment(p1, seg.P0, seg.P1);
                    float d2 = Vector2.DistanceSquared(p1, closest);
                    if (d2 < snapR2 && bestT > 0.999f) {
                        // Only weld if moving toward the segment
                        if (Vector2.DistanceSquared(p0, closest) > d2) {
                            bestT = 0.999f;
                            hitPt = closest;
                            hitSegIdx = sIdx;
                        }
                    }
                }
            }
        }

        return hitSegIdx >= 0;
    }

    private float DistanceToNearestOtherSegment(Vector2 pt, int ignoreNode, int ignoreSeg, out int nearestSeg) {
        nearestSeg = -1;
        float bestD2 = 1e9f;
        float searchR = CellH * 5.0f;

        WorldToTile(pt - new Vector2(searchR), out int tx0, out int ty0);
        WorldToTile(pt + new Vector2(searchR), out int tx1, out int ty1);

        for (int ty = ty0; ty <= ty1; ty++) {
            for (int tx = tx0; tx <= tx1; tx++) {
                List<int> bucket = _segBuckets[ty * TileCols + tx];
                for (int k = 0; k < bucket.Count; k++) {
                    int sIdx = bucket[k];
                    if (sIdx == ignoreSeg) {
                        continue;
                    }
                    ref CrackSegment seg = ref _segs[sIdx];
                    if (seg.NodeA == ignoreNode || seg.NodeB == ignoreNode) {
                        continue;
                    }
                    Vector2 cp = ClosestPointOnSegment(pt, seg.P0, seg.P1);
                    float d2 = Vector2.DistanceSquared(pt, cp);
                    if (d2 < bestD2) {
                        bestD2 = d2;
                        nearestSeg = sIdx;
                    }
                }
            }
        }

        return MathF.Sqrt(bestD2);
    }

    private float DistanceToNearestSegment(Vector2 pt, out int nearestSeg) {
        nearestSeg = -1;
        float bestD2 = 1e9f;
        float searchR = CellH * 14f;

        WorldToTile(pt - new Vector2(searchR), out int tx0, out int ty0);
        WorldToTile(pt + new Vector2(searchR), out int tx1, out int ty1);

        for (int ty = ty0; ty <= ty1; ty++) {
            for (int tx = tx0; tx <= tx1; tx++) {
                List<int> bucket = _segBuckets[ty * TileCols + tx];
                for (int k = 0; k < bucket.Count; k++) {
                    int sIdx = bucket[k];
                    ref CrackSegment seg = ref _segs[sIdx];
                    Vector2 cp = ClosestPointOnSegment(pt, seg.P0, seg.P1);
                    float d2 = Vector2.DistanceSquared(pt, cp);
                    if (d2 < bestD2) {
                        bestD2 = d2;
                        nearestSeg = sIdx;
                    }
                }
            }
        }

        return MathF.Sqrt(bestD2);
    }

    private static Vector2 ClosestPointOnSegment(Vector2 p, Vector2 a, Vector2 b) {
        Vector2 ab = b - a;
        float len2 = ab.LengthSquared();
        if (len2 < 1e-10f) {
            return a;
        }
        float t = Math.Clamp(Vector2.Dot(p - a, ab) / len2, 0f, 1f);
        return a + ab * t;
    }

    private static bool SegmentsCross(Vector2 a0, Vector2 a1, Vector2 b0, Vector2 b1, out float tA) {
        tA = 1f;
        Vector2 r = a1 - a0;
        Vector2 s = b1 - b0;
        float rxs = r.X * s.Y - r.Y * s.X;
        if (MathF.Abs(rxs) < 1e-9f) {
            return false;
        }
        Vector2 qp = b0 - a0;
        float t = (qp.X * s.Y - qp.Y * s.X) / rxs;
        float u = (qp.X * r.Y - qp.Y * r.X) / rxs;
        if (t >= -1e-4f && t <= 1.0001f && u >= -1e-4f && u <= 1.0001f) {
            tA = Math.Clamp(t, 0f, 1f);
            return true;
        }
        return false;
    }

    private void InsertSegmentIntoBuckets(int segIdx, Vector2 p0, Vector2 p1) {
        float pad = 0.055f; // Wide margin for continuous shard cupping & subsurface glaze halo across tile borders!
        WorldToTile(Vector2.Min(p0, p1) - new Vector2(pad), out int tx0, out int ty0);
        WorldToTile(Vector2.Max(p0, p1) + new Vector2(pad), out int tx1, out int ty1);

        for (int ty = ty0; ty <= ty1; ty++) {
            for (int tx = tx0; tx <= tx1; tx++) {
                _segBuckets[ty * TileCols + tx].Add(segIdx);
            }
        }
    }

    private void PackGpuData() {
        for (int s = 0; s < _segCount; s++) {
            ref CrackSegment seg = ref _segs[s];
            float dark = 0.5f * (_nodes[seg.NodeA].StainDark + _nodes[seg.NodeB].StainDark);
            float gold = 0.5f * (_nodes[seg.NodeA].StainGold + _nodes[seg.NodeB].StainGold);
            GpuSegments[s] = new CrackSegGpu {
                P0 = seg.P0,
                P1 = seg.P1,
                Opening = seg.Opening,
                Generation = seg.Generation,
                StainDark = dark,
                StainGold = gold,
            };
        }

        int cursor = 0;
        for (int t = 0; t < _segBuckets.Length; t++) {
            List<int> bucket = _segBuckets[t];
            uint start = (uint)cursor;
            uint count = 0;
            for (int k = 0; k < bucket.Count && cursor < MaxTileRefs; k++) {
                GpuTileIndices[cursor++] = (uint)bucket[k];
                count++;
            }
            GpuTileRanges[t] = new TileRangeGpu {
                Start = start,
                Count = count,
            };
        }
        GpuTileIndexCount = cursor;
    }

    private static float GridToWorldX(int x) => -HalfW + (2f * HalfW * x) / (GridW - 1);
    private static float GridToWorldY(int y) => -HalfH + (2f * HalfH * y) / (GridH - 1);
    private static int WorldToGridX(float wx) => (int)MathF.Round((wx + HalfW) / (2f * HalfW) * (GridW - 1));
    private static int WorldToGridY(float wy) => (int)MathF.Round((wy + HalfH) / (2f * HalfH) * (GridH - 1));

    private static void WorldToTile(Vector2 wp, out int tx, out int ty) {
        float ux = (wp.X + HalfW) / (2f * HalfW);
        float uy = (wp.Y + HalfH) / (2f * HalfH);
        tx = Math.Clamp((int)(ux * TileCols), 0, TileCols - 1);
        ty = Math.Clamp((int)(uy * TileRows), 0, TileRows - 1);
    }
}
