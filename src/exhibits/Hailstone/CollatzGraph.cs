using System.Numerics;
using System.Runtime.InteropServices;

internal enum EmbeddingKind {
    Concentric = 0,
    Electrostatic = 1,
    Watershed = 2,
    Cyclone = 3,
    Altitude = 4,
    Dyadic = 5,
    Plume = 6,
}

/// <summary>
/// GPU-resident static Collatz node metadata (32 bytes, 16-byte aligned).
/// Paired with dynamic FromPos / ToPos float4 buffers so any pair of embeddings
/// (and live electrostatic genesis) can tween 1-to-1 on the GPU.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GpuCollatzNode {
    public uint ParentIdx;
    public uint GrandParentIdx;
    public uint Flags; // bit 0: IsOdd, bits 1..3: Mod6, bit 4: IsPowerOfTwo
    public float LogMass;

    public float PitchClass;
    public float NormDepth;
    public float Log2Val;
    public float Pad0;
}

internal sealed class FeaturedSeedInfo {
    public required string Label { get; init; }
    public required ulong SeedValue { get; init; }
    public required int NodeIndex { get; init; }
    public required int StoppingTime { get; init; }
    public required ulong PeakValue { get; init; }
    public required int[] PathNodes { get; init; }
}

/// <summary>
/// Builds the exact directed Collatz convergence tree rooted at 1 across a dense
/// integer range plus famous high-excursion hailstone record holders, computes exact
/// upstream tributary flux (drainage mass), and embeds the tree in six isomorphic geometries.
/// </summary>
internal sealed class CollatzGraph {
    public const int EmbeddingCount = 7;
    private const int TargetMaxNodes = 56_000;
    private const int DenseRangeLimit = 22_000;

    private static readonly (ulong Seed, string Label)[] FamousSeeds = {
        (27UL, "n = 27 · 111 steps · peak 9,232"),
        (703UL, "n = 703 · 170 steps · peak 250,504"),
        (9663UL, "n = 9,663 · 184 steps · peak 27,114,424"),
        (26623UL, "n = 26,623 · 307 steps · peak 106,358,020"),
        (77031UL, "n = 77,031 · 350 steps · longest under 100k"),
        (837799UL, "n = 837,799 · 524 steps · longest under 1M"),
    };

    private readonly Dictionary<ulong, int> _indexByValue;

    public GpuCollatzNode[] Nodes { get; }
    public Vector4[][] Embeddings { get; }
    public ulong[] Values { get; }
    public int[] StepsToOne { get; }
    public IReadOnlyList<FeaturedSeedInfo> FeaturedSeeds { get; }
    public int MaxStoppingTime { get; }

    private CollatzGraph(
        Dictionary<ulong, int> indexByValue,
        GpuCollatzNode[] nodes,
        Vector4[][] embeddings,
        ulong[] values,
        int[] stepsToOne,
        List<FeaturedSeedInfo> featuredSeeds,
        int maxStoppingTime) {
        _indexByValue = indexByValue;
        Nodes = nodes;
        Embeddings = embeddings;
        Values = values;
        StepsToOne = stepsToOne;
        FeaturedSeeds = featuredSeeds;
        MaxStoppingTime = maxStoppingTime;
    }

    public bool TryGetNodeIndex(ulong value, out int index) {
        return _indexByValue.TryGetValue(value, out index);
    }

