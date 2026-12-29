using System.Numerics;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential)]
internal struct RopePointGpu {
    public Vector4 PosAndStretch; // xyz = world pos, w = local stretch / film thickness
}

[StructLayout(LayoutKind.Sequential)]
internal struct RopeMetaGpu {
    public float HarmonicHue;
    public float BirthGlow;
    public float Opacity;
    public uint Flags; // bits 0..7: degA, bits 8..15: degB, bit 16: isJunctionLeg, bits 24..31: omega
}

[StructLayout(LayoutKind.Sequential)]
internal struct SpokeSegGpu {
    public Vector4 PosA; // xyz = start pos, w = start width scale
    public Vector4 PosB; // xyz = end pos,   w = end width scale
    public Vector4 Meta; // x = prime hue, y = glow, z = chain depth norm, w = visibility
}

[StructLayout(LayoutKind.Sequential)]
internal struct FoamNodeGpu {
    public Vector4 PosAndSize; // xyz = world pos, w = radius scale
    public Vector4 Meta;       // x = hue, y = glow, z = kind (0=origin, 1=v_p(1), 2=v_p(e>=2), 3=junction), w = visibility
}

/// <summary>
/// Free-space physical solver for SoapBubble:
///   - Prime-power chains (Origin -> v_p(1) -> v_p(2) -> ...) with logarithmic step lengths,
///     radial alignment, and circular Coulomb repulsion across active prime chains.
///   - Zero-rest-length surface-tension soap boundaries (T * d^2x/ds^2 + F_out = 0) connecting
///     terminal prime-power vertices for each polychromatic integer N. Zero rest length makes
///     short-wave buckling impossible, yielding C^infinity-smooth outward soap menisci.
/// </summary>
internal sealed class PrimeFoamSolver {
    public const int PointsPerRope = 17;
    public const int InteriorBeads = PointsPerRope - 2;
    public const int MaxRopes = 2048;
    public const int MaxJunctions = 384;

    private readonly PrimeFoamGraph _graph;
    private FoamTopology _topology = FoamTopology.PlateauJunctions;

    private readonly int _spokeCount;
    private readonly float[] _sx;
    private readonly float[] _sy;
    private readonly float[] _svx;
    private readonly float[] _svy;
    private readonly float[] _sGlow;
    private readonly int[] _sRopeDegree;
    private readonly bool[] _sActive;

    private readonly int _chainCount;
    private readonly int[] _chainActiveDepth;

    private int _junctionCount;
    private readonly float[] _jx = new float[MaxJunctions];
    private readonly float[] _jy = new float[MaxJunctions];
    private readonly float[] _jz = new float[MaxJunctions];
    private readonly float[] _jvx = new float[MaxJunctions];
    private readonly float[] _jvy = new float[MaxJunctions];
    private readonly float[] _jGlow = new float[MaxJunctions];
    private readonly float[] _jHue = new float[MaxJunctions];
    private readonly int[] _jIntegerN = new int[MaxJunctions];
    private readonly int[] _jLegStart = new int[MaxJunctions];
    private readonly int[] _jLegCount = new int[MaxJunctions];

    private int _ropeCount;
    private readonly int[] _rStartVert = new int[MaxRopes];
    private readonly int[] _rEndVert = new int[MaxRopes];
    private readonly int[] _rIntegerN = new int[MaxRopes];
    private readonly int[] _rOmega = new int[MaxRopes];
    private readonly float[] _rHue = new float[MaxRopes];
    private readonly float[] _rGlow = new float[MaxRopes];
    private readonly float[] _rPressureScale = new float[MaxRopes];

    private readonly float[] _bx = new float[MaxRopes * InteriorBeads];
    private readonly float[] _by = new float[MaxRopes * InteriorBeads];
    private readonly float[] _bz = new float[MaxRopes * InteriorBeads];
    private readonly float[] _bvx = new float[MaxRopes * InteriorBeads];
    private readonly float[] _bvy = new float[MaxRopes * InteriorBeads];

    private readonly Dictionary<long, int> _pairLayerCounts = new();

    private int _currentN = 1;
    private int _targetMaxN = 480;
    private double _growthAccum;
    private double _holdTimer;
    private double _rippleTimer;
    private int _rippleSeedCursor;
    private float _smoothedViewRadius = 7.5f;
    private int _polychromaticCount;

    public int CurrentN => _currentN;
    public int ActiveRopeCount => _ropeCount;
    public int ActivePolychromaticCount => _polychromaticCount;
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

    public float SmoothedViewRadius => _smoothedViewRadius;

    public PrimeFoamSolver(PrimeFoamGraph graph) {
        _graph = graph;
        _spokeCount = graph.SpokeVertices.Length;
        _chainCount = graph.PrimeChains.Length;

        _sx = new float[_spokeCount];
        _sy = new float[_spokeCount];
        _svx = new float[_spokeCount];
        _svy = new float[_spokeCount];
        _sGlow = new float[_spokeCount];
        _sRopeDegree = new int[_spokeCount];
        _sActive = new bool[_spokeCount];
        _chainActiveDepth = new int[_chainCount];

        Reset(FoamTopology.PlateauJunctions, targetMaxN: 420);
    }

    public void Reset(FoamTopology topology, int targetMaxN) {
        _topology = topology;
        _targetMaxN = Math.Clamp(targetMaxN, 12, PrimeFoamGraph.MaxInteger);

        Array.Clear(_sx);
        Array.Clear(_sy);
        Array.Clear(_svx);
        Array.Clear(_svy);
        Array.Clear(_sGlow);
        Array.Clear(_sRopeDegree);
        Array.Clear(_sActive);
        Array.Clear(_chainActiveDepth);

        _sActive[0] = true;
        _sGlow[0] = 1.0f;

        _junctionCount = 0;
        _ropeCount = 0;
        _polychromaticCount = 0;
        _pairLayerCounts.Clear();

        _currentN = 1;
        _growthAccum = 0.0;
        _holdTimer = 0.0;
        _rippleTimer = 1.8;
        _smoothedViewRadius = 7.0f;
    }

