/// <summary>
/// Prime-power spoke chains and composite-integer rope definitions for SoapBubble.
///
/// Every prime p owns a chain of vertices radiating from the origin (1):
///   Origin (0) -> v_p(1) -> v_p(2) -> ... -> v_p(MaxExp_p)
///
/// Monochromatic integers (1 and prime powers p^k) are skipped as bubble-makers;
/// prime-power vertices v_p(e) are created on demand when polychromatic integers
/// (N with >= 2 distinct prime factors) connect to their terminal prime powers.
/// </summary>
internal enum FoamTopology {
    PlateauJunctions = 0,
    PairwiseRopes = 1,
}

internal readonly struct PrimePowerFactor {
    public readonly int PrimeIndex;
    public readonly int Prime;
    public readonly int Exponent;
    public readonly int SpokeVertexIndex;

    public PrimePowerFactor(int primeIndex, int prime, int exponent, int spokeVertexIndex) {
        PrimeIndex = primeIndex;
        Prime = prime;
        Exponent = exponent;
        SpokeVertexIndex = spokeVertexIndex;
    }
}

internal sealed class PrimeChainInfo {
    public required int PrimeIndex { get; init; }
    public required int Prime { get; init; }
    public required float LogPrime { get; init; }
    public required int MaxExponent { get; init; }
    public required int[] VertexIndices { get; init; }
    public required int FirstPolychromaticN { get; init; }
}

internal readonly struct SpokeVertexInfo {
    public readonly int VertexIndex;
    public readonly int ParentVertexIndex;
    public readonly int PrimeIndex;
    public readonly int Prime;
    public readonly int Exponent;
    public readonly int Value;
    public readonly float RestStepLength;
    public readonly float IdealRadius;
    public readonly int FirstActiveN;

    public SpokeVertexInfo(
        int vertexIndex,
        int parentVertexIndex,
        int primeIndex,
        int prime,
        int exponent,
        int value,
        float restStepLength,
        float idealRadius,
        int firstActiveN) {
        VertexIndex = vertexIndex;
        ParentVertexIndex = parentVertexIndex;
        PrimeIndex = primeIndex;
        Prime = prime;
        Exponent = exponent;
        Value = value;
        RestStepLength = restStepLength;
        IdealRadius = idealRadius;
        FirstActiveN = firstActiveN;
    }
}

internal sealed class IntegerEntry {
    public required int N { get; init; }
    public required bool IsPolychromatic { get; init; }
    public required PrimePowerFactor[] Factors { get; init; }
    public required float HarmonicHue { get; init; }
}

internal sealed class PrimeFoamGraph {
    public const int MaxInteger = 900;

    public required SpokeVertexInfo[] SpokeVertices { get; init; }
    public required PrimeChainInfo[] PrimeChains { get; init; }
    public required IntegerEntry[] Integers { get; init; }