    public static CollatzGraph Build() {
        var indexByValue = new Dictionary<ulong, int>(TargetMaxNodes + 1024);
        var values = new List<ulong>(TargetMaxNodes + 1024);
        var parents = new List<int>(TargetMaxNodes + 1024);
        var steps = new List<int>(TargetMaxNodes + 1024);

        // Node 0 is the universal root 1.
        indexByValue[1UL] = 0;
        values.Add(1UL);
        parents.Add(0);
        steps.Add(0);

        var scratchOrbit = new List<ulong>(1024);

        void InsertOrbit(ulong startValue) {
            if (startValue == 0UL || indexByValue.ContainsKey(startValue)) {
                return;
            }

            scratchOrbit.Clear();
            ulong cur = startValue;
            while (!indexByValue.ContainsKey(cur)) {
                scratchOrbit.Add(cur);
                if ((cur & 1UL) == 0UL) {
                    cur >>= 1;
                } else {
                    cur = checked(cur * 3UL + 1UL);
                }
            }

            int parentIdx = indexByValue[cur];
            int parentSteps = steps[parentIdx];

            for (int i = scratchOrbit.Count - 1; i >= 0; i--) {
                ulong val = scratchOrbit[i];
                int newIdx = values.Count;
                int curSteps = parentSteps + 1;
                indexByValue[val] = newIdx;
                values.Add(val);
                parents.Add(parentIdx);
                steps.Add(curSteps);
                parentIdx = newIdx;
                parentSteps = curSteps;
            }
        }

        // 1. Guarantee every famous hailstone champion and a rich cluster around each is present.
        foreach (var (seed, _) in FamousSeeds) {
            InsertOrbit(seed);
        }

        // 2. Fill dense integers 2..DenseRangeLimit until approaching the node budget.
        for (ulong n = 2UL; n <= DenseRangeLimit; n++) {
            if (values.Count >= TargetMaxNodes - 900) {
                break;
            }
            InsertOrbit(n);
        }

        int count = values.Count;
        int maxSteps = 1;
        for (int i = 0; i < count; i++) {
            if (steps[i] > maxSteps) {
                maxSteps = steps[i];
            }
        }

        // Order indices by StepsToOne ascending (root -> canopy) for frame propagation,
        // and reverse (canopy -> root) for exact O(V) tributary mass accumulation.
        int[] orderAsc = new int[count];
        for (int i = 0; i < count; i++) {
            orderAsc[i] = i;
        }
        Array.Sort(orderAsc, (a, b) => steps[a].CompareTo(steps[b]));

        int[] subtreeMass = new int[count];
        Array.Fill(subtreeMass, 1);
        for (int k = count - 1; k >= 1; k--) {
            int u = orderAsc[k];
            int p = parents[u];
            subtreeMass[p] += subtreeMass[u];
        }

        float logMaxMass = MathF.Log2(1f + subtreeMass[0]);
        float[] logMass = new float[count];
        for (int i = 0; i < count; i++) {
            logMass[i] = MathF.Log2(1f + subtreeMass[i]) / MathF.Max(1e-4f, logMaxMass);
        }

        // Build Child lists so major bifurcations receive clean azimuthal separation.
        int[] oddBranchRank = new int[count];
        int oddCounter = 0;
        for (int k = 1; k < count; k++) {
            int u = orderAsc[k];
            if ((values[u] & 1UL) != 0UL) {
                oddBranchRank[u] = oddCounter++;
            }
        }

        Vector3[] posConcentric = ComputeConcentricElectrostaticEmbedding(
            count, orderAsc, values, parents, steps, subtreeMass, maxSteps, out float[] concentricAngles);
        Vector3[] posWatershed = ComputeWatershedEmbedding(count, orderAsc, values, parents, steps, logMass, oddBranchRank);
        Vector3[] posCyclone = ComputeCycloneEmbedding(count, values, steps);
        Vector3[] posAltitude = ComputeAltitudeEmbedding(count, values, steps, concentricAngles);
        Vector3[] posDyadic = ComputeDyadicEmbedding(count, values);
        Vector3[] posPlume = ComputePlumeEmbedding(count, orderAsc, values, parents, steps, logMass);

        var embeddings = new Vector4[EmbeddingCount][];
        embeddings[(int)EmbeddingKind.Concentric] = PackWithVisibility(posConcentric);
        embeddings[(int)EmbeddingKind.Watershed] = PackWithVisibility(posWatershed);
        embeddings[(int)EmbeddingKind.Cyclone] = PackWithVisibility(posCyclone);
        embeddings[(int)EmbeddingKind.Altitude] = PackWithVisibility(posAltitude);
        embeddings[(int)EmbeddingKind.Dyadic] = PackWithVisibility(posDyadic);
        embeddings[(int)EmbeddingKind.Plume] = PackWithVisibility(posPlume);

        var gpuNodes = new GpuCollatzNode[count];
        for (int i = 0; i < count; i++) {
            ulong v = values[i];
            int p = parents[i];
            int gp = parents[p];
            bool isOdd = (v & 1UL) != 0UL;
            uint mod6 = (uint)(v % 6UL);
            bool isPow2 = (v & (v - 1UL)) == 0UL;
            uint flags = (isOdd ? 1u : 0u) | (mod6 << 1) | (isPow2 ? 16u : 0u);

            double lg2 = Math.Log2(v);
            double frac = lg2 - Math.Floor(lg2);

            gpuNodes[i] = new GpuCollatzNode {
                ParentIdx = (uint)p,
                GrandParentIdx = (uint)gp,
                Flags = flags,
                LogMass = logMass[i],
                PitchClass = (float)frac,
                NormDepth = (float)steps[i] / maxSteps,
                Log2Val = (float)lg2,
                Pad0 = 0f,
            };
        }

        var featuredList = new List<FeaturedSeedInfo>(FamousSeeds.Length);
        foreach (var (seed, label) in FamousSeeds) {
            if (!indexByValue.TryGetValue(seed, out int startIdx)) {
                continue;
            }
            int[] path = TraceNodePath(startIdx, parents, values, out ulong peak);
            featuredList.Add(new FeaturedSeedInfo {
                Label = label,
                SeedValue = seed,
                NodeIndex = startIdx,
                StoppingTime = path.Length - 1,
                PeakValue = peak,
                PathNodes = path,
            });
        }

        var result = new CollatzGraph(indexByValue, gpuNodes, embeddings, values.ToArray(), steps.ToArray(), featuredList, maxSteps);
        Vector3[] posElectrostatic = SpringMassGrower.SolveSettledEmbedding(result, embeddings[(int)EmbeddingKind.Concentric]);
        embeddings[(int)EmbeddingKind.Electrostatic] = PackWithVisibility(posElectrostatic);
        return result;
    }