    public void BuildSettled(FoamTopology topology, int targetN, float inflation, float chainRepulsion) {
        Reset(topology, targetN);
        while (_currentN < _targetMaxN) {
            AdvanceOneInteger(audio: null, silent: true, inflation: inflation);
            if (_currentN <= 48 || (_currentN % 3) == 0) {
                StepPhysics(1f / 90f, inflation, chainRepulsion, domeWeight: 0f);
                StepPhysics(1f / 90f, inflation, chainRepulsion, domeWeight: 0f);
            }
        }
        for (int i = 0; i < 240; i++) {
            StepPhysics(1f / 90f, inflation, chainRepulsion, domeWeight: 0f);
        }
        for (int r = 0; r < _ropeCount; r++) {
            _rGlow[r] = 0.0f;
        }
        for (int s = 1; s < _spokeCount; s++) {
            _sGlow[s] = 0.0f;
        }
        for (int j = 0; j < _junctionCount; j++) {
            _jGlow[j] = 0.0f;
        }
        UpdateViewRadius(1.0f);
    }

    private double ComputeIntegersPerSecond() {
        if (_currentN < 16) {
            return 3.0;
        }
        if (_currentN < 42) {
            return 5.2;
        }
        if (_currentN < 100) {
            return 9.8;
        }
        if (_currentN < 240) {
            return 17.5;
        }
        if (_currentN < 480) {
            return 28.0;
        }
        return 44.0;
    }

    public void Step(
        float dt,
        float growthSpeed,
        float inflation,
        float chainRepulsion,
        float domeWeight,
        bool autoGrow,
        SoapBubbleSynth? audio) {
        float clampedDt = MathF.Min(dt, 0.033f);

        float glowDecay = MathF.Exp(-clampedDt * 1.45f);
        for (int r = 0; r < _ropeCount; r++) {
            _rGlow[r] *= glowDecay;
        }
        for (int s = 1; s < _spokeCount; s++) {
            _sGlow[s] *= glowDecay;
        }
        for (int j = 0; j < _junctionCount; j++) {
            _jGlow[j] *= glowDecay;
        }
        _sGlow[0] = 0.35f + 0.65f * MathF.Max(0f, _sGlow[0] - clampedDt * 0.8f);

        if (autoGrow) {
            if (_currentN < _targetMaxN) {
                double rate = ComputeIntegersPerSecond() * Math.Max(0.15f, growthSpeed);
                _growthAccum += clampedDt * rate;
                int steps = 0;
                int maxBurst = _currentN < 60 ? 2 : 5;
                bool triggeredSoundThisFrame = false;

                while (_growthAccum >= 1.0 && _currentN < _targetMaxN && steps < maxBurst) {
                    _growthAccum -= 1.0;
                    steps++;
                    bool silent = triggeredSoundThisFrame;
                    bool spawned = AdvanceOneInteger(audio, silent, inflation);
                    if (spawned) {
                        triggeredSoundThisFrame = true;
                    }
                }
                if (_growthAccum > 3.0) {
                    _growthAccum = 3.0;
                }
            } else {
                _holdTimer += clampedDt;
                TriggerAmbientHarmonicPulse(clampedDt, audio);
                if (_holdTimer >= 16.0) {
                    Reset(_topology, _targetMaxN);
                }
            }
        } else {
            TriggerAmbientHarmonicPulse(clampedDt, audio);
        }

        const int substeps = 3;
        float subDt = clampedDt / substeps;
        for (int k = 0; k < substeps; k++) {
            StepPhysics(subDt, inflation, chainRepulsion, domeWeight);
        }

        UpdateViewRadius(clampedDt);
    }

    private void TriggerAmbientHarmonicPulse(float dt, SoapBubbleSynth? audio) {
        if (_ropeCount == 0) {
            return;
        }
        _rippleTimer -= dt;
        if (_rippleTimer > 0.0) {
            return;
        }
        _rippleTimer = 2.8;

        int[] showcasePrimes = {
            2,
            3,
            5,
            7,
            11,
            13,
        };
        int chosenPrime = showcasePrimes[_rippleSeedCursor % showcasePrimes.Length];
        _rippleSeedCursor++;

        int chainIdx = -1;
        for (int c = 0; c < _chainCount; c++) {
            if (_graph.PrimeChains[c].Prime == chosenPrime && _chainActiveDepth[c] > 0) {
                chainIdx = c;
                break;
            }
        }
        if (chainIdx >= 0) {
            PluckPrimeChain(chainIdx, audio, velocity: 0.52f);
        }
    }

    private bool AdvanceOneInteger(SoapBubbleSynth? audio, bool silent, float inflation) {
        if (_currentN >= PrimeFoamGraph.MaxInteger) {
            return false;
        }
        _currentN++;
        IntegerEntry entry = _graph.Integers[_currentN];
        if (!entry.IsPolychromatic) {
            return false;
        }

        _polychromaticCount++;
        PrimePowerFactor[] factors = entry.Factors;

        int anchorHintVert = -1;
        for (int i = 0; i < factors.Length; i++) {
            int existingV = _graph.PrimeChains[factors[i].PrimeIndex].VertexIndices[0];
            if (_sActive[existingV]) {
                anchorHintVert = existingV;
                break;
            }
        }

        for (int i = 0; i < factors.Length; i++) {
            EnsureChainUpToExponent(factors[i].PrimeIndex, factors[i].Exponent, anchorHintVert);
            if (anchorHintVert < 0) {
                anchorHintVert = factors[i].SpokeVertexIndex;
            }
            _sGlow[factors[i].SpokeVertexIndex] = 1.0f;
        }
        _sGlow[0] = MathF.Max(_sGlow[0], 0.72f);

        if (factors.Length == 2 || _topology == FoamTopology.PairwiseRopes) {
            if (factors.Length == 2) {
                SpawnRopeBetweenSpokes(
                    factors[0].SpokeVertexIndex,
                    factors[1].SpokeVertexIndex,
                    entry.N,
                    factors.Length,
                    entry.HarmonicHue,
                    inflation);
            } else {
                Span<int> ordered = stackalloc int[factors.Length];
                Span<float> angles = stackalloc int[0].Length == 0 ? stackalloc float[factors.Length] : default;
                for (int i = 0; i < factors.Length; i++) {
                    int sv = factors[i].SpokeVertexIndex;
                    ordered[i] = sv;
                    angles[i] = MathF.Atan2(_sy[sv], _sx[sv]);
                }
                for (int i = 0; i < factors.Length - 1; i++) {
                    for (int j = i + 1; j < factors.Length; j++) {
                        if (angles[j] < angles[i]) {
                            (angles[i], angles[j]) = (angles[j], angles[i]);
                            (ordered[i], ordered[j]) = (ordered[j], ordered[i]);
                        }
                    }
                }
                for (int i = 0; i < factors.Length; i++) {
                    int va = ordered[i];
                    int vb = ordered[(i + 1) % factors.Length];
                    SpawnRopeBetweenSpokes(va, vb, entry.N, factors.Length, entry.HarmonicHue, inflation);
                }
            }
        } else {
            SpawnPlateauCell(entry, inflation);
        }

        if (!silent && audio is not null) {
            float meanX = 0f;
            for (int i = 0; i < factors.Length; i++) {
                meanX += _sx[factors[i].SpokeVertexIndex];
            }
            meanX /= factors.Length;
            float pan = Math.Clamp(meanX / MathF.Max(4f, _smoothedViewRadius), -0.78f, 0.78f);
            float vel = _currentN < 80 ? 0.90f : 0.58f;
            audio.TriggerComposite(factors, pan, vel);
        }

        return true;
    }

