using System.Numerics;

/// <summary>
/// Free-space 2-D Electrostatic Springs-and-Masses solver (P3M: Particle-Mesh Gaussian
/// Potential Pyramid + Spatial-Hash Short-Range Coulomb + Hooke Edge Springs + Willow
/// Bending Stiffness). Only root 1 is pinned at (0, 0); all other integers float freely
/// in (x, y) without concentric ring constraints, eliminating ring-locked "razor wire" arcs.
/// </summary>
internal sealed class SpringMassGrower {
    private const int GridRes = 128;
    private const int HashRes = 32;
    private const int PbdHashRes = 64;

    private readonly CollatzGraph _graph;
    private readonly int _nodeCount;

    private readonly bool[] _alive;
    private readonly float[] _visibility;
    private readonly float[] _px;
    private readonly float[] _py;
    private readonly float[] _vx;
    private readonly float[] _vy;
    private readonly float[] _fx;
    private readonly float[] _fy;
    private readonly float[] _restLen;
    private readonly float[] _mass;
    private readonly int[] _evenChild;
    private readonly int[] _oddChild;
    private readonly int[] _aliveOrder;
    private readonly int[] _chainId;
    private readonly int[] _cellHead = new int[HashRes * HashRes];
    private readonly int[] _nextInCell;
    private readonly int[] _pbdHead = new int[PbdHashRes * PbdHashRes];
    private readonly int[] _pbdNext;
    private int _nextChainId = 1;
    private float _lastMinX = -4f;
    private float _lastMinY = -4f;
    private float _lastInvSpan = 1f;

    // Unbiased 128x128 6-level Gaussian electrostatic potential pyramid (zero LIFO neighbor bias!)
    private readonly float[] _rho128 = new float[128 * 128];
    private readonly float[] _tmp128 = new float[128 * 128];
    private readonly float[] _phi128 = new float[128 * 128];
    private readonly float[] _rho64 = new float[64 * 64];
    private readonly float[] _rho32 = new float[32 * 32];
    private readonly float[] _rho16 = new float[16 * 16];
    private readonly float[] _rho8 = new float[8 * 8];
    private readonly float[] _rho4 = new float[4 * 4];

    private readonly List<int> _currentTrace = new(560);
    private ulong _nextIntegerK = 2UL;
    private int _traceCursor;
    private double _stepAccum;
    private int _aliveCount;
    private float _smoothedHalfSpan = 4.5f;
    private Vector2 _smoothedCenter = Vector2.Zero;

    public int AliveCount => _aliveCount;

    public SpringMassGrower(CollatzGraph graph) {
        _graph = graph;
        _nodeCount = graph.Nodes.Length;

        _alive = new bool[_nodeCount];
        _visibility = new float[_nodeCount];
        _px = new float[_nodeCount];
        _py = new float[_nodeCount];
        _vx = new float[_nodeCount];
        _vy = new float[_nodeCount];
        _fx = new float[_nodeCount];
        _fy = new float[_nodeCount];
        _restLen = new float[_nodeCount];
        _mass = new float[_nodeCount];
        _evenChild = new int[_nodeCount];
        _oddChild = new int[_nodeCount];
        _aliveOrder = new int[_nodeCount];
        _chainId = new int[_nodeCount];
        _nextInCell = new int[_nodeCount];
        _pbdNext = new int[_nodeCount];

        Array.Fill(_evenChild, -1);
        Array.Fill(_oddChild, -1);

        for (int i = 0; i < _nodeCount; i++) {
            int d = graph.StepsToOne[i];
            // Keep the unbranched 1->2->4->8->16 stem compact so 16's children can radiate freely into all 360 deg!
            _restLen[i] = d <= 4
                ? 0.24f
                : MathF.Pow(1f + d / 22f, -0.68f);
            _mass[i] = 1f + 1.6f * graph.Nodes[i].LogMass;
            if (i > 0) {
                int p = (int)graph.Nodes[i].ParentIdx;
                if ((graph.Values[i] & 1UL) != 0UL) {
                    _oddChild[p] = i;
                } else {
                    _evenChild[p] = i;
                }
            }
        }

        Reset();
    }

    public void Reset() {
        Array.Clear(_alive);
        Array.Clear(_visibility);
        Array.Clear(_px);
        Array.Clear(_py);
        Array.Clear(_vx);
        Array.Clear(_vy);
        Array.Clear(_chainId);

        // Pin only integer 1 at the origin (0, 0).
        _alive[0] = true;
        _visibility[0] = 1f;
        _aliveOrder[0] = 0;
        _chainId[0] = 1;
        _nextChainId = 1;
        _aliveCount = 1;
        _smoothedHalfSpan = 4.0f;
        _smoothedCenter = Vector2.Zero;

        _nextIntegerK = 2UL;
        _currentTrace.Clear();
        _traceCursor = 0;
        _stepAccum = -0.60;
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

        // 1. Advance backward 1 -> ... -> k trace, locating existing dots & budding new spring-masses!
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
                        BirthMassNode(u);
                    }