    private static Vector4[] PackWithVisibility(Vector3[] src) {
        var dst = new Vector4[src.Length];
        for (int i = 0; i < src.Length; i++) {
            dst[i] = new Vector4(src[i], 1f);
        }
        return dst;
    }

    public int[] BuildPathToRoot(int startNodeIdx, out ulong peakValue) {
        int count = Nodes.Length;
        startNodeIdx = Math.Clamp(startNodeIdx, 0, count - 1);
        var list = new List<int>(256);
        ulong peak = Values[startNodeIdx];
        int cur = startNodeIdx;
        int guard = 0;
        while (true) {
            list.Add(cur);
            if (Values[cur] > peak) {
                peak = Values[cur];
            }
            if (cur == 0 || guard++ > count) {
                break;
            }
            cur = (int)Nodes[cur].ParentIdx;
        }
        peakValue = peak;
        return list.ToArray();
    }

    private static int[] TraceNodePath(int startIdx, List<int> parents, List<ulong> values, out ulong peak) {
        var list = new List<int>(560);
        peak = values[startIdx];
        int cur = startIdx;
        while (true) {
            list.Add(cur);
            if (values[cur] > peak) {
                peak = values[cur];
            }
            if (cur == 0) {
                break;
            }
            cur = parents[cur];
        }
        return list.ToArray();
    }

