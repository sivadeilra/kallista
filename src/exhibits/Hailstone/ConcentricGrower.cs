using System.Numerics;

/// <summary>
/// Live 2-D Concentric Electrostatic Genesis solver for Hailstone:
/// Begins with only the single integer 1 at the origin (0, 0). Successively picks integers
/// k = 2, 3, 4, ... and traces each Collatz path backward from 1 out to k—locating and
/// pulsing existing dots along concentric hop-rings, budding new dots off their parents,
/// and running continuous electrostatic branch repulsion so branches slowly push apart
/// to fill all 360 degrees of space.
/// </summary>
internal sealed class ConcentricGrower {
    private readonly CollatzGraph _graph;
    private readonly int _nodeCount;

    private readonly bool[] _alive;
    private readonly float[] _visibility;
    private readonly float[] _theta;
    private readonly float[] _jointBend;
    private readonly float[] _omega;
    private readonly float[] _torque;
    private readonly float[] _aliveSubtreeCharge;
    private readonly int[] _evenChild;
    private readonly int[] _oddChild;
    private readonly int[] _aliveOrder;
    private readonly List<int>[] _aliveRings;

    private readonly List<int> _currentTrace = new(560);
    private ulong _nextIntegerK = 2UL;
    private int _traceCursor;
    private double _stepAccum;
    private int _maxAliveDepth;
    private float _smoothedMaxDepth = 8f;
    private int _aliveCount;

    public int AliveCount => _aliveCount;
    public float CurrentRingScale => ComputeRingScale(_smoothedMaxDepth);

    public ConcentricGrower(CollatzGraph graph) {
        _graph = graph;
        _nodeCount = graph.Nodes.Length;

        _alive = new bool[_nodeCount];
        _visibility = new float[_nodeCount];
        _theta = new float[_nodeCount];
        _jointBend = new float[_nodeCount];
        _omega = new float[_nodeCount];
        _torque = new float[_nodeCount];
        _aliveSubtreeCharge = new float[_nodeCount];
        _evenChild = new int[_nodeCount];
        _oddChild = new int[_nodeCount];
        _aliveOrder = new int[_nodeCount];
        Array.Fill(_evenChild, -1);
        Array.Fill(_oddChild, -1);

        for (int i = 1; i < _nodeCount; i++) {
            int p = (int)graph.Nodes[i].ParentIdx;
            bool isOdd = (graph.Values[i] & 1UL) != 0UL;
            if (isOdd) {
                _oddChild[p] = i;
            } else {
                _evenChild[p] = i;
            }
        }

        _aliveRings = new List<int>[graph.MaxStoppingTime + 2];
        for (int r = 0; r < _aliveRings.Length; r++) {
            _aliveRings[r] = new List<int>(64);
        }

        Reset();
    }

    public void Reset() {
        Array.Clear(_alive);
        Array.Clear(_visibility);
        Array.Clear(_theta);
        Array.Clear(_jointBend);
        Array.Clear(_omega);
        Array.Clear(_torque);
        Array.Fill(_aliveSubtreeCharge, 1f);

        for (int r = 0; r < _aliveRings.Length; r++) {
            _aliveRings[r].Clear();
        }

        // Begin as only a single value / point: 1 at the origin (0, 0).
        _alive[0] = true;
        _visibility[0] = 1f;
        _theta[0] = 0f;
        _aliveOrder[0] = 0;
        _aliveCount = 1;
        _maxAliveDepth = 0;
        _smoothedMaxDepth = 6f;

        _nextIntegerK = 2UL;
        _currentTrace.Clear();
        _traceCursor = 0;
        _stepAccum = -0.65; // Brief opening stillness on the lone point 1 before k = 2 begins
    }