    private void EnsureChainUpToExponent(int primeIdx, int exponent, int partnerVertHint) {
        PrimeChainInfo chain = _graph.PrimeChains[primeIdx];
        int currentDepth = _chainActiveDepth[primeIdx];
        if (currentDepth >= exponent) {
            return;
        }

        for (int e = currentDepth + 1; e <= exponent; e++) {
            int vIdx = chain.VertexIndices[e - 1];
            SpokeVertexInfo info = _graph.SpokeVertices[vIdx];

            if (e == 1) {
                float theta = ChooseBirthAngle(partnerVertHint);
                float r = info.RestStepLength;
                _sx[vIdx] = MathF.Cos(theta) * r;
                _sy[vIdx] = MathF.Sin(theta) * r;
            } else {
                int pIdx = info.ParentVertexIndex;
                float px = _sx[pIdx];
                float py = _sy[pIdx];
                float pr = MathF.Sqrt(px * px + py * py);
                float dirX = pr > 1e-4f ? px / pr : 1f;
                float dirY = pr > 1e-4f ? py / pr : 0f;
                _sx[vIdx] = px + dirX * info.RestStepLength;
                _sy[vIdx] = py + dirY * info.RestStepLength;
            }

            _svx[vIdx] = 0f;
            _svy[vIdx] = 0f;
            _sActive[vIdx] = true;
            _sGlow[vIdx] = 1.0f;
        }

        _chainActiveDepth[primeIdx] = exponent;
    }

    private float ChooseBirthAngle(int partnerVertHint) {
        int activeCount = 0;
        for (int c = 0; c < _chainCount; c++) {
            if (_chainActiveDepth[c] > 0) {
                activeCount++;
            }
        }

        if (activeCount == 0) {
            return 0.24f;
        }
        if (activeCount == 1 && partnerVertHint > 0) {
            float pTheta = MathF.Atan2(_sy[partnerVertHint], _sx[partnerVertHint]);
            return WrapAngle(pTheta + 2.25f);
        }

        bool hasPartner = partnerVertHint > 0 && _sActive[partnerVertHint];
        float partnerTheta = hasPartner ? MathF.Atan2(_sy[partnerVertHint], _sx[partnerVertHint]) : 0f;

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
                int v1 = _graph.PrimeChains[c].VertexIndices[0];
                float cTheta = MathF.Atan2(_sy[v1], _sx[v1]);
                float d = WrapAngle(cand - cTheta);
                float chord2 = 2f * (1f - MathF.Cos(d)) + 0.006f;
                score += 1.0f / chord2;
            }

            if (hasPartner) {
                float dp = MathF.Abs(WrapAngle(cand - partnerTheta));
                if (dp > 2.25f) {
                    score += (dp - 2.25f) * 0.45f;
                }
            }