    private static Vector3[] ComputeWatershedEmbedding(
        int count,
        int[] orderAsc,
        List<ulong> values,
        List<int> parents,
        List<int> steps,
        float[] logMass,
        int[] oddBranchRank) {
        var pos = new Vector3[count];
        var tangents = new Vector3[count];
        var normals = new Vector3[count];

        pos[0] = Vector3.Zero;
        tangents[0] = Vector3.UnitY;
        normals[0] = Vector3.UnitX;

        const float goldenAngle = 2.39996323f;

        for (int k = 1; k < count; k++) {
            int u = orderAsc[k];
            int p = parents[u];
            ulong val = values[u];
            int d = steps[u];
            bool isOdd = (val & 1UL) != 0UL;

            Vector3 t = tangents[p];
            Vector3 n = normals[p];

            float roll;
            float bend;
            if (!isOdd) {
                // Inverse even step (p -> 2p): smooth upward-arching rib with gentle helical drift.
                roll = 0.115f;
                bend = 0.072f;
            } else {
                // Inverse odd step (p -> (p-1)/3): golden-angle 3-D phyllotaxis near trunk + mod-6 dihedral roll.
                int mod6Class = (int)((val / 2UL) % 3UL) - 1; // -1, 0, +1 for {1, 3, 5} mod 6
                float trunkSpread = MathF.Exp(-d / 38f);
                roll = trunkSpread * (oddBranchRank[u] * goldenAngle) + (1f - trunkSpread) * (mod6Class * 0.52f - 0.24f);
                bend = -0.136f - 0.18f * logMass[u];
            }

            n = RotateAroundAxis(n, t, roll);
            Vector3 b = Vector3.Normalize(Vector3.Cross(t, n));
            Vector3 nextT = Vector3.Normalize(RotateAroundAxis(t, b, bend));

            // Gentle upward phototropism near lower boughs so the watershed rises proudly above root 1.
            float upwardPull = 0.028f * MathF.Exp(-d / 50f);
            nextT = Vector3.Normalize(nextT + new Vector3(0f, upwardPull, 0f));
            Vector3 nextN = Vector3.Normalize(n - nextT * Vector3.Dot(n, nextT));

            float stepLen = MathF.Pow(1f + d / 86f, -0.76f) * (0.60f + 0.66f * logMass[u]);
            pos[u] = pos[p] + nextT * stepLen;
            tangents[u] = nextT;
            normals[u] = nextN;
        }

        NormalizeWatershed(pos);
        return pos;
    }

    private static Vector3[] ComputeCycloneEmbedding(
        int count,
        List<ulong> values,
        List<int> steps) {
        var pos = new Vector3[count];

        for (int i = 0; i < count; i++) {
            ulong v = values[i];
            int d = steps[i];
            double lg2 = Math.Log2(v);
            float pitch = (float)(lg2 - Math.Floor(lg2));

            // Pure powers of 2 have isPow2 == true, snapping onto the central vertical lightning axis (r = 0)!
            float offDyadic = MathF.Sin(MathF.PI * pitch);
            bool isPow2 = (v & (v - 1UL)) == 0UL;
            float radialFactor = isPow2 ? 0f : (0.34f + 0.66f * MathF.Pow(MathF.Max(0f, offDyadic), 0.35f));

            float r = radialFactor * (0.20f + 0.092f * MathF.Pow(d, 0.72f));
            // Strong 0.30 rad/step (~17 deg) helical vortex pitch so even (n/2) cascades spiral
            // smoothly diagonally down the funnel wall instead of cutting crosswise spikes!
            float theta = MathF.Tau * pitch + 0.30f * d;
            float y = MathF.Pow((float)lg2, 0.74f) * 0.42f + 0.011f * d;

            pos[i] = new Vector3(r * MathF.Cos(theta), y, r * MathF.Sin(theta));
        }

        NormalizeCyclone(pos);
        return pos;
    }