    public void Step(
        float dt,
        float flowSpeed,
        float[] nodeGlow,
        HailstoneSynth synth,
        Vector4[] outPositions,
        out Vector3 activeDotPos,
        out float activeDotGlow) {
        activeDotPos = Vector3.Zero;
        activeDotGlow = 0f;

        // 1. Advance the backward 1 -> ... -> k integer tracer
        if (_stepAccum < 0.0) {
            _stepAccum += dt;
            nodeGlow[0] = MathF.Max(nodeGlow[0], 0.95f);
            activeDotPos = Vector3.Zero;
            activeDotGlow = 0.85f;
        } else {
            double hopsPerSec = ComputeHopsPerSecond() * flowSpeed;
            _stepAccum += dt * hopsPerSec;
            int maxBudget = 48;
            int processed = 0;

            while (_stepAccum >= 1.0 && processed < maxBudget) {
                _stepAccum -= 1.0;
                processed++;

                if (_traceCursor >= _currentTrace.Count) {
                    if (!BeginNextIntegerTrace()) {
                        break;
                    }
                }

                if (_traceCursor < _currentTrace.Count) {
                    int u = _currentTrace[_traceCursor++];
                    bool created = !_alive[u];
                    if (created) {
                        BirthNode(u);
                    }

                    nodeGlow[u] = created ? 1.35f : MathF.Max(nodeGlow[u], 0.78f);

                    // Articulate gentle Pythagorean-fifth notes on newly created dots (throttled at high speed)
                    if (created && (hopsPerSec <= 26.0 || (u % 5 == 0))) {
                        ulong val = _graph.Values[u];
                        bool isOdd = (val & 1UL) != 0UL;
                        float pan = Math.Clamp(MathF.Cos(_theta[u]) * 0.55f, -0.7f, 0.7f);
                        synth.TriggerStep(val, isOdd, pan);
                    }
                }
            }
        }

        // 2. Smoothly expand the camera ring scale as deeper concentric rings are discovered
        float targetDepth = MathF.Max(6f, _maxAliveDepth);
        float depthLerp = 1f - MathF.Exp(-dt * 2.2f);
        _smoothedMaxDepth += (targetDepth - _smoothedMaxDepth) * depthLerp;

        // 3. Run slow, continuous electrostatic repulsion across concentric rings
        StepElectrostatics(dt);

        // 4. Write current 2-D positions (x, y, 0, visibility) for all nodes
        outPositions[0] = new Vector4(0f, 0f, 0f, 1f);
        float fadeRate = dt * 4.5f;

        for (int d = 1; d <= _maxAliveDepth; d++) {
            var ring = _aliveRings[d];
            float rad = EvalRadius(d, _smoothedMaxDepth);
            for (int j = 0; j < ring.Count; j++) {
                int u = ring[j];
                if (_visibility[u] < 1f) {
                    _visibility[u] = MathF.Min(1f, _visibility[u] + fadeRate);
                }
                float ang = _theta[u];
                float x = rad * MathF.Cos(ang);
                float y = rad * MathF.Sin(ang);
                outPositions[u] = new Vector4(x, y, 0f, _visibility[u]);
            }
        }

        if (_traceCursor > 0 && _traceCursor <= _currentTrace.Count) {
            int headIdx = _currentTrace[_traceCursor - 1];
            Vector4 hp = outPositions[headIdx];
            activeDotPos = new Vector3(hp.X, hp.Y, hp.Z);
            activeDotGlow = _aliveCount < _nodeCount ? 0.95f : 0.0f;
        }
    }

    private double ComputeHopsPerSecond() {
        // Unhurried, crystal-clear dot-by-dot pacing for early k (including k = 2..35 and k = 27's 111-hop voyage!),
        // then smoothly accelerating as thousands of outer tributaries fill the concentric disk.
        if (_nextIntegerK <= 12UL) return 9.0;
        if (_nextIntegerK <= 32UL) return 18.0;
        if (_nextIntegerK <= 120UL) return 45.0;
        if (_nextIntegerK <= 600UL) return 140.0;
        if (_nextIntegerK <= 3000UL) return 340.0;
        return 680.0;
    }

    private bool BeginNextIntegerTrace() {
        _currentTrace.Clear();
        _traceCursor = 0;

        while (_nextIntegerK <= 250_000UL) {
            ulong k = _nextIntegerK++;
            if (!_graph.TryGetNodeIndex(k, out int targetIdx)) {
                continue;
            }
            if (_alive[targetIdx]) {
                continue;
            }

            // Trace from k down to 1, then reverse so we walk outward from 1 -> ... -> k!
            int cur = targetIdx;
            while (true) {
                _currentTrace.Add(cur);
                if (cur == 0) {
                    break;
                }
                cur = (int)_graph.Nodes[cur].ParentIdx;
            }
            _currentTrace.Reverse();
            return true;
        }

        return false;
    }

    private void BirthNode(int u) {
        _alive[u] = true;
        _visibility[u] = 0.14f;
        _aliveOrder[_aliveCount] = u;
        _aliveCount++;

        int p = (int)_graph.Nodes[u].ParentIdx;
        int d = _graph.StepsToOne[u];
        if (d > _maxAliveDepth) {
            _maxAliveDepth = d;
        }
        _aliveRings[d].Add(u);

        // Joint-bend budding: smooth along single stems, crisp opposite kick at bifurcations!
        bool isOdd = (_graph.Values[u] & 1UL) != 0UL;
        int sib = isOdd ? _evenChild[p] : _oddChild[p];
        float bend;
        if (p == 0) {
            bend = 0.12f;
        } else if (sib >= 0 && _alive[sib]) {
            float sign = _jointBend[sib] >= 0f ? -1f : 1f;
            float spiralMax = 0.95f / MathF.Pow(MathF.Max(1.6f, d), 0.78f);
            bend = sign * spiralMax;
            if (MathF.Abs(_jointBend[sib]) < spiralMax * 0.5f) {
                _jointBend[sib] = -sign * spiralMax * 0.75f;
            }
        } else {
            bend = isOdd ? -0.014f : 0.006f;
        }

        _jointBend[u] = bend;
        _theta[u] = WrapTwoPi(_theta[p] + bend);

        int anc = p;
        int hops = 0;
        while (anc > 0 && hops < 48) {
            _aliveSubtreeCharge[anc] += 0.35f;
            anc = (int)_graph.Nodes[anc].ParentIdx;
            hops++;
        }
    }