    public static PrimeFoamGraph Build(int maxN = MaxInteger) {
        bool[] composite = new bool[maxN + 1];
        List<int> allPrimes = new();
        for (int i = 2; i <= maxN; i++) {
            if (!composite[i]) {
                allPrimes.Add(i);
                if ((long)i * i <= maxN) {
                    for (int j = i * i; j <= maxN; j += i) {
                        composite[j] = true;
                    }
                }
            }
        }

        List<(int prime, int exp)>[] rawFactors = new List<(int prime, int exp)>[maxN + 1];
        Dictionary<int, int> maxPolyExpByPrime = new();
        Dictionary<int, int> firstPolyNByPrime = new();
        Dictionary<(int prime, int exp), int> firstPolyNByPower = new();

        for (int n = 1; n <= maxN; n++) {
            List<(int prime, int exp)> list = new();
            int rem = n;
            for (int pi = 0; pi < allPrimes.Count; pi++) {
                int p = allPrimes[pi];
                if (p * p > rem) {
                    break;
                }
                if (rem % p == 0) {
                    int exp = 0;
                    while (rem % p == 0) {
                        rem /= p;
                        exp++;
                    }
                    list.Add((p, exp));
                }
            }
            if (rem > 1) {
                list.Add((rem, 1));
            }
            rawFactors[n] = list;

            if (list.Count >= 2) {
                foreach ((int p, int exp) in list) {
                    if (!maxPolyExpByPrime.TryGetValue(p, out int curMax) || exp > curMax) {
                        maxPolyExpByPrime[p] = exp;
                    }
                    if (!firstPolyNByPrime.ContainsKey(p)) {
                        firstPolyNByPrime[p] = n;
                    }
                    for (int e = 1; e <= exp; e++) {
                        if (!firstPolyNByPower.ContainsKey((p, e))) {
                            firstPolyNByPower[(p, e)] = n;
                        }
                    }
                }
            }
        }

        List<SpokeVertexInfo> spokeVerts = new();
        spokeVerts.Add(new SpokeVertexInfo(
            vertexIndex: 0,
            parentVertexIndex: 0,
            primeIndex: -1,
            prime: 1,
            exponent: 0,
            value: 1,
            restStepLength: 0f,
            idealRadius: 0f,
            firstActiveN: 1));

        List<PrimeChainInfo> chains = new();
        Dictionary<(int prime, int exp), int> vertexLookup = new();

        foreach (int p in allPrimes) {
            if (!maxPolyExpByPrime.TryGetValue(p, out int maxExp)) {
                continue;
            }

            int primeIdx = chains.Count;
            float logP = MathF.Log(p);
            int[] chainVerts = new int[maxExp];
            int parentIdx = 0;
            float cumRadius = 0f;
            int val = 1;

            for (int e = 1; e <= maxExp; e++) {
                val *= p;
                // Logarithmic radial step: e * ln(p) = ln(p^e) keeps 2^9 = 512 and 449^1 = 449
                // at comparable frontier radii while preserving inner hierarchy around the origin.
                float baseStep = e == 1
                    ? 1.75f + 1.02f * logP
                    : (1.12f + 0.82f * logP) * MathF.Pow(0.95f, e - 1);
                cumRadius += baseStep;

                int vIdx = spokeVerts.Count;
                int firstN = firstPolyNByPower[(p, e)];
                spokeVerts.Add(new SpokeVertexInfo(
                    vertexIndex: vIdx,
                    parentVertexIndex: parentIdx,
                    primeIndex: primeIdx,
                    prime: p,
                    exponent: e,
                    value: val,
                    restStepLength: baseStep,
                    idealRadius: cumRadius,
                    firstActiveN: firstN));

                chainVerts[e - 1] = vIdx;
                vertexLookup[(p, e)] = vIdx;
                parentIdx = vIdx;
            }

            chains.Add(new PrimeChainInfo {
                PrimeIndex = primeIdx,
                Prime = p,
                LogPrime = logP,
                MaxExponent = maxExp,
                VertexIndices = chainVerts,
                FirstPolychromaticN = firstPolyNByPrime[p],
            });
        }

        Dictionary<int, int> primeToChainIdx = new();
        for (int i = 0; i < chains.Count; i++) {
            primeToChainIdx[chains[i].Prime] = i;
        }

        IntegerEntry[] entries = new IntegerEntry[maxN + 1];
        entries[0] = new IntegerEntry {
            N = 0,
            IsPolychromatic = false,
            Factors = Array.Empty<PrimePowerFactor>(),
            HarmonicHue = 0f,
        };

        for (int n = 1; n <= maxN; n++) {
            List<(int prime, int exp)> rf = rawFactors[n];
            bool poly = rf.Count >= 2;
            PrimePowerFactor[] factors;

            if (!poly) {
                factors = Array.Empty<PrimePowerFactor>();
            } else {
                factors = new PrimePowerFactor[rf.Count];
                for (int i = 0; i < rf.Count; i++) {
                    int p = rf[i].prime;
                    int exp = rf[i].exp;
                    int pIdx = primeToChainIdx[p];
                    int vIdx = vertexLookup[(p, exp)];
                    factors[i] = new PrimePowerFactor(pIdx, p, exp, vIdx);
                }
            }

            // Golden-weighted prime pitch-class sum for rich thin-film interference fringes.
            double phaseSum = 0.0;
            for (int i = 0; i < rf.Count; i++) {
                double lg2 = Math.Log2(rf[i].prime);
                double frac = lg2 - Math.Floor(lg2);
                phaseSum += frac * 1.6180339887 + 0.13 * (rf[i].exp - 1);
            }
            float hue = (float)(phaseSum - Math.Floor(phaseSum));

            entries[n] = new IntegerEntry {
                N = n,
                IsPolychromatic = poly,
                Factors = factors,
                HarmonicHue = hue,
            };
        }

        return new PrimeFoamGraph {
            SpokeVertices = spokeVerts.ToArray(),
            PrimeChains = chains.ToArray(),
            Integers = entries,
        };
    }
}