    private static Vector3[] ComputePlumeEmbedding(
        int count,
        int[] orderAsc,
        List<ulong> values,
        List<int> parents,
        List<int> steps,
        float[] logMass) {
        var pos = new Vector3[count];
        var tangents = new Vector3[count];
        var normals = new Vector3[count];

        pos[0] = Vector3.Zero;
        tangents[0] = Vector3.Normalize(new Vector3(0.46f, 0.88f, 0.0f));
        normals[0] = Vector3.Normalize(new Vector3(-0.88f, 0.46f, 0.0f));

        for (int k = 1; k < count; k++) {
            int u = orderAsc[k];
            int p = parents[u];
            ulong val = values[u];
            int d = steps[u];
            bool isOdd = (val & 1UL) != 0UL;

            Vector3 t = tangents[p];
            Vector3 n = normals[p];

            int mod6Class = (int)((val / 2UL) % 3UL) - 1;
            float roll = isOdd
                ? (mod6Class * 0.13f + 0.09f * MathF.Sin(d * 0.06f))
                : -0.042f;
            float bend = isOdd
                ? (-0.150f - 0.05f * logMass[u])
                : 0.082f;

            n = RotateAroundAxis(n, t, roll);
            Vector3 b = Vector3.Normalize(Vector3.Cross(t, n));
            Vector3 nextT = Vector3.Normalize(RotateAroundAxis(t, b, bend));
            Vector3 nextN = Vector3.Normalize(n - nextT * Vector3.Dot(n, nextT));

            float stepLen = MathF.Pow(1f + d / 82f, -0.78f) * (0.56f + 0.62f * logMass[u]);
            pos[u] = pos[p] + nextT * stepLen;
            tangents[u] = nextT;
            normals[u] = nextN;
        }

        NormalizePlumeBox(pos);
        return pos;
    }

    private static void NormalizeWatershed(Vector3[] pos) {
        int n = pos.Length;
        float minY = float.MaxValue;
        float[] ys = new float[n];
        float[] rXZ = new float[n];

        for (int i = 0; i < n; i++) {
            if (pos[i].Y < minY) {
                minY = pos[i].Y;
            }
        }
        for (int i = 0; i < n; i++) {
            pos[i].Y -= minY;
            ys[i] = pos[i].Y;
            rXZ[i] = MathF.Sqrt(pos[i].X * pos[i].X + pos[i].Z * pos[i].Z);
        }

        Array.Sort(ys);
        Array.Sort(rXZ);
        float y99 = MathF.Max(1e-4f, ys[(int)(n * 0.990f)]);
        float r99 = MathF.Max(1e-4f, rXZ[(int)(n * 0.990f)]);

        for (int i = 0; i < n; i++) {
            float x = (pos[i].X / r99) * 0.94f;
            float z = (pos[i].Z / r99) * 0.94f;
            float y = (pos[i].Y / y99) * 1.44f;

            float rr = MathF.Sqrt(x * x + z * z);
            if (rr > 0.96f) {
                float c = 0.96f + 0.16f * MathF.Tanh((rr - 0.96f) / 0.16f);
                x *= c / rr;
                z *= c / rr;
            }
            if (y > 1.46f) {
                y = 1.46f + 0.14f * MathF.Tanh((y - 1.46f) / 0.14f);
            }
            pos[i] = new Vector3(x, y - 0.76f, z);
        }
    }