    private void StepElectrostatics(float dt) {
        if (_maxAliveDepth < 1 || _aliveCount <= 1) {
            return;
        }

        float stepDt = MathF.Min(0.033f, dt);
        for (int i = 0; i < _aliveCount; i++) {
            _torque[_aliveOrder[i]] = 0f;
        }

        // 1. Concentric ring Coulomb repulsion pushing branches apart around all 360 degrees
        for (int d = 2; d <= _maxAliveDepth; d++) {
            var ring = _aliveRings[d];
            int m = ring.Count;
            if (m < 2) {
                continue;
            }
            ring.Sort((a, b) => _theta[a].CompareTo(_theta[b]));

            for (int j = 0; j < m; j++) {
                int u = ring[j];
                int prev = ring[(j - 1 + m) % m];
                int next = ring[(j + 1) % m];

                float gapPrev = WrapPositive(_theta[u] - _theta[prev]);
                float gapNext = WrapPositive(_theta[next] - _theta[u]);

                float fElec = (1f / (gapPrev * gapPrev + 0.08f) - 1f / (gapNext * gapNext + 0.08f)) * 0.24f;
                _torque[u] += Math.Clamp(fElec, -2.5f, 2.5f);
            }
        }

        // 2. Propagate electrostatic torque bottom-up from outer rings onto ancestor bifurcation hinges!
        // (_aliveOrder is strictly parent-before-child because every trace walks 1 -> ... -> k!)
        for (int idx = _aliveCount - 1; idx >= 1; idx--) {
            int u = _aliveOrder[idx];
            int p = (int)_graph.Nodes[u].ParentIdx;
            _torque[p] += _torque[u] * 0.84f;
        }

        // 3. Update joint bend angles bounded by 1/d logarithmic-spiral slope -> silky radial plumes, zero elbows!
        for (int idx = 1; idx < _aliveCount; idx++) {
            int u = _aliveOrder[idx];
            int p = (int)_graph.Nodes[u].ParentIdx;
            int d = _graph.StepsToOne[u];
            int cE = _evenChild[p];
            int cO = _oddChild[p];
            bool isBifurcationChild = (cE >= 0 && _alive[cE]) && (cO >= 0 && _alive[cO]);

            float spiralLimit = 1.05f / MathF.Pow(MathF.Max(1.6f, d), 0.78f);
            float maxBend = isBifurcationChild ? spiralLimit * 1.45f : spiralLimit * 0.45f;
            float springBack = isBifurcationChild ? 0.12f : 0.85f;

            float normalizedTorque = _torque[u] / (1f + 0.30f * _aliveSubtreeCharge[u]);
            float accel = normalizedTorque * (isBifurcationChild ? 1.8f : 0.75f) - _jointBend[u] * springBack;
            float vel = _omega[u] * 0.78f + accel * 0.22f;
            _omega[u] = vel;
            _jointBend[u] = Math.Clamp(_jointBend[u] + vel * stepDt, -maxBend, maxBend);

            _theta[u] = WrapTwoPi(_theta[p] + _jointBend[u]);
        }
    }

    public static float EvalRadius(int stepsFromOne, float refMaxSteps) {
        if (stepsFromOne <= 0) {
            return 0f;
        }
        float maxD = MathF.Max(8f, refMaxSteps);
        float u = stepsFromOne / maxD;
        return 0.80f * MathF.Pow(MathF.Min(1.0f, u), 0.48f);
    }

    private static float ComputeRingScale(float maxDepth) {
        return Math.Clamp(maxDepth * 0.68f, 5.5f, 145f);
    }

    internal static float WrapTwoPi(float a) {
        a %= MathF.Tau;
        return a < 0f ? a + MathF.Tau : a;
    }

    internal static float WrapPositive(float a) {
        a %= MathF.Tau;
        if (a <= 0f) a += MathF.Tau;
        return a;
    }

    internal static float WrapSigned(float a) {
        a = (a + MathF.PI) % MathF.Tau;
        if (a < 0f) a += MathF.Tau;
        return a - MathF.PI;
    }
}