            if (score < bestScore) {
                bestScore = score;
                bestTheta = cand;
            }
        }

        return bestTheta;
    }

    private void SpawnRopeBetweenSpokes(int va, int vb, int integerN, int omega, float hue, float inflation) {
        if (_ropeCount >= MaxRopes || va == vb) {
            return;
        }

        int lo = Math.Min(va, vb);
        int hi = Math.Max(va, vb);
        long pairKey = ((long)lo << 20) | (uint)hi;
        _pairLayerCounts.TryGetValue(pairKey, out int layer);
        _pairLayerCounts[pairKey] = layer + 1;

        float hashStrat = (((integerN * 2654435761u) & 0xffu) / 255.0f - 0.5f) * 0.18f;
        float layerStrat = 0.34f * MathF.Tanh(layer * 0.32f);

        int r = _ropeCount++;
        _rStartVert[r] = va;
        _rEndVert[r] = vb;
        _rIntegerN[r] = integerN;
        _rOmega[r] = omega;
        _rHue[r] = hue;
        _rGlow[r] = 1.0f;
        _rPressureScale[r] = 1.0f + hashStrat + layerStrat;

        _sRopeDegree[va]++;
        _sRopeDegree[vb]++;

        InitializeRopeBeads(r, _sx[va], _sy[va], _sx[vb], _sy[vb], isJunctionLeg: false, inflation: inflation);
    }

    private void SpawnPlateauCell(IntegerEntry entry, float inflation) {
        PrimePowerFactor[] factors = entry.Factors;
        if (_junctionCount >= MaxJunctions || _ropeCount + factors.Length > MaxRopes) {
            return;
        }

        float sinSum = 0f;
        float cosSum = 0f;
        float sumX = 0f;
        float sumY = 0f;
        float sumR = 0f;
        for (int i = 0; i < factors.Length; i++) {
            int sv = factors[i].SpokeVertexIndex;
            float x = _sx[sv];
            float y = _sy[sv];
            float rad = MathF.Max(0.1f, MathF.Sqrt(x * x + y * y));
            sumX += x;
            sumY += y;
            sumR += rad;
            cosSum += x / rad;
            sinSum += y / rad;
        }
        float cx = sumX / factors.Length;
        float cy = sumY / factors.Length;
        float meanR = sumR / factors.Length;
        float cr = MathF.Sqrt(cx * cx + cy * cy);

        float minJr = MathF.Max(2.35f, meanR * 0.78f);
        if (cr < minJr) {
            float dirLen = MathF.Sqrt(cosSum * cosSum + sinSum * sinSum);
            float ux;
            float uy;
            if (dirLen > 0.15f) {
                ux = cosSum / dirLen;
                uy = sinSum / dirLen;
            } else {
                int sv0 = factors[0].SpokeVertexIndex;
                int sv1 = factors[1].SpokeVertexIndex;
                float a0 = MathF.Atan2(_sy[sv0], _sx[sv0]);
                float a1 = MathF.Atan2(_sy[sv1], _sx[sv1]);
                float midA = a0 + 0.5f * WrapAngle(a1 - a0);
                ux = MathF.Cos(midA);
                uy = MathF.Sin(midA);
            }
            cx = ux * minJr;
            cy = uy * minJr;
        }

        int jIdx = _junctionCount++;
        _jx[jIdx] = cx;
        _jy[jIdx] = cy;
        _jz[jIdx] = 0f;
        _jvx[jIdx] = 0f;
        _jvy[jIdx] = 0f;
        _jGlow[jIdx] = 1.0f;
        _jHue[jIdx] = entry.HarmonicHue;
        _jIntegerN[jIdx] = entry.N;
        _jLegStart[jIdx] = _ropeCount;
        _jLegCount[jIdx] = factors.Length;

        int encodedEnd = -(jIdx + 1);
        for (int i = 0; i < factors.Length; i++) {
            int sv = factors[i].SpokeVertexIndex;
            int r = _ropeCount++;
            _rStartVert[r] = sv;
            _rEndVert[r] = encodedEnd;
            _rIntegerN[r] = entry.N;
            _rOmega[r] = factors.Length;
            _rHue[r] = entry.HarmonicHue;
            _rGlow[r] = 1.0f;
            _rPressureScale[r] = 0.62f;

            _sRopeDegree[sv]++;
            InitializeRopeBeads(r, _sx[sv], _sy[sv], cx, cy, isJunctionLeg: true, inflation: inflation);
        }
    }

    private void InitializeRopeBeads(int r, float ax, float ay, float bx, float by, bool isJunctionLeg, float inflation) {
        float ra = MathF.Sqrt(ax * ax + ay * ay);
        float rb = MathF.Sqrt(bx * bx + by * by);
        float ta = MathF.Atan2(ay, ax);
        float tb = MathF.Atan2(by, bx);
        float dTheta = WrapAngle(tb - ta);

        float chord = MathF.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
        float meanR = 0.5f * (ra + rb);
        float archLift = (isJunctionLeg ? 0.14f : 0.34f) * (0.65f + 0.65f * inflation) * _rPressureScale[r] * MathF.Min(chord, meanR * 1.4f);

        int baseIdx = r * InteriorBeads;
        for (int i = 1; i <= InteriorBeads; i++) {
            float u = i / (float)(PointsPerRope - 1);
            float arch = MathF.Sin(MathF.PI * u);

            float theta = ta + u * dTheta;
            float rad = MathF.Max(2.15f, (1f - u) * ra + u * rb + archLift * arch);
            float polarX = MathF.Cos(theta) * rad;
            float polarY = MathF.Sin(theta) * rad;

            float linX = (1f - u) * ax + u * bx;
            float linY = (1f - u) * ay + u * by;
            float dx = bx - ax;
            float dy = by - ay;
            float cLen = MathF.Max(1e-4f, chord);
            float nx = -dy / cLen;
            float ny = dx / cLen;
            if (nx * linX + ny * linY < 0f) {
                nx = -nx;
                ny = -ny;
            }
            linX += nx * archLift * arch;
            linY += ny * archLift * arch;

            float wideBlend = Math.Clamp((MathF.Abs(dTheta) - 0.85f) / 1.25f, 0f, 1f);
            int idx = baseIdx + (i - 1);
            _bx[idx] = linX + (polarX - linX) * wideBlend;
            _by[idx] = linY + (polarY - linY) * wideBlend;
            _bz[idx] = 0f;
            _bvx[idx] = 0f;
            _bvy[idx] = 0f;
        }
    }

    private void StepPhysics(float dt, float inflation, float chainRepulsion, float domeWeight) {
        Span<int> activeChains = stackalloc int[_chainCount];
        Span<float> chainAngles = stackalloc float[_chainCount];
        Span<float> chainCharges = stackalloc float[_chainCount];
        int activeChainCount = 0;

        for (int c = 0; c < _chainCount; c++) {
            int depth = _chainActiveDepth[c];
            if (depth <= 0) {
                continue;
            }
            int[] verts = _graph.PrimeChains[c].VertexIndices;
            float sumUx = 0f;
            float sumUy = 0f;
            for (int e = 0; e < depth; e++) {
                int v = verts[e];
                float rx = _sx[v];
                float ry = _sy[v];
                float rad = MathF.Sqrt(rx * rx + ry * ry);
                if (rad > 1e-4f) {
                    float w = e == 0 ? 1.6f : 0.75f;
                    sumUx += (rx / rad) * w;
                    sumUy += (ry / rad) * w;
                }
            }
            activeChains[activeChainCount] = c;
            chainAngles[activeChainCount] = MathF.Atan2(sumUy, sumUx);
            chainCharges[activeChainCount] = 1.0f + 0.06f * (depth - 1);
            activeChainCount++;
        }

        float chainNorm = (6.4f * chainRepulsion) / (1.0f + 0.18f * activeChainCount);
        for (int i = 0; i < activeChainCount; i++) {
            float ti = chainAngles[i];
            float qi = chainCharges[i];
            float torque = 0f;

            for (int j = 0; j < activeChainCount; j++) {
                if (i == j) {
                    continue;
                }
                float d = WrapAngle(ti - chainAngles[j]);
                float denom = 2.0f * (1.0f - MathF.Cos(d)) + 0.03f;
                torque += (qi * chainCharges[j] * MathF.Sin(d)) / denom;
            }

            torque = Math.Clamp(torque * chainNorm, -15.0f, 15.0f);
            int c = activeChains[i];
            int depth = _chainActiveDepth[c];
            int[] verts = _graph.PrimeChains[c].VertexIndices;

            for (int e = 0; e < depth; e++) {
                int v = verts[e];
                float rx = _sx[v];
                float ry = _sy[v];
                float rad = MathF.Max(0.5f, MathF.Sqrt(rx * rx + ry * ry));
                float tx = -ry / rad;
                float ty = rx / rad;
                float rScale = 0.65f + 0.35f * (rad / 3.8f);
                _svx[v] += tx * torque * rScale * dt;
                _svy[v] += ty * torque * rScale * dt;
            }
        }

        for (int c = 0; c < activeChainCount; c++) {
            int chainIdx = activeChains[c];
            int depth = _chainActiveDepth[chainIdx];
            int[] verts = _graph.PrimeChains[chainIdx].VertexIndices;

            int vFirst = verts[0];
            float baseR = MathF.Max(1e-4f, MathF.Sqrt(_sx[vFirst] * _sx[vFirst] + _sy[vFirst] * _sy[vFirst]));
            float rayX = _sx[vFirst] / baseR;
            float rayY = _sy[vFirst] / baseR;

            for (int e = 0; e < depth; e++) {
                int v = verts[e];
                SpokeVertexInfo info = _graph.SpokeVertices[v];
                int p = info.ParentVertexIndex;

                float dx = _sx[v] - _sx[p];
                float dy = _sy[v] - _sy[p];
                float dist = MathF.Max(1e-4f, MathF.Sqrt(dx * dx + dy * dy));
                float stretch = dist - info.RestStepLength;
                float fx = (dx / dist) * (stretch * 32.0f);
                float fy = (dy / dist) * (stretch * 32.0f);

                _svx[v] -= fx * dt;
                _svy[v] -= fy * dt;
                if (p > 0) {
                    _svx[p] += fx * 0.4f * dt;
                    _svy[p] += fy * 0.4f * dt;
                }

                float targetX = rayX * info.IdealRadius;
                float targetY = rayY * info.IdealRadius;
                float alignK = e == 0 ? 11.0f : 18.0f;
                _svx[v] += (targetX - _sx[v]) * alignK * dt;
                _svy[v] += (targetY - _sy[v]) * alignK * dt;
            }
        }

        for (int j = 0; j < _junctionCount; j++) {
            float jx = _jx[j];
            float jy = _jy[j];
            float jr2 = jx * jx + jy * jy;
            float jr = MathF.Max(0.15f, MathF.Sqrt(jr2));

            float corePush = 46.0f / MathF.Pow(jr2 + 2.4f, 1.8f);
            float breezePush = (3.0f + 4.2f * inflation) / (1.0f + 0.10f * jr);
            float fx = jx * corePush + (jx / jr) * breezePush;
            float fy = jy * corePush + (jy / jr) * breezePush;

            int legStart = _jLegStart[j];
            int legCount = _jLegCount[j];
            for (int l = 0; l < legCount; l++) {
                int r = legStart + l;
                int lastBead = r * InteriorBeads + (InteriorBeads - 1);
                float dx = _bx[lastBead] - jx;
                float dy = _by[lastBead] - jy;
                float dist = MathF.Max(1e-4f, MathF.Sqrt(dx * dx + dy * dy));

                float fPull = 7.2f + 16.0f * dist;
                fx += (dx / dist) * fPull;
                fy += (dy / dist) * fPull;
            }

            float jDamp = MathF.Exp(-dt * 9.5f);
            _jvx[j] = (_jvx[j] + fx * dt) * jDamp;
            _jvy[j] = (_jvy[j] + fy * dt) * jDamp;
            _jx[j] += _jvx[j] * dt;
            _jy[j] += _jvy[j] * dt;
        }

        const float kTension = 165.0f;
        const float kBendingSmooth = 14.0f;
        float ropeDamp = MathF.Exp(-dt * 11.5f);
        float breezeScale = 3.4f + 5.6f * inflation;
        float laplaceBase = 18.0f + 26.0f * inflation;

        for (int r = 0; r < _ropeCount; r++) {
            int svA = _rStartVert[r];
            float ax = _sx[svA];
            float ay = _sy[svA];

            int endCode = _rEndVert[r];
            float bx = endCode >= 0 ? _sx[endCode] : _jx[-endCode - 1];
            float by = endCode >= 0 ? _sy[endCode] : _jy[-endCode - 1];

            int baseIdx = r * InteriorBeads;
            float pScale = _rPressureScale[r];
            float laplaceP = laplaceBase * pScale;

            // Measure current arc length vs anchor chord for Gibbs-Marangoni surfactant stiffening
            // so no bubble can ever blow out past a lush hemisphere!
            float chordDx = bx - ax;
            float chordDy = by - ay;
            float chordLen = MathF.Max(0.6f, MathF.Sqrt(chordDx * chordDx + chordDy * chordDy));
            float arcLen = 0f;
            float walkX = ax;
            float walkY = ay;
            for (int i = 0; i < InteriorBeads; i++) {
                float nx = _bx[baseIdx + i];
                float ny = _by[baseIdx + i];
                float sdx = nx - walkX;
                float sdy = ny - walkY;
                arcLen += MathF.Sqrt(sdx * sdx + sdy * sdy);
                walkX = nx;
                walkY = ny;
            }
            arcLen += MathF.Sqrt((bx - walkX) * (bx - walkX) + (by - walkY) * (by - walkY));
            float stretchOverChord = MathF.Max(0f, (arcLen / chordLen) - 1.08f);
            float kRopeTension = kTension * (1.0f + 2.4f * stretchOverChord * stretchOverChord);

            float firstDx = _bx[baseIdx] - ax;
            float firstDy = _by[baseIdx] - ay;
            float firstDist = MathF.Max(1e-4f, MathF.Sqrt(firstDx * firstDx + firstDy * firstDy));
            float invMassA = 1.0f / (22.0f + 5.5f * _sRopeDegree[svA]);
            _svx[svA] += (firstDx / firstDist) * 9.0f * invMassA * dt;
            _svy[svA] += (firstDy / firstDist) * 9.0f * invMassA * dt;

            if (endCode >= 0) {
                int lastIdx = baseIdx + InteriorBeads - 1;
                float lastDx = _bx[lastIdx] - bx;
                float lastDy = _by[lastIdx] - by;
                float lastDist = MathF.Max(1e-4f, MathF.Sqrt(lastDx * lastDx + lastDy * lastDy));
                float invMassB = 1.0f / (22.0f + 5.5f * _sRopeDegree[endCode]);
                _svx[endCode] += (lastDx / lastDist) * 9.0f * invMassB * dt;
                _svy[endCode] += (lastDy / lastDist) * 9.0f * invMassB * dt;
            }

            for (int i = 0; i < InteriorBeads; i++) {
                int idx = baseIdx + i;
                float px = _bx[idx];
                float py = _by[idx];

                float prevX = i == 0 ? ax : _bx[idx - 1];
                float prevY = i == 0 ? ay : _by[idx - 1];
                float nextX = i == InteriorBeads - 1 ? bx : _bx[idx + 1];
                float nextY = i == InteriorBeads - 1 ? by : _by[idx + 1];

                float lapX = prevX - 2.0f * px + nextX;
                float lapY = prevY - 2.0f * py + nextY;
                float fx = lapX * kRopeTension;
                float fy = lapY * kRopeTension;

                if (i >= 1 && i <= InteriorBeads - 2) {
                    float ppX = i == 1 ? ax : _bx[idx - 2];
                    float ppY = i == 1 ? ay : _by[idx - 2];
                    float nnX = i == InteriorBeads - 2 ? bx : _bx[idx + 2];
                    float nnY = i == InteriorBeads - 2 ? by : _by[idx + 2];
                    float biharmX = -ppX + 4.0f * prevX - 6.0f * px + 4.0f * nextX - nnX;
                    float biharmY = -ppY + 4.0f * prevY - 6.0f * py + 4.0f * nextY - nnY;
                    fx += biharmX * kBendingSmooth;
                    fy += biharmY * kBendingSmooth;
                }

                float r2 = px * px + py * py;
                float coreRep = (58.0f + 24.0f * inflation) / MathF.Pow(r2 + 2.55f, 1.85f);
                float farBreeze = (breezeScale * pScale) / MathF.Pow(r2 + 9.0f, 0.58f);
                fx += px * (coreRep + farBreeze);
                fy += py * (coreRep + farBreeze);

                float tx = nextX - prevX;
                float ty = nextY - prevY;
                float twoDs = MathF.Sqrt(tx * tx + ty * ty);
                if (twoDs > 1e-5f) {
                    float nx = -ty / twoDs;
                    float ny = tx / twoDs;
                    if (nx * px + ny * py < 0f) {
                        nx = -nx;
                        ny = -ny;
                    }
                    float ds = 0.5f * twoDs;
                    fx += nx * (laplaceP * ds);
                    fy += ny * (laplaceP * ds);
                }

                float prevVx = i == 0 ? 0f : _bvx[idx - 1];
                float prevVy = i == 0 ? 0f : _bvy[idx - 1];
                float nextVx = i == InteriorBeads - 1 ? 0f : _bvx[idx + 1];
                float nextVy = i == InteriorBeads - 1 ? 0f : _bvy[idx + 1];
                fx += (0.5f * (prevVx + nextVx) - _bvx[idx]) * 18.0f;
                fy += (0.5f * (prevVy + nextVy) - _bvy[idx]) * 18.0f;

                _bvx[idx] = (_bvx[idx] + fx * dt) * ropeDamp;
                _bvy[idx] = (_bvy[idx] + fy * dt) * ropeDamp;
                _bx[idx] = px + _bvx[idx] * dt;
                _by[idx] = py + _bvy[idx] * dt;
            }
        }

        float spokeDamp = MathF.Exp(-dt * 8.0f);
        for (int s = 1; s < _spokeCount; s++) {
            if (!_sActive[s]) {
                continue;
            }
            _svx[s] *= spokeDamp;
            _svy[s] *= spokeDamp;
            _sx[s] += _svx[s] * dt;
            _sy[s] += _svy[s] * dt;
        }
        _sx[0] = 0f;
        _sy[0] = 0f;

        for (int c = 0; c < activeChainCount; c++) {
            int chainIdx = activeChains[c];
            int depth = _chainActiveDepth[chainIdx];
            int[] verts = _graph.PrimeChains[chainIdx].VertexIndices;
            for (int e = 0; e < depth; e++) {
                int v = verts[e];
                SpokeVertexInfo info = _graph.SpokeVertices[v];
                int p = info.ParentVertexIndex;
                float dx = _sx[v] - _sx[p];
                float dy = _sy[v] - _sy[p];
                float dist = MathF.Max(1e-4f, MathF.Sqrt(dx * dx + dy * dy));
                float err = dist - info.RestStepLength;
                if (p == 0) {
                    _sx[v] -= (dx / dist) * (err * 0.78f);
                    _sy[v] -= (dy / dist) * (err * 0.78f);
                } else {
                    _sx[v] -= (dx / dist) * (err * 0.58f);
                    _sy[v] -= (dy / dist) * (err * 0.58f);
                    _sx[p] += (dx / dist) * (err * 0.22f);
                    _sy[p] += (dy / dist) * (err * 0.22f);
                }
            }
        }

        if (domeWeight > 0.001f) {
            for (int j = 0; j < _junctionCount; j++) {
                int legStart = _jLegStart[j];
                int legCount = _jLegCount[j];
                float meanChord = 0f;
                for (int l = 0; l < legCount; l++) {
                    int r = legStart + l;
                    int sv = _rStartVert[r];
                    float dx = _jx[j] - _sx[sv];
                    float dy = _jy[j] - _sy[sv];
                    meanChord += MathF.Sqrt(dx * dx + dy * dy);
                }
                meanChord /= Math.Max(1, legCount);
                _jz[j] = domeWeight * MathF.Min(5.2f, 0.52f * meanChord);
            }

            for (int r = 0; r < _ropeCount; r++) {
                int svA = _rStartVert[r];
                int endCode = _rEndVert[r];
                float ax = _sx[svA];
                float ay = _sy[svA];
                float bx = endCode >= 0 ? _sx[endCode] : _jx[-endCode - 1];
                float by = endCode >= 0 ? _sy[endCode] : _jy[-endCode - 1];
                float endZ = endCode < 0 ? _jz[-endCode - 1] : 0f;

                float chord = MathF.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
                float domeApex = domeWeight * MathF.Min(5.8f, (endCode < 0 ? 0.18f : 0.42f) * chord * _rPressureScale[r]);
                int baseIdx = r * InteriorBeads;

                for (int i = 0; i < InteriorBeads; i++) {
                    float u = (i + 1) / (float)(PointsPerRope - 1);
                    _bz[baseIdx + i] = u * endZ + domeApex * MathF.Sin(MathF.PI * u);
                }
            }
        } else {
            for (int j = 0; j < _junctionCount; j++) {
                _jz[j] = 0f;
            }
            Array.Clear(_bz, 0, _ropeCount * InteriorBeads);
        }
    }

    private void UpdateViewRadius(float dt) {
        float maxR2 = 28.0f;
        for (int s = 1; s < _spokeCount; s++) {
            if (!_sActive[s]) {
                continue;
            }
            float r2 = _sx[s] * _sx[s] + _sy[s] * _sy[s];
            if (r2 > maxR2) {
                maxR2 = r2;
            }
        }
        int totalBeads = _ropeCount * InteriorBeads;
        for (int b = 0; b < totalBeads; b += 2) {
            float r2 = _bx[b] * _bx[b] + _by[b] * _by[b] + _bz[b] * _bz[b] * 0.45f;
            if (r2 > maxR2) {
                maxR2 = r2;
            }
        }
        float targetR = MathF.Sqrt(maxR2) * 1.15f + 1.25f;
        float rate = 1f - MathF.Exp(-dt * 3.2f);
        _smoothedViewRadius += (targetR - _smoothedViewRadius) * rate;
    }

    public bool TryPluckNearest(Vector2 worldPt, SoapBubbleSynth? audio) {
        int bestSpoke = -1;
        float bestDist2 = 1.6f * 1.6f;

        for (int s = 1; s < _spokeCount; s++) {
            if (!_sActive[s]) {
                continue;
            }
            float dx = _sx[s] - worldPt.X;
            float dy = _sy[s] - worldPt.Y;
            float d2 = dx * dx + dy * dy;
            if (d2 < bestDist2) {
                bestDist2 = d2;
                bestSpoke = s;
            }
        }

        if (bestSpoke > 0) {
            int primeIdx = _graph.SpokeVertices[bestSpoke].PrimeIndex;
            if (primeIdx >= 0) {
                PluckPrimeChain(primeIdx, audio, velocity: 0.95f);
                return true;
            }
        }

        int bestRope = -1;
        float bestRopeD2 = 1.35f * 1.35f;
        for (int r = 0; r < _ropeCount; r++) {
            int baseIdx = r * InteriorBeads;
            for (int i = 1; i < InteriorBeads; i += 2) {
                int idx = baseIdx + i;
                float dx = _bx[idx] - worldPt.X;
                float dy = _by[idx] - worldPt.Y;
                float d2 = dx * dx + dy * dy;
                if (d2 < bestRopeD2) {
                    bestRopeD2 = d2;
                    bestRope = r;
                }
            }
        }

        if (bestRope >= 0) {
            int n = _rIntegerN[bestRope];
            IntegerEntry entry = _graph.Integers[n];
            for (int r = 0; r < _ropeCount; r++) {
                if (_rIntegerN[r] == n) {
                    _rGlow[r] = 1.35f;
                    int baseIdx = r * InteriorBeads;
                    for (int i = 0; i < InteriorBeads; i++) {
                        int idx = baseIdx + i;
                        float rad = MathF.Max(0.25f, MathF.Sqrt(_bx[idx] * _bx[idx] + _by[idx] * _by[idx]));
                        float bow = MathF.Sin(MathF.PI * ((i + 1) / (float)(PointsPerRope - 1)));
                        _bvx[idx] += (_bx[idx] / rad) * 4.2f * bow;
                        _bvy[idx] += (_by[idx] / rad) * 4.2f * bow;
                    }
                }
            }
            for (int f = 0; f < entry.Factors.Length; f++) {
                _sGlow[entry.Factors[f].SpokeVertexIndex] = 1.25f;
            }
            if (audio is not null) {
                float pan = Math.Clamp(worldPt.X / MathF.Max(4f, _smoothedViewRadius), -0.78f, 0.78f);
                audio.TriggerComposite(entry.Factors, pan, 1.0f);
            }
            return true;
        }

        return false;
    }

    public void PluckPrimeChain(int primeIdx, SoapBubbleSynth? audio, float velocity) {
        PrimeChainInfo chain = _graph.PrimeChains[primeIdx];
        int depth = _chainActiveDepth[primeIdx];
        if (depth <= 0) {
            return;
        }

        for (int e = 0; e < depth; e++) {
            _sGlow[chain.VertexIndices[e]] = 1.25f;
        }

        HashSet<int> chainVertSet = new();
        for (int e = 0; e < depth; e++) {
            chainVertSet.Add(chain.VertexIndices[e]);
        }

        int sampleN = -1;
        for (int r = 0; r < _ropeCount; r++) {
            bool touches = chainVertSet.Contains(_rStartVert[r]) ||
                           (_rEndVert[r] >= 0 && chainVertSet.Contains(_rEndVert[r]));
            if (!touches && _rEndVert[r] < 0) {
                int n = _rIntegerN[r];
                PrimePowerFactor[] fs = _graph.Integers[n].Factors;
                for (int k = 0; k < fs.Length; k++) {
                    if (fs[k].PrimeIndex == primeIdx) {
                        touches = true;
                        break;
                    }
                }
            }

            if (touches) {
                _rGlow[r] = MathF.Max(_rGlow[r], 0.90f);
                sampleN = _rIntegerN[r];
                int baseIdx = r * InteriorBeads;
                for (int i = 0; i < InteriorBeads; i++) {
                    int idx = baseIdx + i;
                    float rad = MathF.Max(0.25f, MathF.Sqrt(_bx[idx] * _bx[idx] + _by[idx] * _by[idx]));
                    float bow = MathF.Sin(MathF.PI * ((i + 1) / (float)(PointsPerRope - 1)));
                    _bvx[idx] += (_bx[idx] / rad) * (2.0f * velocity * bow);
                    _bvy[idx] += (_by[idx] / rad) * (2.0f * velocity * bow);
                }
            }
        }

        if (audio is not null && sampleN > 1) {
            int v0 = chain.VertexIndices[0];
            float pan = Math.Clamp(_sx[v0] / MathF.Max(4f, _smoothedViewRadius), -0.78f, 0.78f);
            audio.TriggerComposite(_graph.Integers[sampleN].Factors, pan, velocity);
        }
    }

    public void PackGpuBuffers(
        RopePointGpu[] ropePointsOut,
        RopeMetaGpu[] ropeMetaOut,
        SpokeSegGpu[] spokeSegsOut,
        out int activeSpokeSegs,
        FoamNodeGpu[] nodesOut,
        out int activeNodes) {
        float densityGain = 1.0f / MathF.Pow(MathF.Max(1f, _ropeCount / 26.0f), 0.44f);

        for (int r = 0; r < _ropeCount; r++) {
            int svA = _rStartVert[r];
            Vector3 posA = new Vector3(_sx[svA], _sy[svA], 0f);
            int degA = Math.Clamp(_sRopeDegree[svA], 1, 255);

            int endCode = _rEndVert[r];
            Vector3 posB;
            int degB;
            bool isJunctionLeg = endCode < 0;
            if (!isJunctionLeg) {
                posB = new Vector3(_sx[endCode], _sy[endCode], 0f);
                degB = Math.Clamp(_sRopeDegree[endCode], 1, 255);
            } else {
                int jIdx = -endCode - 1;
                posB = new Vector3(_jx[jIdx], _jy[jIdx], _jz[jIdx]);
                degB = Math.Clamp(_jLegCount[jIdx], 1, 255);
            }

            float chordLen = MathF.Max(0.25f, Vector3.Distance(posA, posB));
            float refSeg = chordLen / (PointsPerRope - 1);

            int outBase = r * PointsPerRope;
            int beadBase = r * InteriorBeads;

            ropePointsOut[outBase].PosAndStretch = new Vector4(posA, 1.0f);
            for (int i = 0; i < InteriorBeads; i++) {
                int bIdx = beadBase + i;
                Vector3 cur = new Vector3(_bx[bIdx], _by[bIdx], _bz[bIdx]);
                Vector3 prev = i == 0 ? posA : new Vector3(_bx[bIdx - 1], _by[bIdx - 1], _bz[bIdx - 1]);
                float stretch = Vector3.Distance(cur, prev) / refSeg;
                ropePointsOut[outBase + 1 + i].PosAndStretch = new Vector4(cur, Math.Clamp(stretch, 0.6f, 1.8f));
            }
            ropePointsOut[outBase + PointsPerRope - 1].PosAndStretch = new Vector4(posB, 1.0f);

            int omega = _rOmega[r];
            uint flags =
                (uint)degA |
                ((uint)degB << 8) |
                (isJunctionLeg ? (1u << 16) : 0u) |
                ((uint)omega << 24);

            ropeMetaOut[r] = new RopeMetaGpu {
                HarmonicHue = _rHue[r],
                BirthGlow = _rGlow[r],
                Opacity = densityGain * (omega >= 3 ? 1.12f : 1.0f),
                Flags = flags,
            };
        }

        int segCursor = 0;
        for (int c = 0; c < _chainCount; c++) {
            int depth = _chainActiveDepth[c];
            if (depth <= 0) {
                continue;
            }
            PrimeChainInfo chain = _graph.PrimeChains[c];
            double lg2 = Math.Log2(chain.Prime);
            float primeHue = (float)(lg2 - Math.Floor(lg2));

            for (int e = 0; e < depth; e++) {
                int v = chain.VertexIndices[e];
                int p = _graph.SpokeVertices[v].ParentVertexIndex;

                Vector3 pa = new Vector3(_sx[p], _sy[p], 0f);
                Vector3 pb = new Vector3(_sx[v], _sy[v], 0f);

                float wA = p == 0 ? 1.45f : 1.25f;
                float wB = e == 0 ? 1.25f : 1.08f;
                float glow = MathF.Max(_sGlow[v], p > 0 ? _sGlow[p] * 0.5f : 0f);

                spokeSegsOut[segCursor++] = new SpokeSegGpu {
                    PosA = new Vector4(pa, wA),
                    PosB = new Vector4(pb, wB),
                    Meta = new Vector4(primeHue, glow, e / (float)Math.Max(1, chain.MaxExponent), 1.0f),
                };
            }
        }
        activeSpokeSegs = segCursor;

        int nodeCursor = 0;
        nodesOut[nodeCursor++] = new FoamNodeGpu {
            PosAndSize = new Vector4(0f, 0f, 0f, 1.85f),
            Meta = new Vector4(0.0f, _sGlow[0], 0.0f, 1.0f),
        };

        for (int s = 1; s < _spokeCount; s++) {
            if (!_sActive[s]) {
                continue;
            }
            SpokeVertexInfo info = _graph.SpokeVertices[s];
            double lg2 = Math.Log2(Math.Max(2, info.Prime));
            float hue = (float)(lg2 - Math.Floor(lg2));
            float kind = info.Exponent == 1 ? 1.0f : 2.0f;
            float size = info.Exponent == 1
                ? 1.18f + 0.14f * MathF.Log(1f + _sRopeDegree[s])
                : 0.98f + 0.10f * MathF.Log(1f + _sRopeDegree[s]);

            nodesOut[nodeCursor++] = new FoamNodeGpu {
                PosAndSize = new Vector4(_sx[s], _sy[s], 0f, size),
                Meta = new Vector4(hue, _sGlow[s], kind, 1.0f),
            };
        }

        for (int j = 0; j < _junctionCount; j++) {
            nodesOut[nodeCursor++] = new FoamNodeGpu {
                PosAndSize = new Vector4(_jx[j], _jy[j], _jz[j], 0.78f),
                Meta = new Vector4(_jHue[j], _jGlow[j], 3.0f, 1.0f),
            };
        }
        activeNodes = nodeCursor;
    }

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