    private static void NormalizePlumeBox(Vector3[] pos) {
        int n = pos.Length;
        // Center on the true 100% min..max bounding box (after soft radial taper) so zero tendrils clip!
        Vector3 centroid = Vector3.Zero;
        for (int i = 0; i < n; i++) {
            centroid += pos[i];
        }
        centroid /= Math.Max(1, n);

        float[] radii = new float[n];
        for (int i = 0; i < n; i++) {
            pos[i] -= centroid;
            radii[i] = pos[i].Length();
        }
        Array.Sort(radii);
        float r97 = MathF.Max(1e-4f, radii[(int)(n * 0.97f)]);

        Vector3 minB = new(float.MaxValue);
        Vector3 maxB = new(float.MinValue);
        for (int i = 0; i < n; i++) {
            Vector3 v = pos[i] / r97;
            float len = v.Length();
            if (len > 1.0f) {
                float c = 1.0f + 0.22f * MathF.Tanh((len - 1.0f) / 0.22f);
                v *= c / len;
            }
            pos[i] = v;
            minB = Vector3.Min(minB, v);
            maxB = Vector3.Max(maxB, v);
        }

        Vector3 boxMid = (minB + maxB) * 0.5f;
        float spanX = MathF.Max(1e-4f, maxB.X - minB.X);
        float spanY = MathF.Max(1e-4f, maxB.Y - minB.Y);
        float scale = MathF.Min(1.76f / spanX, 1.30f / spanY);

        for (int i = 0; i < n; i++) {
            pos[i] = (pos[i] - boxMid) * scale;
        }
    }

    private static void NormalizeCyclone(Vector3[] pos) {
        int n = pos.Length;
        float maxY = 1e-4f;
        float[] radXZ = new float[n];
        for (int i = 0; i < n; i++) {
            radXZ[i] = MathF.Sqrt(pos[i].X * pos[i].X + pos[i].Z * pos[i].Z);
            if (pos[i].Y > maxY) {
                maxY = pos[i].Y;
            }
        }
        Array.Sort(radXZ);
        float r98 = MathF.Max(1e-4f, radXZ[(int)(n * 0.985f)]);

        for (int i = 0; i < n; i++) {
            float x = (pos[i].X / r98) * 0.82f;
            float z = (pos[i].Z / r98) * 0.82f;
            float y = (pos[i].Y / maxY) * 1.46f - 0.72f;

            float rr = MathF.Sqrt(x * x + z * z);
            if (rr > 0.001f) {
                // Guarantee an open hollow eye around the central 2^k spire (r = 0), and soft outer wall
                float hollowR = 0.22f + 0.72f * rr;
                if (hollowR > 0.94f) {
                    hollowR = 0.94f + 0.12f * MathF.Tanh((hollowR - 0.94f) / 0.12f);
                }
                x *= hollowR / rr;
                z *= hollowR / rr;
            }
            pos[i] = new Vector3(x, y, z);
        }
    }

