using System.Numerics;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential)]
internal struct BubbleGpu {
    public Vector4 CenterAndRadius; // xyz = center, w = radius R
    public Vector4 OpticsAndWobble; // x = harmonicHue, y = filmThickness, z = quadCos, w = quadSin
    public Vector4 EnergyAndFlags;  // x = birthFlash, y = shockGlow, z = domeScale, w = active (1 or 0)
}

[StructLayout(LayoutKind.Sequential)]
internal struct RopePointGpu {
    public Vector4 PosAndStretch;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RopeMetaGpu {
    public float HarmonicHue;
    public float BirthGlow;
    public float Opacity;
    public uint Flags; // bits 16..23: retractGap [0..255]
}

[StructLayout(LayoutKind.Sequential)]
internal struct DropletGpu {
    public Vector4 PosAndSize;
    public Vector4 Meta;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SpokeSegGpu {
    public Vector4 PosA;
    public Vector4 PosB;
    public Vector4 Meta;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FoamNodeGpu {
    public Vector4 PosAndSize;
    public Vector4 Meta;
}

/// <summary>
/// Analytical Plateau / Apollonius soap-bubble cluster driven by prime factorization:
///   - Each unique prime F sprouts a logarithmic chain Origin -> v_F(1) -> v_F(2) -> ...
///     that radially repulses other prime chains across 360 degrees.
///   - Each bubble chamber i is defined by center c_i, radius R_i, Laplace pressure P_i ~ 1/R_i,
///     and damped Rayleigh-Plateau quadrupole oscillation (qCos, qSin).
///   - Touching bubbles equilibrate at exact 120-degree Plateau contact distance
///     d* = sqrt(R_i^2 + R_j^2 - R_i * R_j), partitioning space along exact circular/spherical
///     Apollonius septa with zero crossings, zero kinks, and true translucent dome surfaces.
///   - When a new composite integer N arrives, its boundary between terminal v_F(e) vertices
///     recursively bisects every bubble it crosses into two disjoint daughter bubbles (and buds
///     a new chamber if reaching into open space).
///   - Popping either ruptures a shared septum (uniting two bubbles into one larger bubble with
///     high-energy prolate-oblate oscillation and neighbor slosh) or bursts an outer bubble.
/// </summary>
internal sealed class PlanarSoapFoam {
    public const int MaxBubbles = 64;
    public const int PointsPerRope = 9;
    public const int MaxTransientArcs = 32;
    public const int MaxDroplets = 512;

    private struct Bubble {
        public bool Active;
        public Vector2 Pos;
        public Vector2 Vel;
        public float Radius;
        public float TargetRadius;
        public float Hue;
        public float Age;
        public float Thickness;
        public float BirthFlash;
        public float ShockGlow;
        public float QuadCos;
        public float QuadSin;
        public float QuadVelCos;
        public float QuadVelSin;
        public int IntegerN;
    }

    private struct TransientArc {
        public bool Active;
        public bool IsRuptureUnzip;
        public float Progress;
        public float Duration;
        public float Hue;
        public Vector3 P0;
        public Vector3 P1;
        public Vector3 P2;
        public Vector3 P3;
        public Vector3 P4;
        public Vector3 P5;
        public Vector3 P6;
        public Vector3 P7;
        public Vector3 P8;
    }

    private struct PopDroplet {
        public bool Active;
        public float X;
        public float Y;
        public float Z;
        public float Vx;
        public float Vy;
        public float Vz;
        public float Life;
        public float MaxLife;
        public float Size;
        public float Hue;
    }

    private readonly PrimeFoamGraph _graph;

    private readonly int _spokeVertCount;
    private readonly float[] _spokeX;
    private readonly float[] _spokeY;
    private readonly float[] _spokeGlow;
    private readonly bool[] _spokeActive;
    private readonly int _chainCount;
    private readonly int[] _chainActiveDepth;
    private readonly float[] _chainAngle;
    private readonly float[] _chainOmega;
    private float _originGlow = 1.0f;

    private readonly Bubble[] _bubbles = new Bubble[MaxBubbles];
    private readonly TransientArc[] _arcs = new TransientArc[MaxTransientArcs];
    private readonly PopDroplet[] _droplets = new PopDroplet[MaxDroplets];
    private int _dropletCursor;

    private uint _rng = 0x9e3779b9u;
    private double _popCooldown = 2.4;
    private float _shockEnergy;
    private Vector2 _shockEpicenter;

    private int _currentN = 1;
    private int _targetMaxN = 800;
    private double _growthAccum;
    private float _smoothedViewRadius = 6.2f;
    private int _popCount;

    public int CurrentN => _currentN;
    public int PopCount => _popCount;
    public float SmoothedViewRadius => _smoothedViewRadius;

    public int ActiveCellCount {
        get {
            int c = 0;
            for (int i = 0; i < MaxBubbles; i++) {
                if (_bubbles[i].Active) {
                    c++;
                }
            }
            return c;
        }
    }

    public int ActiveFilmCount {
        get {
            int active = ActiveCellCount;
            int septa = 0;
            for (int i = 0; i < MaxBubbles; i++) {
                if (!_bubbles[i].Active) {
                    continue;
                }
                for (int j = i + 1; j < MaxBubbles; j++) {
                    if (!_bubbles[j].Active) {
                        continue;
                    }
                    float d = Vector2.Distance(_bubbles[i].Pos, _bubbles[j].Pos);
                    if (d < (_bubbles[i].Radius + _bubbles[j].Radius) * 0.96f) {
                        septa++;
                    }
                }
            }
            return active + septa;
        }
    }

    public int ActiveSpokeCount {
        get {
            int c = 0;
            for (int i = 0; i < _chainCount; i++) {
                if (_chainActiveDepth[i] > 0) {
                    c++;
                }
            }
            return c;
        }
    }

    public PlanarSoapFoam(PrimeFoamGraph graph) {
        _graph = graph;
        _spokeVertCount = graph.SpokeVertices.Length;
        _spokeX = new float[_spokeVertCount];
        _spokeY = new float[_spokeVertCount];
        _spokeGlow = new float[_spokeVertCount];
        _spokeActive = new bool[_spokeVertCount];

        _chainCount = graph.PrimeChains.Length;
        _chainActiveDepth = new int[_chainCount];
        _chainAngle = new float[_chainCount];
        _chainOmega = new float[_chainCount];

        Reset(targetMaxN: 800);
    }

    public void Reset(int targetMaxN) {
        _targetMaxN = Math.Clamp(targetMaxN, 15, PrimeFoamGraph.MaxInteger);
        Array.Clear(_bubbles);
        Array.Clear(_arcs);
        Array.Clear(_droplets);
        Array.Clear(_spokeX);
        Array.Clear(_spokeY);
        Array.Clear(_spokeGlow);
        Array.Clear(_spokeActive);
        Array.Clear(_chainActiveDepth);
        Array.Clear(_chainAngle);
        Array.Clear(_chainOmega);

        _spokeActive[0] = true;
        _originGlow = 1.0f;

        _currentN = 1;
        _growthAccum = 0.0;
        _popCooldown = 2.2;
        _shockEnergy = 0f;
        _smoothedViewRadius = 6.0f;
        _popCount = 0;
    }

    public void BuildSettled(int targetN, float inflation, float chainRepulsion, int maxDesiredCells) {
        Reset(targetN);
        while (_currentN < _targetMaxN) {
            bool spawned = AdvanceOneInteger(audio: null, silent: true, inflation: inflation, showCutArc: false);
            if (spawned) {
                for (int k = 0; k < 8; k++) {
                    StepPhysics(1f / 60f, inflation, chainRepulsion);
                }
                int guard = 0;
                while (ActiveCellCount > maxDesiredCells && guard++ < 16) {
                    if (!PopRandomSurface(audio: null, silent: true, preferSharedSeptum: true)) {
                        break;
                    }
                    for (int k = 0; k < 8; k++) {
                        StepPhysics(1f / 60f, inflation, chainRepulsion);
                    }
                }
            }
        }

        for (int i = 0; i < 240; i++) {
            StepPhysics(1f / 60f, inflation, chainRepulsion);
        }

        Array.Clear(_arcs);
        Array.Clear(_droplets);
        for (int i = 0; i < MaxBubbles; i++) {
            if (_bubbles[i].Active) {
                _bubbles[i].BirthFlash = 0f;
                _bubbles[i].ShockGlow = 0f;
                _bubbles[i].QuadCos = 0f;
                _bubbles[i].QuadSin = 0f;
                _bubbles[i].QuadVelCos = 0f;
                _bubbles[i].QuadVelSin = 0f;
            }
        }
        Array.Clear(_spokeGlow);
        _shockEnergy = 0f;
        UpdateViewRadius(1.0f);
    }

    private double ComputeIntegersPerSecond() {
        if (_currentN < 24) {
            return 2.0;
        }
        if (_currentN < 80) {
            return 2.8;
        }
        return 3.6;
    }

    public void Step(
        float dt,
        float growthSpeed,
        float popRate,
        float inflation,
        float chainRepulsion,
        bool autoGrow,
        SoapBubbleSynth? audio) {
        float clampedDt = MathF.Min(dt, 0.033f);

        float glowDecay = MathF.Exp(-clampedDt * 1.8f);
        for (int s = 1; s < _spokeVertCount; s++) {
            _spokeGlow[s] *= glowDecay;
        }
        _originGlow = 0.28f + 0.72f * MathF.Max(0f, _originGlow - clampedDt * 0.9f);

        for (int i = 0; i < MaxBubbles; i++) {
            if (!_bubbles[i].Active) {
                continue;
            }
            _bubbles[i].Age += clampedDt;
            _bubbles[i].BirthFlash *= glowDecay;
            _bubbles[i].ShockGlow *= MathF.Exp(-clampedDt * 1.6f);
            _bubbles[i].Thickness = 0.32f + 0.68f * MathF.Exp(-_bubbles[i].Age * 0.045f);
        }

        for (int a = 0; a < MaxTransientArcs; a++) {
            if (_arcs[a].Active) {
                _arcs[a].Progress += clampedDt / MathF.Max(0.08f, _arcs[a].Duration);
                if (_arcs[a].Progress >= 1.0f) {
                    _arcs[a].Active = false;
                }
            }
        }

        _shockEnergy *= MathF.Exp(-clampedDt * 1.35f);
        StepDroplets(clampedDt);

        int currentCells = ActiveCellCount;
        if (autoGrow) {
            bool allowBirth = popRate <= 0.02f || currentCells < 22;
            if (_currentN < _targetMaxN && allowBirth) {
                double rate = ComputeIntegersPerSecond() * Math.Max(0.15f, growthSpeed);
                _growthAccum += clampedDt * rate;
                if (_growthAccum >= 1.0) {
                    _growthAccum -= 1.0;
                    if (_growthAccum > 1.2) {
                        _growthAccum = 1.2;
                    }
                    AdvanceOneInteger(audio, silent: false, inflation: inflation, showCutArc: true);
                }
            } else if (_currentN >= _targetMaxN) {
                Reset(_targetMaxN);
            }
        }

        currentCells = ActiveCellCount;
        if (popRate > 0.02f && currentCells >= 5) {
            float crowdFactor = currentCells > 15
                ? 1.65f + (currentCells - 15) * 0.35f
                : Math.Clamp((currentCells - 4) / 11.0f, 0.25f, 1.15f);
            _popCooldown -= clampedDt * popRate * crowdFactor;
            if (_popCooldown <= 0.0) {
                bool preferUnion = NextFloat01() < 0.72f || currentCells > 14;
                PopRandomSurface(audio, silent: false, preferSharedSeptum: preferUnion);
                _popCooldown = 1.40 + 1.45 * NextFloat01();
            }
        }

        const int substeps = 3;
        float subDt = clampedDt / substeps;
        for (int k = 0; k < substeps; k++) {
            StepPhysics(subDt, inflation, chainRepulsion);
        }

        UpdateViewRadius(clampedDt);
    }

    private bool AdvanceOneInteger(SoapBubbleSynth? audio, bool silent, float inflation, bool showCutArc) {
        if (_currentN >= PrimeFoamGraph.MaxInteger) {
            return false;
        }
        _currentN++;
        IntegerEntry entry = _graph.Integers[_currentN];
        if (!entry.IsPolychromatic) {
            return false;
        }

        PrimePowerFactor[] factors = entry.Factors;

        int partnerChainHint = -1;
        for (int i = 0; i < factors.Length; i++) {
            int pIdx = factors[i].PrimeIndex;
            if (_chainActiveDepth[pIdx] > 0) {
                partnerChainHint = pIdx;
                break;
            }
        }

        for (int i = 0; i < factors.Length; i++) {
            EnsurePrimeChainUpTo(factors[i].PrimeIndex, factors[i].Exponent, partnerChainHint);
            if (partnerChainHint < 0) {
                partnerChainHint = factors[i].PrimeIndex;
            }
            _spokeGlow[factors[i].SpokeVertexIndex] = 1.0f;
        }
        _originGlow = MathF.Max(_originGlow, 0.72f);

        if (ActiveCellCount == 0) {
            Vector2 pA = SpokePos(factors[0].SpokeVertexIndex) * 0.55f;
            Vector2 pB = SpokePos(factors[1].SpokeVertexIndex) * 0.55f;
            Vector2 mid = 0.5f * (pA + pB);
            Vector2 dir = Vector2.Normalize(pB - pA + new Vector2(1e-4f, 0f));
            SpawnBubble(mid - dir * 0.95f, targetRadius: 1.95f, entry.HarmonicHue, entry.N);
            SpawnBubble(mid + dir * 0.95f, targetRadius: 1.85f, Frac(entry.HarmonicHue + 0.14f), entry.N);
        } else {
            for (int i = 0; i < factors.Length - 1; i++) {
                Vector2 pA = SpokePos(factors[i].SpokeVertexIndex);
                Vector2 pB = SpokePos(factors[i + 1].SpokeVertexIndex);
                BisectAlongCompositeArc(pA, pB, entry.N, entry.HarmonicHue, inflation, showCutArc);
            }
        }

        if (!silent && audio is not null) {
            float meanX = 0f;
            for (int i = 0; i < factors.Length; i++) {
                meanX += _spokeX[factors[i].SpokeVertexIndex];
            }
            meanX /= factors.Length;
            float pan = Math.Clamp(meanX / MathF.Max(4f, _smoothedViewRadius), -0.78f, 0.78f);
            audio.TriggerComposite(factors, pan, _currentN < 80 ? 0.86f : 0.60f);
        }

        return true;
    }

    private void BisectAlongCompositeArc(
        Vector2 pA,
        Vector2 pB,
        int integerN,
        float hue,
        float inflation,
        bool showCutArc) {
        Vector2 clusterCenter = ComputeClusterCentroid();
        Vector2 sA = pA * 0.62f;
        Vector2 sB = pB * 0.62f;
        Vector2 chord = sB - sA;
        float chordLen = chord.Length();
        if (chordLen < 1e-3f) {
            return;
        }
        Vector2 tang = chord / chordLen;
        Vector2 outNorm = new Vector2(-tang.Y, tang.X);
        if (Vector2.Dot(outNorm, 0.5f * (sA + sB) - clusterCenter) < 0f) {
            outNorm = -outNorm;
        }

        float bow = (0.22f + 0.16f * inflation) * MathF.Min(chordLen, 3.2f);
        Span<Vector2> arcPts = stackalloc Vector2[PointsPerRope];
        for (int k = 0; k < PointsPerRope; k++) {
            float u = k / (float)(PointsPerRope - 1);
            arcPts[k] = Vector2.Lerp(sA, sB, u) + outNorm * (bow * MathF.Sin(MathF.PI * u));
        }

        if (showCutArc) {
            RecordTransientArc(arcPts, hue, isRupture: false, duration: 0.34f);
        }

        Span<int> crossed = stackalloc int[MaxBubbles];
        Span<Vector2> cutNormals = stackalloc Vector2[MaxBubbles];
        int crossedCount = 0;

        for (int b = 0; b < MaxBubbles; b++) {
            // Only bisect bubbles large enough (>= 1.65) so small inner chambers never splinter into crumbs!
            if (!_bubbles[b].Active || _bubbles[b].Radius < 1.65f) {
                continue;
            }
            float minDist = float.MaxValue;
            Vector2 bestSegTang = tang;
            for (int k = 0; k < PointsPerRope - 1; k++) {
                Vector2 a = arcPts[k];
                Vector2 c = arcPts[k + 1];
                Vector2 ac = c - a;
                float l2 = ac.LengthSquared();
                float t = l2 > 1e-6f ? Math.Clamp(Vector2.Dot(_bubbles[b].Pos - a, ac) / l2, 0f, 1f) : 0f;
                Vector2 proj = a + ac * t;
                float d = Vector2.Distance(_bubbles[b].Pos, proj);
                if (d < minDist) {
                    minDist = d;
                    bestSegTang = l2 > 1e-6f ? ac / MathF.Sqrt(l2) : tang;
                }
            }

            if (minDist < _bubbles[b].Radius * 0.68f) {
                crossed[crossedCount] = b;
                cutNormals[crossedCount] = new Vector2(-bestSegTang.Y, bestSegTang.X);
                crossedCount++;
            }
        }

        if (crossedCount > 0) {
            for (int m = 0; m < crossedCount; m++) {
                if (ActiveCellCount >= MaxBubbles - 2) {
                    break;
                }
                BisectSingleBubble(crossed[m], cutNormals[m], hue, integerN);
            }
        } else if (ActiveCellCount < MaxBubbles - 1) {
            Vector2 targetDir = Vector2.Normalize((sB.LengthSquared() >= sA.LengthSquared() ? sB : sA) - clusterCenter + new Vector2(0.1f, 0f));
            int anchor = FindOutermostBubbleInDirection(targetDir);
            float newR = 1.45f + 0.55f * NextFloat01();
            if (anchor >= 0) {
                float dPlateau = ComputePlateauDistance(_bubbles[anchor].Radius, newR);
                Vector2 spawnPos = _bubbles[anchor].Pos + targetDir * dPlateau;
                SpawnBubble(spawnPos, newR, hue, integerN);
            } else {
                SpawnBubble(targetDir * 1.5f, newR, hue, integerN);
            }
        }
    }

    private void BisectSingleBubble(int bIdx, Vector2 splitNormal, float newHue, int integerN) {
        Bubble parent = _bubbles[bIdx];
        float asym = 0.45f + 0.10f * NextFloat01();
        float totalR2 = parent.TargetRadius * parent.TargetRadius * 1.18f;
        float r1 = Math.Clamp(MathF.Sqrt(totalR2 * asym), 1.45f, 3.2f);
        float r2 = Math.Clamp(MathF.Sqrt(totalR2 * (1f - asym)), 1.45f, 3.2f);

        float sep = 0.44f * parent.Radius;
        Vector2 c1 = parent.Pos - splitNormal * sep;
        Vector2 c2 = parent.Pos + splitNormal * sep;

        float angle = MathF.Atan2(splitNormal.Y, splitNormal.X);
        float qCos = -0.14f * MathF.Cos(2f * angle);
        float qSin = -0.14f * MathF.Sin(2f * angle);

        _bubbles[bIdx] = new Bubble {
            Active = true,
            Pos = c1,
            Vel = parent.Vel - splitNormal * 1.35f,
            Radius = r1 * 0.92f,
            TargetRadius = r1,
            Hue = Frac(0.65f * parent.Hue + 0.35f * newHue),
            Age = 0f,
            Thickness = 1.0f,
            BirthFlash = 0.85f,
            ShockGlow = 0.25f,
            QuadCos = qCos,
            QuadSin = qSin,
            IntegerN = integerN,
        };

        int slot2 = SpawnBubble(c2, r2, newHue, integerN);
        if (slot2 >= 0) {
            _bubbles[slot2].Vel = parent.Vel + splitNormal * 1.35f;
            _bubbles[slot2].QuadCos = qCos;
            _bubbles[slot2].QuadSin = qSin;
        }
    }

    private int SpawnBubble(Vector2 pos, float targetRadius, float hue, int integerN) {
        for (int i = 0; i < MaxBubbles; i++) {
            if (!_bubbles[i].Active) {
                _bubbles[i] = new Bubble {
                    Active = true,
                    Pos = pos,
                    Vel = Vector2.Zero,
                    Radius = targetRadius * 0.78f,
                    TargetRadius = Math.Clamp(targetRadius, 1.05f, 3.4f),
                    Hue = hue,
                    Age = 0f,
                    Thickness = 1.0f,
                    BirthFlash = 1.0f,
                    ShockGlow = 0f,
                    IntegerN = integerN,
                };
                return i;
            }
        }
        return -1;
    }

    private int FindOutermostBubbleInDirection(Vector2 dir) {
        int best = -1;
        float bestProj = -float.MaxValue;
        for (int i = 0; i < MaxBubbles; i++) {
            if (!_bubbles[i].Active) {
                continue;
            }
            float p = Vector2.Dot(_bubbles[i].Pos, dir) + _bubbles[i].Radius * 0.5f;
            if (p > bestProj) {
                bestProj = p;
                best = i;
            }
        }
        return best;
    }

    private Vector2 ComputeClusterCentroid() {
        Vector2 sum = Vector2.Zero;
        float wSum = 0f;
        for (int i = 0; i < MaxBubbles; i++) {
            if (!_bubbles[i].Active) {
                continue;
            }
            float w = _bubbles[i].Radius * _bubbles[i].Radius;
            sum += _bubbles[i].Pos * w;
            wSum += w;
        }
        return wSum > 1e-4f ? sum / wSum : Vector2.Zero;
    }

    public bool PopRandomSurface(SoapBubbleSynth? audio, bool silent, bool preferSharedSeptum) {
        if (ActiveCellCount <= 3) {
            return false;
        }

        if (preferSharedSeptum && TryPickRandomSharedSeptum(out int bA, out int bB)) {
            UniteTwoBubblesOnPop(bA, bB, audio, silent);
            return true;
        }

        int bestOuter = -1;
        float bestScore = -1f;
        Vector2 centroid = ComputeClusterCentroid();
        for (int i = 0; i < MaxBubbles; i++) {
            if (!_bubbles[i].Active || _bubbles[i].Age < 0.4f) {
                continue;
            }
            float radial = Vector2.Distance(_bubbles[i].Pos, centroid);
            float score = (0.4f + _bubbles[i].Age * 0.3f) * (0.5f + radial * 0.35f) * (0.6f + NextFloat01());
            if (score > bestScore) {
                bestScore = score;
                bestOuter = i;
            }
        }

        if (bestOuter >= 0) {
            BurstOuterBubble(bestOuter, audio, silent);
            return true;
        }
        return false;
    }

    public void TriggerShowcasePopForCapture() {
        int bestA = -1;
        int bestB = -1;
        float bestScore = -1f;

        for (int i = 0; i < MaxBubbles; i++) {
            if (!_bubbles[i].Active) {
                continue;
            }
            for (int j = i + 1; j < MaxBubbles; j++) {
                if (!_bubbles[j].Active) {
                    continue;
                }
                float d = Vector2.Distance(_bubbles[i].Pos, _bubbles[j].Pos);
                float rSum = _bubbles[i].Radius + _bubbles[j].Radius;
                if (d >= rSum * 0.98f) {
                    continue;
                }
                float minR = MathF.Min(_bubbles[i].Radius, _bubbles[j].Radius);
                float overlap = rSum - d;
                float centerBias = 1.0f / (1.0f + 0.08f * (_bubbles[i].Pos + _bubbles[j].Pos).LengthSquared());
                float score = minR * overlap * centerBias;
                if (score > bestScore) {
                    bestScore = score;
                    bestA = i;
                    bestB = j;
                }
            }
        }

        if (bestA >= 0 && bestB >= 0) {
            UniteTwoBubblesOnPop(bestA, bestB, audio: null, silent: true);
        }
    }

    private bool TryPickRandomSharedSeptum(out int outA, out int outB) {
        outA = -1;
        outB = -1;
        float totalW = 0f;

        for (int i = 0; i < MaxBubbles; i++) {
            if (!_bubbles[i].Active) {
                continue;
            }
            for (int j = i + 1; j < MaxBubbles; j++) {
                if (!_bubbles[j].Active) {
                    continue;
                }
                float d = Vector2.Distance(_bubbles[i].Pos, _bubbles[j].Pos);
                float rSum = _bubbles[i].Radius + _bubbles[j].Radius;
                if (d < rSum * 0.98f) {
                    float w = 0.5f + 0.3f * (_bubbles[i].Age + _bubbles[j].Age);
                    totalW += w;
                    if (NextFloat01() * totalW < w) {
                        outA = i;
                        outB = j;
                    }
                }
            }
        }
        return outA >= 0 && outB >= 0;
    }

    private void UniteTwoBubblesOnPop(int i, int j, SoapBubbleSynth? audio, bool silent) {
        Bubble a = _bubbles[i];
        Bubble b = _bubbles[j];

        Vector2[] scratch = new Vector2[PointsPerRope];
        ComputeSeptumArc(in a, in b, scratch);
        RecordTransientArc(scratch, 0.5f * (a.Hue + b.Hue), isRupture: true, duration: 0.24f);
        SpawnDropletsAlongCurve(scratch, 0.5f * (a.Hue + b.Hue), count: 38);

        float wA = a.Radius * a.Radius;
        float wB = b.Radius * a.Radius > 0f ? b.Radius * b.Radius : 1f;
        float wTotal = wA + wB;
        Vector2 mergedPos = (a.Pos * wA + b.Pos * wB) / MathF.Max(1e-4f, wTotal);
        Vector2 mergedVel = (a.Vel * wA + b.Vel * wB) / MathF.Max(1e-4f, wTotal);
        float mergedR = Math.Clamp(MathF.Sqrt(wTotal), 1.25f, 3.85f);

        Vector2 axis = b.Pos - a.Pos;
        float axisAngle = MathF.Atan2(axis.Y, axis.X);
        float qAmp = 0.33f;
        float qCos = qAmp * MathF.Cos(2f * axisAngle);
        float qSin = qAmp * MathF.Sin(2f * axisAngle);

        float mergedHue = Frac(MathF.Atan2(
            wA * MathF.Sin(a.Hue * MathF.Tau) + wB * MathF.Sin(b.Hue * MathF.Tau),
            wA * MathF.Cos(a.Hue * MathF.Tau) + wB * MathF.Cos(b.Hue * MathF.Tau)) / MathF.Tau);

        _bubbles[i] = new Bubble {
            Active = true,
            Pos = mergedPos,
            Vel = mergedVel,
            Radius = mergedR,
            TargetRadius = Math.Clamp(MathF.Sqrt(a.TargetRadius * a.TargetRadius + b.TargetRadius * b.TargetRadius) * 0.96f, 1.25f, 3.75f),
            Hue = mergedHue,
            Age = 0.2f * MathF.Min(a.Age, b.Age),
            Thickness = 0.92f,
            BirthFlash = 0.65f,
            ShockGlow = 1.0f,
            QuadCos = qCos,
            QuadSin = qSin,
            QuadVelCos = 0f,
            QuadVelSin = 0f,
            IntegerN = a.IntegerN,
        };
        _bubbles[j].Active = false;

        _shockEpicenter = mergedPos;
        _shockEnergy = 1.0f;
        _popCount++;
        ApplyNeighborShockwave(mergedPos, excludeIdx: i, strength: 5.8f);

        if (!silent && audio is not null) {
            float pan = Math.Clamp(mergedPos.X / MathF.Max(4f, _smoothedViewRadius), -0.78f, 0.78f);
            audio.TriggerPop(pan, mergedR * 0.55f);
            int safeN = Math.Clamp(a.IntegerN, 1, PrimeFoamGraph.MaxInteger);
            if (_graph.Integers[safeN].IsPolychromatic) {
                audio.TriggerComposite(_graph.Integers[safeN].Factors, pan, velocity: 0.42f);
            }
        }
    }

    private void BurstOuterBubble(int idx, SoapBubbleSynth? audio, bool silent) {
        Bubble b = _bubbles[idx];
        Vector2 centroid = ComputeClusterCentroid();
        Vector2 outDir = Vector2.Normalize(b.Pos - centroid + new Vector2(0.01f, 0f));
        float baseAngle = MathF.Atan2(outDir.Y, outDir.X);

        Span<Vector2> outerArc = stackalloc Vector2[PointsPerRope];
        for (int k = 0; k < PointsPerRope; k++) {
            float a = baseAngle + ((k / (float)(PointsPerRope - 1)) - 0.5f) * 2.4f;
            outerArc[k] = b.Pos + new Vector2(MathF.Cos(a), MathF.Sin(a)) * b.Radius;
        }

        RecordTransientArc(outerArc, b.Hue, isRupture: true, duration: 0.22f);
        SpawnDropletsAlongCurve(outerArc, b.Hue, count: 42);

        _bubbles[idx].Active = false;
        _shockEpicenter = b.Pos;
        _shockEnergy = 1.0f;
        _popCount++;
        ApplyNeighborShockwave(b.Pos, excludeIdx: -1, strength: -5.2f);

        if (!silent && audio is not null) {
            float pan = Math.Clamp(b.Pos.X / MathF.Max(4f, _smoothedViewRadius), -0.78f, 0.78f);
            audio.TriggerPop(pan, b.Radius * 0.50f);
        }
    }

    private static void ComputeSeptumArc(in Bubble a, in Bubble b, Span<Vector2> spanOut) {
        Vector2 dVec = b.Pos - a.Pos;
        float d = MathF.Max(1e-3f, dVec.Length());
        Vector2 u = dVec / d;
        Vector2 perp = new Vector2(-u.Y, u.X);

        float r1 = a.Radius;
        float r2 = b.Radius;
        float x = Math.Clamp((d * d + r1 * r1 - r2 * r2) / (2f * d), -r1 * 0.95f, r1 * 0.95f);
        float h = MathF.Sqrt(MathF.Max(0.04f, r1 * r1 - x * x));
        Vector2 pTop = a.Pos + u * x + perp * h;
        Vector2 pBot = a.Pos + u * x - perp * h;
        Vector2 pMid = a.Pos + u * (d * r1 / MathF.Max(1e-3f, r1 + r2));
        Vector2 ctrl = 2f * pMid - 0.5f * (pBot + pTop);

        for (int k = 0; k < PointsPerRope; k++) {
            float t = k / (float)(PointsPerRope - 1);
            float om = 1f - t;
            spanOut[k] = om * om * pBot + 2f * om * t * ctrl + t * t * pTop;
        }
    }

    private void ApplyNeighborShockwave(Vector2 center, int excludeIdx, float strength) {
        for (int i = 0; i < MaxBubbles; i++) {
            if (!_bubbles[i].Active || i == excludeIdx) {
                continue;
            }
            Vector2 diff = _bubbles[i].Pos - center;
            float d = diff.Length();
            if (d > 0.05f && d < 8.5f) {
                float falloff = MathF.Exp(-d * 0.28f);
                Vector2 dir = diff / d;
                _bubbles[i].Vel += dir * (strength * falloff);
                _bubbles[i].ShockGlow = MathF.Max(_bubbles[i].ShockGlow, 0.85f * falloff);

                float ang = MathF.Atan2(dir.Y, dir.X);
                _bubbles[i].QuadVelCos += -3.8f * falloff * MathF.Cos(2f * ang);
                _bubbles[i].QuadVelSin += -3.8f * falloff * MathF.Sin(2f * ang);
            }
        }
    }

    private static float ComputePlateauDistance(float r1, float r2) {
        float basePlateau = MathF.Sqrt(MathF.Max(0.1f, r1 * r1 + r2 * r2 - r1 * r2));
        return MathF.Max(basePlateau, 0.70f * (r1 + r2));
    }

    private void StepPhysics(float dt, float inflation, float chainRepulsion) {
        Span<int> activeChains = stackalloc int[_chainCount];
        int activeChainCount = 0;
        for (int c = 0; c < _chainCount; c++) {
            if (_chainActiveDepth[c] > 0) {
                activeChains[activeChainCount++] = c;
            }
        }

        float chainNorm = (4.8f * chainRepulsion) / (1.0f + 0.20f * activeChainCount);
        for (int i = 0; i < activeChainCount; i++) {
            int ci = activeChains[i];
            float ti = _chainAngle[ci];
            float torque = 0f;
            for (int j = 0; j < activeChainCount; j++) {
                if (i == j) {
                    continue;
                }
                float d = WrapAngle(ti - _chainAngle[activeChains[j]]);
                torque += MathF.Sin(d) / (2.0f * (1.0f - MathF.Cos(d)) + 0.035f);
            }
            torque = Math.Clamp(torque * chainNorm, -5.0f, 5.0f);
            _chainOmega[ci] = (_chainOmega[ci] + torque * dt) * MathF.Exp(-dt * 8.5f);
            _chainAngle[ci] = WrapAngle(_chainAngle[ci] + _chainOmega[ci] * dt);

            PrimeChainInfo info = _graph.PrimeChains[ci];
            int depth = _chainActiveDepth[ci];
            float ux = MathF.Cos(_chainAngle[ci]);
            float uy = MathF.Sin(_chainAngle[ci]);
            for (int e = 0; e < depth; e++) {
                int sv = info.VertexIndices[e];
                float r = _graph.SpokeVertices[sv].IdealRadius * 0.62f;
                _spokeX[sv] = ux * r;
                _spokeY[sv] = uy * r;
            }
        }

        float rScale = 0.86f + 0.22f * inflation;
        for (int i = 0; i < MaxBubbles; i++) {
            if (!_bubbles[i].Active) {
                continue;
            }
            float desiredR = _bubbles[i].TargetRadius * rScale;
            _bubbles[i].Radius += (desiredR - _bubbles[i].Radius) * (1f - MathF.Exp(-dt * 7.5f));

            const float kCapillary = 48.0f;
            float qDamp = MathF.Exp(-dt * 2.2f);
            _bubbles[i].QuadVelCos = (_bubbles[i].QuadVelCos - _bubbles[i].QuadCos * kCapillary * dt) * qDamp;
            _bubbles[i].QuadVelSin = (_bubbles[i].QuadVelSin - _bubbles[i].QuadSin * kCapillary * dt) * qDamp;
            _bubbles[i].QuadCos = Math.Clamp(_bubbles[i].QuadCos + _bubbles[i].QuadVelCos * dt, -0.35f, 0.35f);
            _bubbles[i].QuadSin = Math.Clamp(_bubbles[i].QuadSin + _bubbles[i].QuadVelSin * dt, -0.35f, 0.35f);
        }

        Span<Vector2> forces = stackalloc Vector2[MaxBubbles];
        Vector2 centroid = ComputeClusterCentroid();

        for (int i = 0; i < MaxBubbles; i++) {
            if (!_bubbles[i].Active) {
                continue;
            }
            Vector2 toCenter = centroid - _bubbles[i].Pos;
            forces[i] += toCenter * 0.55f - _bubbles[i].Pos * 0.15f;

            for (int j = i + 1; j < MaxBubbles; j++) {
                if (!_bubbles[j].Active) {
                    continue;
                }

                Vector2 diff = _bubbles[i].Pos - _bubbles[j].Pos;
                float d = diff.Length();
                Vector2 dir = d > 1e-4f ? diff / d : new Vector2(1f, 0f);

                float r1 = _bubbles[i].Radius;
                float r2 = _bubbles[j].Radius;
                float dPlateau = ComputePlateauDistance(r1, r2);
                // Strictly < sqrt(3) * dPlateau (~1.21) so diagonal across-septum pairs NEVER pull into a 4-way X-pinch!
                float dTouch = (r1 + r2) * 1.08f;

                if (d < dPlateau) {
                    float overlap = dPlateau - d;
                    float fRep = 145.0f * overlap + 185.0f * (overlap * overlap);
                    forces[i] += dir * fRep;
                    forces[j] -= dir * fRep;
                } else if (d < dTouch) {
                    float t = (d - dPlateau) / MathF.Max(0.08f, dTouch - dPlateau);
                    float fAttr = 14.0f * MathF.Sin(MathF.PI * t);
                    forces[i] -= dir * fAttr;
                    forces[j] += dir * fAttr;
                }
            }
        }

        for (int i = 0; i < MaxBubbles; i++) {
            if (!_bubbles[i].Active) {
                continue;
            }
            float shockDist = Vector2.Distance(_bubbles[i].Pos, _shockEpicenter);
            float localShock = _shockEnergy * MathF.Exp(-shockDist * 0.22f);
            float damp = MathF.Exp(-dt * MathF.Max(1.6f, 6.8f - 5.0f * localShock));

            float invMass = 1.0f / (0.6f + 0.4f * _bubbles[i].Radius * _bubbles[i].Radius);
            Vector2 vel = (_bubbles[i].Vel + forces[i] * invMass * dt) * damp;
            float speed = vel.Length();
            if (speed > 14.0f) {
                vel *= 14.0f / speed;
            }
            _bubbles[i].Vel = vel;
            _bubbles[i].Pos += vel * dt;
        }
    }

    private void EnsurePrimeChainUpTo(int primeIdx, int exponent, int partnerChainHint) {
        PrimeChainInfo chain = _graph.PrimeChains[primeIdx];
        int curDepth = _chainActiveDepth[primeIdx];
        if (curDepth >= exponent) {
            return;
        }
        if (curDepth == 0) {
            _chainAngle[primeIdx] = ChooseBirthAngle(partnerChainHint);
            _chainOmega[primeIdx] = 0f;
        }
        float a = _chainAngle[primeIdx];
        float ux = MathF.Cos(a);
        float uy = MathF.Sin(a);
        for (int e = curDepth + 1; e <= exponent; e++) {
            int sv = chain.VertexIndices[e - 1];
            float r = _graph.SpokeVertices[sv].IdealRadius * 0.62f;
            _spokeX[sv] = ux * r;
            _spokeY[sv] = uy * r;
            _spokeActive[sv] = true;
            _spokeGlow[sv] = 1.0f;
        }
        _chainActiveDepth[primeIdx] = exponent;
    }

    private float ChooseBirthAngle(int partnerChainHint) {
        int activeCount = 0;
        for (int c = 0; c < _chainCount; c++) {
            if (_chainActiveDepth[c] > 0) {
                activeCount++;
            }
        }
        if (activeCount == 0) {
            return 0.22f;
        }
        if (activeCount == 1 && partnerChainHint >= 0) {
            return WrapAngle(_chainAngle[partnerChainHint] + 1.85f);
        }

        bool hasPartner = partnerChainHint >= 0 && _chainActiveDepth[partnerChainHint] > 0;
        float partnerTheta = hasPartner ? _chainAngle[partnerChainHint] : 0f;

        const int candidates = 240;
        float bestTheta = 0f;
        float bestScore = float.MaxValue;
        for (int k = 0; k < candidates; k++) {
            float cand = (k + 0.5f) * (MathF.Tau / candidates) - MathF.PI;
            float score = 0f;
            for (int c = 0; c < _chainCount; c++) {
                if (_chainActiveDepth[c] <= 0) {
                    continue;
                }
                float d = WrapAngle(cand - _chainAngle[c]);
                score += 1.0f / (2f * (1f - MathF.Cos(d)) + 0.008f);
            }
            if (hasPartner) {
                float dp = MathF.Abs(WrapAngle(cand - partnerTheta));
                score += 0.32f * (1f - MathF.Cos(dp - 1.25f));
            }
            if (score < bestScore) {
                bestScore = score;
                bestTheta = cand;
            }
        }
        return bestTheta;
    }

    public bool TryInteractAt(Vector2 worldPt, SoapBubbleSynth? audio) {
        if (ActiveCellCount <= 2) {
            return false;
        }

        int bestA = -1;
        int bestB = -1;
        float bestSeptumD = 1.15f;
        Span<Vector2> arc = stackalloc Vector2[PointsPerRope];

        for (int i = 0; i < MaxBubbles; i++) {
            if (!_bubbles[i].Active) {
                continue;
            }
            for (int j = i + 1; j < MaxBubbles; j++) {
                if (!_bubbles[j].Active) {
                    continue;
                }
                if (Vector2.Distance(_bubbles[i].Pos, _bubbles[j].Pos) >= (_bubbles[i].Radius + _bubbles[j].Radius) * 0.94f) {
                    continue;
                }
                ComputeSeptumArc(in _bubbles[i], in _bubbles[j], arc);
                for (int k = 0; k < PointsPerRope; k++) {
                    float d = Vector2.Distance(arc[k], worldPt);
                    if (d < bestSeptumD) {
                        bestSeptumD = d;
                        bestA = i;
                        bestB = j;
                    }
                }
            }
        }

        if (bestA >= 0 && bestB >= 0) {
            UniteTwoBubblesOnPop(bestA, bestB, audio, silent: false);
            return true;
        }

        int clicked = -1;
        float bestRatio = 1.05f;
        for (int i = 0; i < MaxBubbles; i++) {
            if (!_bubbles[i].Active) {
                continue;
            }
            float ratio = Vector2.Distance(worldPt, _bubbles[i].Pos) / MathF.Max(0.5f, _bubbles[i].Radius);
            if (ratio < bestRatio) {
                bestRatio = ratio;
                clicked = i;
            }
        }

        if (clicked >= 0 && ActiveCellCount > 2) {
            BurstOuterBubble(clicked, audio, silent: false);
            return true;
        }
        return false;
    }

    private void RecordTransientArc(ReadOnlySpan<Vector2> pts, float hue, bool isRupture, float duration) {
        for (int a = 0; a < MaxTransientArcs; a++) {
            if (!_arcs[a].Active) {
                _arcs[a] = new TransientArc {
                    Active = true,
                    IsRuptureUnzip = isRupture,
                    Progress = 0.04f,
                    Duration = duration,
                    Hue = hue,
                    P0 = new Vector3(pts[0].X, pts[0].Y, 0.1f),
                    P1 = new Vector3(pts[1].X, pts[1].Y, 0.2f),
                    P2 = new Vector3(pts[2].X, pts[2].Y, 0.3f),
                    P3 = new Vector3(pts[3].X, pts[3].Y, 0.35f),
                    P4 = new Vector3(pts[4].X, pts[4].Y, 0.4f),
                    P5 = new Vector3(pts[5].X, pts[5].Y, 0.35f),
                    P6 = new Vector3(pts[6].X, pts[6].Y, 0.3f),
                    P7 = new Vector3(pts[7].X, pts[7].Y, 0.2f),
                    P8 = new Vector3(pts[8].X, pts[8].Y, 0.1f),
                };
                return;
            }
        }
    }

    private void SpawnDropletsAlongCurve(ReadOnlySpan<Vector2> poly, float hue, int count) {
        Vector2 chord = poly[PointsPerRope - 1] - poly[0];
        float cLen = MathF.Max(1e-4f, chord.Length());
        Vector2 tang = chord / cLen;
        Vector2 norm = new Vector2(-tang.Y, tang.X);

        for (int i = 0; i < count; i++) {
            float u = (i + 0.5f) / count;
            float fIdx = u * (PointsPerRope - 1);
            int s = Math.Clamp((int)fIdx, 0, PointsPerRope - 2);
            Vector2 pos = Vector2.Lerp(poly[s], poly[s + 1], fIdx - s);

            // Linear (u - 0.5) speed profile spreads droplets evenly along the entire vanished septum (zero clumping!)
            float signedSpan = (u - 0.5f) * 2.0f;
            float retractSpeed = signedSpan * (2.5f + 4.8f * NextFloat01());
            float mistSpeed = (NextFloat01() - 0.5f) * 5.8f;
            Vector2 vel = tang * retractSpeed + norm * mistSpeed;

            ref PopDroplet d = ref _droplets[_dropletCursor];
            _dropletCursor = (_dropletCursor + 1) % MaxDroplets;

            d.Active = true;
            d.X = pos.X + norm.X * ((NextFloat01() - 0.5f) * 0.35f);
            d.Y = pos.Y + norm.Y * ((NextFloat01() - 0.5f) * 0.35f);
            d.Z = 0.35f;
            d.Vx = vel.X;
            d.Vy = vel.Y;
            d.Vz = 0.6f + 1.4f * NextFloat01();
            d.MaxLife = 0.42f + 0.45f * NextFloat01();
            d.Life = d.MaxLife;
            d.Size = 0.95f + 0.95f * NextFloat01();
            d.Hue = Frac(hue + 0.16f * (NextFloat01() - 0.5f));
        }
    }

    private void StepDroplets(float dt) {
        float drag = MathF.Exp(-dt * 3.5f);
        for (int i = 0; i < MaxDroplets; i++) {
            if (!_droplets[i].Active) {
                continue;
            }
            ref PopDroplet d = ref _droplets[i];
            d.Life -= dt;
            if (d.Life <= 0f) {
                d.Active = false;
                continue;
            }
            d.Vx *= drag;
            d.Vy *= drag;
            d.Vz = (d.Vz - 5.2f * dt) * drag;
            d.X += d.Vx * dt;
            d.Y += d.Vy * dt;
            d.Z = MathF.Max(0f, d.Z + d.Vz * dt);
        }
    }

    private void UpdateViewRadius(float dt) {
        float maxExtent = 3.8f;
        for (int i = 0; i < MaxBubbles; i++) {
            if (!_bubbles[i].Active) {
                continue;
            }
            float ext = _bubbles[i].Pos.Length() + _bubbles[i].Radius;
            if (ext > maxExtent) {
                maxExtent = ext;
            }
        }
        float targetR = maxExtent * 1.18f + 0.65f;
        float rate = 1f - MathF.Exp(-dt * 3.0f);
        _smoothedViewRadius += (targetR - _smoothedViewRadius) * rate;
    }

    public void PackGpuBuffers(
        float scaffoldAlpha,
        BubbleGpu[] bubblesOut,
        out int activeBubbles,
        RopePointGpu[] ropePointsOut,
        RopeMetaGpu[] ropeMetaOut,
        out int activeRopes,
        SpokeSegGpu[] spokeSegsOut,
        out int activeSpokeSegs,
        FoamNodeGpu[] nodesOut,
        out int activeNodes,
        DropletGpu[] dropletsOut,
        out int activeDroplets) {
        int bCursor = 0;
        for (int i = 0; i < MaxBubbles; i++) {
            if (!_bubbles[i].Active) {
                continue;
            }
            ref Bubble b = ref _bubbles[i];
            bubblesOut[bCursor++] = new BubbleGpu {
                CenterAndRadius = new Vector4(b.Pos.X, b.Pos.Y, -0.18f * b.Radius, b.Radius),
                OpticsAndWobble = new Vector4(b.Hue, b.Thickness, b.QuadCos, b.QuadSin),
                EnergyAndFlags = new Vector4(b.BirthFlash, b.ShockGlow, 1.0f, 1.0f),
            };
        }
        activeBubbles = bCursor;

        int rCursor = 0;
        for (int a = 0; a < MaxTransientArcs; a++) {
            if (!_arcs[a].Active) {
                continue;
            }
            ref TransientArc arc = ref _arcs[a];
            int outBase = rCursor * PointsPerRope;
            ropePointsOut[outBase + 0].PosAndStretch = new Vector4(arc.P0, 1.0f);
            ropePointsOut[outBase + 1].PosAndStretch = new Vector4(arc.P1, 1.0f);
            ropePointsOut[outBase + 2].PosAndStretch = new Vector4(arc.P2, 1.0f);
            ropePointsOut[outBase + 3].PosAndStretch = new Vector4(arc.P3, 1.0f);
            ropePointsOut[outBase + 4].PosAndStretch = new Vector4(arc.P4, 1.0f);
            ropePointsOut[outBase + 5].PosAndStretch = new Vector4(arc.P5, 1.0f);
            ropePointsOut[outBase + 6].PosAndStretch = new Vector4(arc.P6, 1.0f);
            ropePointsOut[outBase + 7].PosAndStretch = new Vector4(arc.P7, 1.0f);
            ropePointsOut[outBase + 8].PosAndStretch = new Vector4(arc.P8, 1.0f);

            uint flags = 0u;
            float fade = 1.0f - arc.Progress;
            if (arc.IsRuptureUnzip) {
                uint retractByte = (uint)Math.Clamp((int)(arc.Progress * 255f), 1, 254);
                flags = retractByte << 16;
            }

            ropeMetaOut[rCursor++] = new RopeMetaGpu {
                HarmonicHue = arc.Hue,
                BirthGlow = fade,
                Opacity = arc.IsRuptureUnzip ? 1.25f * fade : 0.75f * MathF.Sin(MathF.PI * arc.Progress),
                Flags = flags,
            };
        }
        activeRopes = rCursor;

        int spokeCursor = 0;
        int nodeCursor = 0;
        if (scaffoldAlpha > 0.005f) {
            for (int c = 0; c < _chainCount; c++) {
                int depth = _chainActiveDepth[c];
                if (depth <= 0) {
                    continue;
                }
                PrimeChainInfo chain = _graph.PrimeChains[c];
                float pHue = FracLog2(chain.Prime);

                Vector2 prevPt = Vector2.Zero;
                for (int e = 0; e < depth && spokeCursor < spokeSegsOut.Length; e++) {
                    int sv = chain.VertexIndices[e];
                    Vector2 curPt = SpokePos(sv);
                    spokeSegsOut[spokeCursor++] = new SpokeSegGpu {
                        PosA = new Vector4(prevPt.X, prevPt.Y, 0f, scaffoldAlpha),
                        PosB = new Vector4(curPt.X, curPt.Y, 0f, scaffoldAlpha),
                        Meta = new Vector4(pHue, _spokeGlow[sv] * scaffoldAlpha, e / (float)Math.Max(1, chain.MaxExponent), 1.0f),
                    };
                    prevPt = curPt;
                }
            }

            nodesOut[nodeCursor++] = new FoamNodeGpu {
                PosAndSize = new Vector4(0f, 0f, 0f, 1.15f * scaffoldAlpha),
                Meta = new Vector4(0f, _originGlow * scaffoldAlpha, 0f, 1.0f),
            };
            for (int s = 1; s < _spokeVertCount && nodeCursor < nodesOut.Length; s++) {
                if (!_spokeActive[s]) {
                    continue;
                }
                SpokeVertexInfo info = _graph.SpokeVertices[s];
                nodesOut[nodeCursor++] = new FoamNodeGpu {
                    PosAndSize = new Vector4(_spokeX[s], _spokeY[s], 0f, 0.85f * scaffoldAlpha),
                    Meta = new Vector4(FracLog2(info.Prime), _spokeGlow[s] * scaffoldAlpha, info.Exponent == 1 ? 1f : 2f, 1.0f),
                };
            }
        }
        activeSpokeSegs = spokeCursor;
        activeNodes = nodeCursor;

        int dropCursor = 0;
        for (int i = 0; i < MaxDroplets && dropCursor < dropletsOut.Length; i++) {
            if (!_droplets[i].Active) {
                continue;
            }
            ref PopDroplet d = ref _droplets[i];
            float normLife = Math.Clamp(d.Life / MathF.Max(0.05f, d.MaxLife), 0f, 1f);
            dropletsOut[dropCursor++] = new DropletGpu {
                PosAndSize = new Vector4(d.X, d.Y, d.Z, d.Size),
                Meta = new Vector4(d.Hue, normLife, MathF.Sqrt(d.Vx * d.Vx + d.Vy * d.Vy), 0f),
            };
        }
        activeDroplets = dropCursor;
    }

    private Vector2 SpokePos(int sv) => new Vector2(_spokeX[sv], _spokeY[sv]);

    private float NextFloat01() {
        _rng ^= _rng << 13;
        _rng ^= _rng >> 17;
        _rng ^= _rng << 5;
        return (_rng & 0x00ffffffu) / 16777216.0f;
    }

    private static float FracLog2(int p) {
        double lg2 = Math.Log2(Math.Max(2, p));
        return (float)(lg2 - Math.Floor(lg2));
    }

    private static float Frac(float x) => x - MathF.Floor(x);

    private static float WrapAngle(float a) {
        while (a > MathF.PI) {
            a -= MathF.Tau;
        }
        while (a < -MathF.PI) {
            a += MathF.Tau;
        }
        return a;
    }
}