                    nodeGlow[u] = created ? 0.92f : MathF.Max(nodeGlow[u], 0.55f);

                    if (created && (hopsPerSec <= 26.0 || (u % 5 == 0))) {
                        ulong val = _graph.Values[u];
                        bool isOdd = (val & 1UL) != 0UL;
                        float pan = Math.Clamp((_px[u] - _smoothedCenter.X) / MathF.Max(3f, _smoothedHalfSpan) * 0.65f, -0.7f, 0.7f);
                        synth.TriggerStep(val, isOdd, pan);
                    }
                }
            }
        }

        // 2. Step free-space 2-D Hooke springs + multi-scale electrostatic repulsion (3 substeps for rapid organic spread)
        float physDt = MathF.Min(0.036f, dt);
        StepPhysics(physDt * 0.45f);
        StepPhysics(physDt * 0.45f);
        StepPhysics(physDt * 0.45f);

        // 3. Smoothly center & frame the bounding box of the growing organism so it fills the canvas gracefully
        float minX = 0f;
        float maxX = 0f;
        float minY = 0f;
        float maxY = 0f;
        for (int idx = 1; idx < _aliveCount; idx++) {
            int u = _aliveOrder[idx];
            if (_px[u] < minX) minX = _px[u];
            if (_px[u] > maxX) maxX = _px[u];
            if (_py[u] < minY) minY = _py[u];
            if (_py[u] > maxY) maxY = _py[u];
        }

        Vector2 targetCenter = new(0.5f * (minX + maxX), 0.5f * (minY + maxY));
        float targetHalfSpan = MathF.Max(3.2f, 0.5f * MathF.Max((maxX - minX) * 0.78f, maxY - minY));

        float camLerp = 1f - MathF.Exp(-dt * 2.6f);
        _smoothedCenter = Vector2.Lerp(_smoothedCenter, targetCenter, camLerp);
        _smoothedHalfSpan += (targetHalfSpan - _smoothedHalfSpan) * camLerp;

        float worldScale = 0.72f / MathF.Max(2.5f, _smoothedHalfSpan);

        // 4. Export normalized world coordinates (x, y, 0, visibility)
        outPositions[0] = new Vector4((0f - _smoothedCenter.X) * worldScale, (0f - _smoothedCenter.Y) * worldScale, 0f, 1f);
        float fadeRate = dt * 4.5f;
        for (int idx = 1; idx < _aliveCount; idx++) {
            int u = _aliveOrder[idx];
            if (_visibility[u] < 1f) {
                _visibility[u] = MathF.Min(1f, _visibility[u] + fadeRate);
            }
            float wx = (_px[u] - _smoothedCenter.X) * worldScale;
            float wy = (_py[u] - _smoothedCenter.Y) * worldScale;
            outPositions[u] = new Vector4(wx, wy, 0f, _visibility[u]);
        }

        if (_traceCursor > 0 && _traceCursor <= _currentTrace.Count) {
            int headIdx = _currentTrace[_traceCursor - 1];
            Vector4 hp = outPositions[headIdx];
            activeDotPos = new Vector3(hp.X, hp.Y, hp.Z);
            activeDotGlow = _aliveCount < _nodeCount ? 0.95f : 0.0f;
        }
    }

    /// <summary>
    /// Computes the settled 56,000-node 2-D Electrostatic Springs-and-Masses embedding
    /// by seeding from a crossing-free radial tree and relaxing under free-space Hooke
    /// springs, willow bending stiffness, and multi-scale P3M Coulomb electrostatics.
    /// </summary>
    public static Vector3[] SolveSettledEmbedding(CollatzGraph graph, Vector4[] concentricSeed) {
        var solver = new SpringMassGrower(graph);
        int n = graph.Nodes.Length;

        solver._aliveCount = n;
        for (int i = 0; i < n; i++) {
            solver._alive[i] = true;
            solver._visibility[i] = 1f;
        }

        // Integrate initial free-space spring lengths outward along the gap-free 360-deg sector angles
        // so Concentric Rings <-> Electrostatic tweens with minimal angular travel and full 360-deg balance!
        solver._px[0] = 0f;
        solver._py[0] = 0f;
        int[] orderAsc = new int[n];
        for (int i = 0; i < n; i++) {
            orderAsc[i] = i;
        }
        Array.Sort(orderAsc, (a, b) => graph.StepsToOne[a].CompareTo(graph.StepsToOne[b]));
        Array.Copy(orderAsc, solver._aliveOrder, n);

        // Assign distinct ChainIds at every bifurcation so distinct filaments repel at short range!
        solver._chainId[0] = 1;
        solver._nextChainId = 1;
        for (int k = 1; k < n; k++) {
            int u = orderAsc[k];
            int p = (int)graph.Nodes[u].ParentIdx;
            bool isFork = solver._evenChild[p] >= 0 && solver._oddChild[p] >= 0;
            solver._chainId[u] = isFork ? (++solver._nextChainId) : solver._chainId[p];

            Vector4 cs = concentricSeed[u];
            float ang = graph.StepsToOne[u] <= 4 ? 0.12f : MathF.Atan2(cs.Y, cs.X);
            float len = solver._restLen[u] * 0.85f;
            solver._px[u] = solver._px[p] + MathF.Cos(ang) * len;
            solver._py[u] = solver._py[p] + MathF.Sin(ang) * len;
        }

        // Relax 90 iterations under unbiased 128x128 6-level Coulomb field + tension-silk springs!
        for (int iter = 0; iter < 90; iter++) {
            solver.StepPhysics(0.040f);
        }

        // Center & fit bounding box cleanly inside [-0.88, +0.88] x [-0.70, +0.70]
        float[] xs = new float[n];
        float[] ys = new float[n];
        for (int i = 0; i < n; i++) {
            xs[i] = solver._px[i];
            ys[i] = solver._py[i];
        }
        Array.Sort(xs);
        Array.Sort(ys);
        float xLo = xs[(int)(n * 0.004f)];
        float xHi = xs[(int)(n * 0.996f)];
        float yLo = ys[(int)(n * 0.004f)];
        float yHi = ys[(int)(n * 0.996f)];

        float midX = 0.5f * (xLo + xHi);
        float midY = 0.5f * (yLo + yHi);
        float scale = MathF.Min(1.76f / MathF.Max(1e-4f, xHi - xLo), 1.40f / MathF.Max(1e-4f, yHi - yLo));

        var result = new Vector3[n];
        for (int i = 0; i < n; i++) {
            float x = (solver._px[i] - midX) * scale;
            float y = (solver._py[i] - midY) * scale;
            if (MathF.Abs(x) > 0.94f) {
                x = MathF.Sign(x) * (0.94f + 0.08f * MathF.Tanh((MathF.Abs(x) - 0.94f) / 0.08f));
            }
            if (MathF.Abs(y) > 0.74f) {
                y = MathF.Sign(y) * (0.74f + 0.06f * MathF.Tanh((MathF.Abs(y) - 0.74f) / 0.06f));
            }
            result[i] = new Vector3(x, y, 0f);
        }

        return result;
    }

    private double ComputeHopsPerSecond() {
        if (_nextIntegerK <= 12UL) return 9.0;
        if (_nextIntegerK <= 32UL) return 18.0;
        if (_nextIntegerK <= 120UL) return 48.0;
        if (_nextIntegerK <= 600UL) return 150.0;
        if (_nextIntegerK <= 3000UL) return 360.0;
        return 720.0;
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

    private void BirthMassNode(int u) {
        _alive[u] = true;
        _visibility[u] = 0.14f;
        _aliveOrder[_aliveCount] = u;
        _aliveCount++;

        int p = (int)_graph.Nodes[u].ParentIdx;
        int gp = (int)_graph.Nodes[p].ParentIdx;
        float len = _restLen[u];

        // Determine forward growth direction along parent stem
        float dirX;
        float dirY;
        if (p == 0) {
            dirX = 0.96f;
            dirY = 0.28f;
        } else {
            float dx = _px[p] - _px[gp];
            float dy = _py[p] - _py[gp];
            float dLen = MathF.Sqrt(dx * dx + dy * dy);
            if (dLen > 1e-4f) {
                dirX = dx / dLen;
                dirY = dy / dLen;
            } else {
                float rLen = MathF.Sqrt(_px[p] * _px[p] + _py[p] * _py[p]);
                dirX = rLen > 1e-4f ? _px[p] / rLen : 1f;
                dirY = rLen > 1e-4f ? _py[p] / rLen : 0f;
            }
        }

        // Assign a fresh ChainId whenever a side filament buds off an already-occupied parent,
        // and bud toward the side with LOWER local charge density (-grad Phi) so filaments explore open lagoons!
        bool isOdd = (_graph.Values[u] & 1UL) != 0UL;
        int sib = isOdd ? _evenChild[p] : _oddChild[p];
        float angleTurn;
        float initSpeed;
        if (sib >= 0 && _alive[sib]) {
            _chainId[u] = ++_nextChainId;
            float perpX = -dirY;
            float perpY = dirX;

            float gx = Math.Clamp(2f + (_px[p] - _lastMinX) * _lastInvSpan, 1.5f, GridRes - 3.5f);
            float gy = Math.Clamp(2f + (_py[p] - _lastMinY) * _lastInvSpan, 1.5f, GridRes - 3.5f);
            SampleGradient(_phi128, GridRes, gx, gy, out float dPhidx, out float dPhidy);
            float emptyFieldDot = (-dPhidx) * perpX + (-dPhidy) * perpY;

            float sdx = _px[sib] - _px[p];
            float sdy = _py[sib] - _py[p];
            float sibSide = perpX * sdx + perpY * sdy;

            // Prefer empty electrostatic space, breaking ties opposite to existing sibling!
            float sideBias = emptyFieldDot * 2.5f - sibSide * 1.2f;
            angleTurn = sideBias >= 0f ? 0.88f : -0.88f; // ~50-degree side-budding kick into open space!
            initSpeed = 1.75f;
        } else {
            _chainId[u] = _chainId[p];
            angleTurn = 0f;
            initSpeed = 0.85f;
        }

        float ca = MathF.Cos(angleTurn);
        float sa = MathF.Sin(angleTurn);
        float bx = dirX * ca - dirY * sa;
        float by = dirX * sa + dirY * ca;

        _px[u] = _px[p] + bx * len;
        _py[u] = _py[p] + by * len;
        _vx[u] = bx * initSpeed;
        _vy[u] = by * initSpeed;
    }

    private void StepPhysics(float dt) {
        if (_aliveCount <= 1) {
            return;
        }

        // Size the 128x128 electrostatic grid using RMS radius so one long branch
        // never starves the dense branching core of fine spatial resolution!
        double sumR2 = 0.0;
        float sumX = 0f;
        float sumY = 0f;
        for (int idx = 0; idx < _aliveCount; idx++) {
            int u = _aliveOrder[idx];
            _fx[u] = 0f;
            _fy[u] = 0f;
            sumX += _px[u];
            sumY += _py[u];
            sumR2 += _px[u] * _px[u] + _py[u] * _py[u];
        }

        float meanX = sumX / _aliveCount;
        float meanY = sumY / _aliveCount;
        float rmsR = MathF.Sqrt((float)(sumR2 / _aliveCount));
        float halfSpan = MathF.Max(3.5f, rmsR * 2.35f + 1.5f);
        float minX = meanX - halfSpan;
        float minY = meanY - halfSpan;
        float invSpan = (GridRes - 4f) / (2f * halfSpan);
        _lastMinX = minX;
        _lastMinY = minY;
        _lastInvSpan = invSpan;

        // --------------------------------------------------------------------
        // A. Splat 100% of alive charges onto 128x128 grid + populate spatial hash
        // --------------------------------------------------------------------
        Array.Fill(_cellHead, -1);
        Array.Clear(_rho128);
        float totalCharge = 0f;
        float hashInvSpan = (HashRes - 2f) / (2f * halfSpan);
        float hashCellSize = (2f * halfSpan) / (HashRes - 2f);

        for (int idx = 0; idx < _aliveCount; idx++) {
            int u = _aliveOrder[idx];
            float gx = Math.Clamp(2f + (_px[u] - minX) * invSpan, 1f, GridRes - 3f);
            float gy = Math.Clamp(2f + (_py[u] - minY) * invSpan, 1f, GridRes - 3f);

            int ix = (int)gx;
            int iy = (int)gy;
            float tx = gx - ix;
            float ty = gy - iy;

            bool isTip = (_evenChild[u] < 0 || !_alive[_evenChild[u]]) && (_oddChild[u] < 0 || !_alive[_oddChild[u]]);
            float q = (isTip ? 1.65f : 0.90f) + 1.10f * _graph.Nodes[u].LogMass;
            totalCharge += q;

            int row0 = iy * GridRes + ix;
            int row1 = row0 + GridRes;
            _rho128[row0]     += q * (1f - tx) * (1f - ty);
            _rho128[row0 + 1] += q * tx * (1f - ty);
            _rho128[row1]     += q * (1f - tx) * ty;
            _rho128[row1 + 1] += q * tx * ty;

            int hx = Math.Clamp((int)(1f + (_px[u] - minX) * hashInvSpan), 0, HashRes - 1);
            int hy = Math.Clamp((int)(1f + (_py[u] - minY) * hashInvSpan), 0, HashRes - 1);
            int cell = hy * HashRes + hx;
            _nextInCell[u] = _cellHead[cell];
            _cellHead[cell] = u;
        }

        // --------------------------------------------------------------------
        // B. 6-Level Charge-Conserving Gaussian Pyramid Potential Phi (128 -> 64 -> 32 -> 16 -> 8 -> 4)
        // --------------------------------------------------------------------
        BlurGrid(_rho128, _tmp128, _phi128, 128);
        DownsampleCharge(_phi128, 128, _rho64);
        DownsampleCharge(_rho64, 64, _rho32);
        DownsampleCharge(_rho32, 32, _rho16);
        DownsampleCharge(_rho16, 16, _rho8);
        DownsampleCharge(_rho8, 8, _rho4);

        UpsampleAdd(_rho4, 4, _rho8, 1.25f);
        UpsampleAdd(_rho8, 8, _rho16, 1.15f);
        UpsampleAdd(_rho16, 16, _rho32, 1.05f);
        UpsampleAdd(_rho32, 32, _rho64, 0.95f);
        UpsampleAdd(_rho64, 64, _phi128, 0.85f);

        float avgCellCharge = MathF.Max(0.008f, totalCharge / (GridRes * GridRes));
        float fieldGain = 3.4f / avgCellCharge;

        // --------------------------------------------------------------------
        // C. Evaluate Multi-Scale Electrostatic Field + Calibrated Thomson Harmonic Bowl
        //    (Active harmonic bowl at 1.15 * rmsR squeezes 2-lobe dipoles into full 360-deg delta!)
        // --------------------------------------------------------------------
        // Generous harmonic outer envelope (2.15 * rmsR) so growing tips never hit a hard wall and U-turn!
        float targetBowlR = MathF.Max(5.0f, rmsR * 2.15f + 4.0f);

        // Also compute a 24-sector angular charge histogram around (0, 0) so crowded quadrants
        // smoothly push ancestor boughs into empty angular sectors across all 360 degrees!
        Span<float> sectorQ = stackalloc float[24];
        sectorQ.Clear();
        for (int idx = 1; idx < _aliveCount; idx++) {
            int u = _aliveOrder[idx];
            float ang = MathF.Atan2(_py[u], _px[u]);
            if (ang < 0f) ang += MathF.Tau;
            int bin = Math.Clamp((int)(ang / MathF.Tau * 24f), 0, 23);
            sectorQ[bin] += 1f;
        }
        float avgBin = MathF.Max(1f, (_aliveCount - 1) / 24f);

        for (int idx = 1; idx < _aliveCount; idx++) {
            int u = _aliveOrder[idx];
            int p = (int)_graph.Nodes[u].ParentIdx;
            float ux = _px[u];
            float uy = _py[u];

            float gx = Math.Clamp(2f + (ux - minX) * invSpan, 1.5f, GridRes - 3.5f);
            float gy = Math.Clamp(2f + (uy - minY) * invSpan, 1.5f, GridRes - 3.5f);
            SampleGradient(_phi128, GridRes, gx, gy, out float dPhidx, out float dPhidy);

            float efX = -dPhidx * fieldGain * 1.45f;
            float efY = -dPhidy * fieldGain * 1.45f;
            float efMag = MathF.Sqrt(efX * efX + efY * efY);
            if (efMag > 10.5f) {
                efX *= 10.5f / efMag;
                efY *= 10.5f / efMag;
            }

            // Local forward tip growth along (pos[u] - pos[p]) (NOT global radial out from 1!),
            // so inward-budding side filaments glide freely into open inner lagoons!
            bool isTip = (_evenChild[u] < 0 || !_alive[_evenChild[u]]) && (_oddChild[u] < 0 || !_alive[_oddChild[u]]);
            if (isTip) {
                float sdx = ux - _px[p];
                float sdy = uy - _py[p];
                float sLen = MathF.Sqrt(sdx * sdx + sdy * sdy);
                if (sLen > 1e-4f) {
                    efX += (sdx / sLen) * 1.55f;
                    efY += (sdy / sLen) * 1.55f;
                }
            }

            float rOrig = MathF.Sqrt(ux * ux + uy * uy);
            if (rOrig > 1e-4f) {
                float rx = ux / rOrig;
                float ry = uy / rOrig;
                float tx = -ry;
                float ty = rx;

                // Soft outer bowl + tiny exclusion halo right around pinned 1 itself (r < 1.1)
                float bowlIn = rOrig > targetBowlR ? (rOrig - targetBowlR) * 1.45f : 0f;
                float rootKeepOut = rOrig < 1.1f && p > 0 ? (1.1f - rOrig) * 4.0f : 0f;
                efX += rx * (rootKeepOut - bowlIn);
                efY += ry * (rootKeepOut - bowlIn);

                // Gentle rotational swirl (preserving the lovely teardrop gesture without crushing strands together!)
                float ang = MathF.Atan2(uy, ux);
                if (ang < 0f) ang += MathF.Tau;
                float fBin = ang / MathF.Tau * 24f;
                int b0 = ((int)fBin) % 24;
                int bPrev = (b0 + 23) % 24;
                int bNext = (b0 + 1) % 24;
                int bPrev2 = (b0 + 22) % 24;
                int bNext2 = (b0 + 24 + 2) % 24;
                float dSector = ((sectorQ[bPrev] + 0.5f * sectorQ[bPrev2]) - (sectorQ[bNext] + 0.5f * sectorQ[bNext2])) / avgBin;
                float tangForce = Math.Clamp(dSector * 0.95f, -1.65f, 1.65f) + 0.28f;
                efX += tx * tangForce;
                efY += ty * tangForce;
            }

            // Crisp Cross-Chain Short-Range Coulomb Repulsion (_chainId[u] != _chainId[v]) on 32x32 hash:
            int chainU = _chainId[u];
            int hx = Math.Clamp((int)(1f + (ux - minX) * hashInvSpan), 0, HashRes - 1);
            int hy = Math.Clamp((int)(1f + (uy - minY) * hashInvSpan), 0, HashRes - 1);
            float crossRange = MathF.Max(hashCellSize * 1.8f, _restLen[u] * 5.2f);
            float crossRangeSq = crossRange * crossRange;
            float strength = _aliveCount < 8000 ? 9.5f : 3.2f;
            float maxRep = _aliveCount < 8000 ? 22.0f : 7.5f;

            float repX = 0f;
            float repY = 0f;
            int pairs = 0;

            for (int ny = Math.Max(0, hy - 2); ny <= Math.Min(HashRes - 1, hy + 2); ny++) {
                int rowOff = ny * HashRes;
                for (int nx = Math.Max(0, hx - 2); nx <= Math.Min(HashRes - 1, hx + 2); nx++) {
                    int v = _cellHead[rowOff + nx];
                    while (v >= 0 && pairs < 160) {
                        if (_chainId[v] != chainU && v != p && (int)_graph.Nodes[v].ParentIdx != u) {
                            float dx = ux - _px[v];
                            float dy = uy - _py[v];
                            float d2 = dx * dx + dy * dy;
                            if (d2 < crossRangeSq && d2 > 1e-6f) {
                                float soft = d2 + 0.08f;
                                float inv = strength / (soft * MathF.Sqrt(soft));
                                repX += dx * inv;
                                repY += dy * inv;
                                pairs++;
                            }
                        }
                        v = _nextInCell[v];
                    }
                }
            }

            float repMag = MathF.Sqrt(repX * repX + repY * repY);
            if (repMag > maxRep) {
                repX *= maxRep / repMag;
                repY *= maxRep / repMag;
            }

            _fx[u] += efX + repX;
            _fy[u] += efY + repY;
        }

        // Vascular turgor coupling: transmit a gentle fraction of outer electrostatic pressure
        // bottom-up onto ancestor boughs so whole sub-rivers swing organically into open quadrants!
        for (int idx = _aliveCount - 1; idx >= 1; idx--) {
            int u = _aliveOrder[idx];
            int p = (int)_graph.Nodes[u].ParentIdx;
            if (p > 0) {
                _fx[p] += _fx[u] * 0.22f;
                _fy[p] += _fy[u] * 0.22f;
            }
        }
        for (int idx = 1; idx < _aliveCount; idx++) {
            int u = _aliveOrder[idx];
            float fm = MathF.Sqrt(_fx[u] * _fx[u] + _fy[u] * _fy[u]);
            if (fm > 18.0f) {
                float s = 18.0f / fm;
                _fx[u] *= s;
                _fy[u] *= s;
            }
        }

        // --------------------------------------------------------------------
        // D. Tension-Silk Springs + Strong Catenary Smoothing (NO global radial push!)
        // --------------------------------------------------------------------
        const float kSpring = 16.0f;
        const float kCatenary = 16.0f;

        for (int idx = 1; idx < _aliveCount; idx++) {
            int u = _aliveOrder[idx];
            int p = (int)_graph.Nodes[u].ParentIdx;

            float dx = _px[u] - _px[p];
            float dy = _py[u] - _py[p];
            float dist = MathF.Sqrt(dx * dx + dy * dy);
            float slackRest = _restLen[u] * 0.62f;

            if (dist > 1e-5f) {
                float stretch = dist >= slackRest ? (dist - slackRest) : (dist - slackRest) * 0.20f;
                float sForce = -kSpring * stretch / dist;
                float sfx = dx * sForce;
                float sfy = dy * sForce;

                _fx[u] += sfx;
                _fy[u] += sfy;
                if (p > 0) {
                    _fx[p] -= sfx * 0.85f;
                    _fy[p] -= sfy * 0.85f;
                }
            }

            int cE = _evenChild[u];
            int cO = _oddChild[u];
            bool hasE = cE >= 0 && _alive[cE];
            bool hasO = cO >= 0 && _alive[cO];
            if (hasE ^ hasO && _chainId[u] == _chainId[p]) {
                int child = hasE ? cE : cO;
                float midX = 0.5f * (_px[p] + _px[child]);
                float midY = 0.5f * (_py[p] + _py[child]);
                float cfx = (midX - _px[u]) * kCatenary;
                float cfy = (midY - _py[u]) * kCatenary;
                _fx[u] += cfx;
                _fy[u] += cfy;
                if (p > 0) {
                    _fx[p] -= cfx * 0.45f;
                    _fy[p] -= cfy * 0.45f;
                }
                _fx[child] -= cfx * 0.45f;
                _fy[child] -= cfy * 0.45f;
            } else if (hasE && hasO) {
                float sdx = _px[cE] - _px[cO];
                float sdy = _py[cE] - _py[cO];
                float sd2 = sdx * sdx + sdy * sdy + 0.08f;
                float push = 5.5f / sd2;
                _fx[cE] += sdx * push;
                _fy[cE] += sdy * push;
                _fx[cO] -= sdx * push;
                _fy[cO] -= sdy * push;
            }
        }

        // --------------------------------------------------------------------
        // E. Symplectic Damped Integration (node 0 == 1 stays pinned at origin)
        // --------------------------------------------------------------------
        float damping = MathF.Exp(-dt * 4.2f);
        const float maxSpeed = 14.0f;

        for (int idx = 1; idx < _aliveCount; idx++) {
            int u = _aliveOrder[idx];
            float invMass = 1f / _mass[u];

            float vx = (_vx[u] + _fx[u] * invMass * dt) * damping;
            float vy = (_vy[u] + _fy[u] * invMass * dt) * damping;
            float sp2 = vx * vx + vy * vy;
            if (sp2 > maxSpeed * maxSpeed) {
                float s = maxSpeed / MathF.Sqrt(sp2);
                vx *= s;
                vy *= s;
            }

            _vx[u] = vx;
            _vy[u] = vy;
            _px[u] += vx * dt;
            _py[u] += vy * dt;
        }

        _px[0] = 0f;
        _py[0] = 0f;

        // --------------------------------------------------------------------
        // F. PBD Local Forward-Cone + Hard Cross-Chain Minimum-Clearance Projection!
        //    - NO global ru >= rp circle barrier (branches can freely curve & bud INWARD into empty lagoons!)
        //    - Local stem cone prevents sharp single-joint hairpin kinks
        //    - Hard cross-chain separation guarantees distinct filaments NEVER merge or braid into ropes!
        // --------------------------------------------------------------------
        float pbdInvSpan = (PbdHashRes - 2f) / (2f * halfSpan);
        Array.Fill(_pbdHead, -1);
        for (int idx = 1; idx < _aliveCount; idx++) {
            int u = _aliveOrder[idx];
            int bx = Math.Clamp((int)(1f + (_px[u] - minX) * pbdInvSpan), 0, PbdHashRes - 1);
            int by = Math.Clamp((int)(1f + (_py[u] - minY) * pbdInvSpan), 0, PbdHashRes - 1);
            int bCell = by * PbdHashRes + bx;
            _pbdNext[u] = _pbdHead[bCell];
            _pbdHead[bCell] = u;
        }

        for (int pass = 0; pass < 2; pass++) {
            for (int idx = 1; idx < _aliveCount; idx++) {
                int u = _aliveOrder[idx];
                int p = (int)_graph.Nodes[u].ParentIdx;
                int chainU = _chainId[u];
                bool sameChain = (chainU == _chainId[p]);

                // 1. Hard cross-chain minimum clearance corridor at ALL node counts: distinct filaments never braid!
                {
                    int bx = Math.Clamp((int)(1f + (_px[u] - minX) * pbdInvSpan), 0, PbdHashRes - 1);
                    int by = Math.Clamp((int)(1f + (_py[u] - minY) * pbdInvSpan), 0, PbdHashRes - 1);
                    int checks = 0;

                    for (int ny = Math.Max(0, by - 1); ny <= Math.Min(PbdHashRes - 1, by + 1); ny++) {
                        int rowOff = ny * PbdHashRes;
                        for (int nx = Math.Max(0, bx - 1); nx <= Math.Min(PbdHashRes - 1, bx + 1); nx++) {
                            int v = _pbdHead[rowOff + nx];
                            while (v >= 0 && checks < 56) {
                                if (v > u && _chainId[v] != chainU && v != p && (int)_graph.Nodes[v].ParentIdx != u) {
                                    float cdx = _px[u] - _px[v];
                                    float cdy = _py[u] - _py[v];
                                    float minSep = 0.96f * MathF.Min(_restLen[u], _restLen[v]);
                                    float d2 = cdx * cdx + cdy * cdy;
                                    if (d2 < minSep * minSep && d2 > 1e-7f) {
                                        float dist = MathF.Sqrt(d2);
                                        float push = (minSep - dist) * 0.45f / dist;
                                        _px[u] += cdx * push;
                                        _py[u] += cdy * push;
                                        _px[v] -= cdx * push;
                                        _py[v] -= cdy * push;
                                    }
                                    checks++;
                                }
                                v = _pbdNext[v];
                            }
                        }
                    }
                }

                // 2. Smooth catenary silk along interior single-chain nodes (gentle at fork shoulders)
                int cE = _evenChild[u];
                int cO = _oddChild[u];
                bool hasE = cE >= 0 && _alive[cE];
                bool hasO = cO >= 0 && _alive[cO];
                if (hasE ^ hasO) {
                    int child = hasE ? cE : cO;
                    float catWeight = sameChain ? 0.26f : 0.04f;
                    float mx = 0.5f * (_px[p] + _px[child]);
                    float my = 0.5f * (_py[p] + _py[child]);
                    _px[u] += (mx - _px[u]) * catWeight;
                    _py[u] += (my - _py[u]) * catWeight;
                }

                // 3. Local forward cone relative to parent's incoming tangent (p - gp), NOT global origin 1!
                //    Prevents local 1-hop hairpins while letting chains curve freely inward into empty lagoons!
                if (p > 0 && sameChain) {
                    int gp = (int)_graph.Nodes[p].ParentIdx;
                    float tdx = _px[p] - _px[gp];
                    float tdy = _py[p] - _py[gp];
                    float tLen = MathF.Sqrt(tdx * tdx + tdy * tdy);
                    if (tLen > 1e-4f) {
                        float tx = tdx / tLen;
                        float ty = tdy / tLen;
                        float sdx = _px[u] - _px[p];
                        float sdy = _py[u] - _py[p];
                        float fwd = sdx * tx + sdy * ty;
                        float minFwd = _restLen[u] * 0.72f;
                        if (fwd < minFwd) {
                            float lift = (minFwd - fwd) * 0.75f;
                            _px[u] += tx * lift;
                            _py[u] += ty * lift;
                        }
                    }
                }

                // 4. Edge length bounds [0.48 * rest .. 1.55 * rest] so dots stay evenly spaced along every filament
                float edx = _px[u] - _px[p];
                float edy = _py[u] - _py[p];
                float eLen = MathF.Sqrt(edx * edx + edy * edy);
                float minEdge = _restLen[u] * 0.48f;
                float maxEdge = _restLen[u] * 1.55f;
                if (eLen > maxEdge && eLen > 1e-5f) {
                    float pull = (eLen - maxEdge) / eLen * 0.5f;
                    _px[u] -= edx * pull;
                    _py[u] -= edy * pull;
                    if (p > 0) {
                        _px[p] += edx * pull * 0.5f;
                        _py[p] += edy * pull * 0.5f;
                    }
                } else if (eLen < minEdge && eLen > 1e-5f) {
                    float push = (minEdge - eLen) / eLen * 0.5f;
                    _px[u] += edx * push;
                    _py[u] += edy * push;
                }
            }
            _px[0] = 0f;
            _py[0] = 0f;
        }
    }

    private static void BlurGrid(float[] src, float[] tmp, float[] dst, int res) {
        for (int y = 0; y < res; y++) {
            int row = y * res;
            for (int x = 0; x < res; x++) {
                int xm = Math.Max(0, x - 1);
                int xp = Math.Min(res - 1, x + 1);
                tmp[row + x] = 0.25f * src[row + xm] + 0.50f * src[row + x] + 0.25f * src[row + xp];
            }
        }
        for (int y = 0; y < res; y++) {
            int ym = Math.Max(0, y - 1) * res;
            int y0 = y * res;
            int yp = Math.Min(res - 1, y + 1) * res;
            for (int x = 0; x < res; x++) {
                dst[y0 + x] = 0.25f * tmp[ym + x] + 0.50f * tmp[y0 + x] + 0.25f * tmp[yp + x];
            }
        }
    }

    private static void DownsampleCharge(float[] fine, int fineRes, float[] coarse) {
        int cRes = fineRes >> 1;
        for (int y = 0; y < cRes; y++) {
            int fy0 = (y * 2) * fineRes;
            int fy1 = fy0 + fineRes;
            int cy = y * cRes;
            for (int x = 0; x < cRes; x++) {
                int fx = x * 2;
                // 0.52 * sum preserves 2-D Gauss's Law scaling across dyadic grid levels!
                coarse[cy + x] = 0.52f * (fine[fy0 + fx] + fine[fy0 + fx + 1] + fine[fy1 + fx] + fine[fy1 + fx + 1]);
            }
        }
    }

    private static void UpsampleAdd(float[] coarse, int cRes, float[] fine, float weight) {
        int fRes = cRes << 1;
        for (int y = 0; y < fRes; y++) {
            float cy = (y + 0.5f) * 0.5f - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(cy), 0, cRes - 1);
            int y1 = Math.Min(cRes - 1, y0 + 1);
            float ty = Math.Clamp(cy - y0, 0f, 1f);

            int r0 = y0 * cRes;
            int r1 = y1 * cRes;
            int dstRow = y * fRes;

            for (int x = 0; x < fRes; x++) {
                float cx = (x + 0.5f) * 0.5f - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(cx), 0, cRes - 1);
                int x1 = Math.Min(cRes - 1, x0 + 1);
                float tx = Math.Clamp(cx - x0, 0f, 1f);

                float v0 = coarse[r0 + x0] * (1f - tx) + coarse[r0 + x1] * tx;
                float v1 = coarse[r1 + x0] * (1f - tx) + coarse[r1 + x1] * tx;
                fine[dstRow + x] += (v0 * (1f - ty) + v1 * ty) * weight;
            }
        }
    }

    private static void SampleGradient(float[] phi, int res, float gx, float gy, out float dx, out float dy) {
        int ix = (int)gx;
        int iy = (int)gy;
        float tx = gx - ix;
        float ty = gy - iy;

        float SampleNode(int x, int y) => phi[y * res + x];
        float Bilerp(int x0, int y0) {
            float a = SampleNode(x0, y0) * (1f - tx) + SampleNode(x0 + 1, y0) * tx;
            float b = SampleNode(x0, y0 + 1) * (1f - tx) + SampleNode(x0 + 1, y0 + 1) * tx;
            return a * (1f - ty) + b * ty;
        }

        dx = 0.5f * (Bilerp(ix + 1, iy) - Bilerp(ix - 1, iy));
        dy = 0.5f * (Bilerp(ix, iy + 1) - Bilerp(ix, iy - 1));
    }
}