    private static Vector3[] ComputeConcentricElectrostaticEmbedding(
        int count,
        int[] orderAsc,
        List<ulong> values,
        List<int> parents,
        List<int> steps,
        int[] subtreeMass,
        int maxSteps,
        out float[] outAngles) {
        int[] evenChild = new int[count];
        int[] oddChild = new int[count];
        Array.Fill(evenChild, -1);
        Array.Fill(oddChild, -1);

        for (int i = 1; i < count; i++) {
            int p = parents[i];
            if ((values[i] & 1UL) != 0UL) {
                oddChild[p] = i;
            } else {
                evenChild[p] = i;
            }
        }

        // 1. Deep-reach mass accumulation so short sterile shoots don't reserve empty outer wedges!
        double[] deepReachMass = new double[count];
        for (int i = 0; i < count; i++) {
            deepReachMass[i] = Math.Pow(1.0 + steps[i], 1.55);
        }
        for (int k = count - 1; k >= 1; k--) {
            int u = orderAsc[k];
            deepReachMass[parents[u]] += deepReachMass[u];
        }

        // 2. Planar deep-reach sector allocation + smooth joint bends (zero zig-zags!)
        float[] sectorLo = new float[count];
        float[] sectorHi = new float[count];
        float[] jointBend = new float[count];
        float[] theta = new float[count];
        sectorLo[0] = 0f;
        sectorHi[0] = MathF.Tau;
        theta[0] = 0f;

        for (int k = 0; k < count; k++) {
            int u = orderAsc[k];
            int cE = evenChild[u];
            int cO = oddChild[u];
            float lo = sectorLo[u];
            float hi = sectorHi[u];

            // Taper angular turning strictly to 0.0f beyond d = 135 so deep outer tendrils radiate 100% straight (zero hooks!)
            float outerTaper = Math.Clamp(1.0f - steps[u] / 135f, 0.0f, 1.0f);
            float baseRate = (0.72f / MathF.Pow(MathF.Max(1.8f, steps[u] + 1), 0.82f)) * outerTaper;

            if (cE >= 0 && cO >= 0) {
                float wE = (float)Math.Pow(deepReachMass[cE], 0.94);
                float wO = (float)Math.Pow(deepReachMass[cO], 0.94);
                float split = lo + (hi - lo) * (wE / MathF.Max(1e-4f, wE + wO));

                sectorLo[cE] = lo;
                sectorHi[cE] = split;
                float targetE = 0.5f * (lo + split);
                jointBend[cE] = Math.Clamp(ConcentricGrower.WrapSigned(targetE - theta[u]) * 0.24f, -baseRate, baseRate);
                theta[cE] = ConcentricGrower.WrapTwoPi(theta[u] + jointBend[cE]);

                sectorLo[cO] = split;
                sectorHi[cO] = hi;
                float targetO = 0.5f * (split + hi);
                jointBend[cO] = Math.Clamp(ConcentricGrower.WrapSigned(targetO - theta[u]) * 0.24f, -baseRate, baseRate);
                theta[cO] = ConcentricGrower.WrapTwoPi(theta[u] + jointBend[cO]);
            } else if (cE >= 0) {
                sectorLo[cE] = lo;
                sectorHi[cE] = hi;
                float mid = 0.5f * (lo + hi);
                jointBend[cE] = steps[cE] <= 4
                    ? 0.03f
                    : Math.Clamp(ConcentricGrower.WrapSigned(mid - theta[u]) * 0.16f, -baseRate * 0.65f, baseRate * 0.65f);
                theta[cE] = ConcentricGrower.WrapTwoPi(theta[u] + jointBend[cE]);
            } else if (cO >= 0) {
                sectorLo[cO] = lo;
                sectorHi[cO] = hi;
                float mid = 0.5f * (lo + hi);
                jointBend[cO] = Math.Clamp(ConcentricGrower.WrapSigned(mid - theta[u]) * 0.16f, -baseRate * 0.65f, baseRate * 0.65f);
                theta[cO] = ConcentricGrower.WrapTwoPi(theta[u] + jointBend[cO]);
            }
        }

        var pos = new Vector3[count];
        pos[0] = Vector3.Zero;
        for (int i = 1; i < count; i++) {
            float r = ConcentricGrower.EvalRadius(steps[i], maxSteps);
            float ang = theta[i];
            pos[i] = new Vector3(r * MathF.Cos(ang), r * MathF.Sin(ang), 0f);
        }

        outAngles = theta;
        return pos;
    }

    private static Vector3[] ComputeAltitudeEmbedding(
        int count,
        List<ulong> values,
        List<int> steps,
        float[] concentricAngles) {
        var pos = new Vector3[count];
        float[] stepArr = new float[count];
        float[] logArr = new float[count];

        for (int i = 0; i < count; i++) {
            stepArr[i] = steps[i];
            logArr[i] = (float)Math.Log2(values[i]);
        }
        Array.Sort(stepArr);
        Array.Sort(logArr);

        float maxStepVal = MathF.Max(1f, stepArr[count - 1]);
        float maxLogVal = MathF.Max(1f, logArr[count - 1]);
        float p99Steps = MathF.Max(1f, stepArr[(int)(count * 0.985f)]);
        float p99Log = MathF.Max(1f, logArr[(int)(count * 0.985f)]);

        for (int i = 0; i < count; i++) {
            float sNorm = steps[i] / p99Steps;
            if (sNorm > 0.92f) {
                sNorm = 0.92f + 0.16f * MathF.Tanh((sNorm - 0.92f) / MathF.Max(0.16f, maxStepVal / p99Steps - 0.92f));
            }

            float lg = (float)Math.Log2(values[i]) / p99Log;
            if (lg > 0.88f) {
                lg = 0.88f + 0.18f * MathF.Tanh((lg - 0.88f) / MathF.Max(0.18f, maxLogVal / p99Log - 0.88f));
            }

            // Comfortable top & bottom margins: y strictly inside [-0.66 .. +0.66], x inside [-0.84 .. +0.84]!
            float x = 0.84f - 1.56f * sNorm;
            float y = -0.66f + 1.22f * lg;
            float z = i == 0 ? 0f : 0.22f * MathF.Sin(concentricAngles[i]) * MathF.Min(1f, sNorm * 2.2f);
            pos[i] = new Vector3(x, y, z);
        }

        return pos;
    }

    private static Vector3[] ComputeDyadicEmbedding(
        int count,
        List<ulong> values) {
        var pos = new Vector3[count];
        float[] logArr = new float[count];
        for (int i = 0; i < count; i++) {
            logArr[i] = (float)Math.Log2(values[i]);
        }
        Array.Sort(logArr);
        float p99Log = MathF.Max(1f, logArr[(int)(count * 0.992f)]);

        pos[0] = Vector3.Zero;
        for (int i = 1; i < count; i++) {
            ulong v = values[i];
            int tz = BitOperations.TrailingZeroCount(v);
            ulong oddCore = v >> tz;
            float lgNorm = (float)Math.Log2(v) / p99Log;

            float r;
            float ang;
            if (oddCore == 1UL) {
                // Pure powers of two (2^k) spiral tightly into the origin 1!
                r = 0.11f * MathF.Tanh(tz / 14f);
                ang = tz * 0.52f;
            } else {
                int majorPetal = (int)((oddCore >> 1) & 7UL);
                float petalCenter = majorPetal * (MathF.Tau / 8f);
                float cantorSub = CantorSigned(oddCore >> 4); // in [-0.96, +0.96]
                ang = petalCenter + cantorSub * 0.33f;

                // Convex, rounded, bi-lobed scalloped rose-petal dome with crisp central Cantor cleft!
                float lobeLocal = (MathF.Abs(cantorSub) - 0.52f) / 0.48f;
                float convexDome = MathF.Sqrt(MathF.Max(0.18f, 1.0f - 0.68f * lobeLocal * lobeLocal));
                float majorCrown = MathF.Sqrt(MathF.Max(0.25f, MathF.Cos(cantorSub * MathF.PI * 0.44f)));
                r = (0.14f + 0.70f * MathF.Pow(MathF.Min(1.02f, lgNorm), 0.64f)) * majorCrown * (0.62f + 0.38f * convexDome);
            }

            float z = Math.Clamp((tz - 1.5f) * 0.020f, -0.12f, 0.14f);
            pos[i] = new Vector3(r * MathF.Cos(ang), r * MathF.Sin(ang), z);
        }

        return pos;
    }

    private static float CantorSigned(ulong bits) {
        // Ratio 0.43 < 0.50: lush broad sub-petals separated by unmistakable #000000 Cantor clefts!
        float sum = 0f;
        float weight = 0.55f;
        for (int b = 0; b < 14; b++) {
            float dir = ((bits & 1UL) != 0UL) ? 1f : -1f;
            sum += dir * weight;
            weight *= 0.43f;
            bits >>= 1;
        }
        return sum;
    }

    private static Vector3 RotateAroundAxis(Vector3 v, Vector3 axisUnit, float angleRad) {
        float c = MathF.Cos(angleRad);
        float s = MathF.Sin(angleRad);
        return v * c + Vector3.Cross(axisUnit, v) * s + axisUnit * (Vector3.Dot(axisUnit, v) * (1f - c));
    }
}
