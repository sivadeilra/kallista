using System.Numerics;
using Kallista.Canvas;
using Kallista.Gpu;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuPenrose;

/// <summary>
/// A living Penrose tiling. A complete P3 rhombus patch is precomputed once
/// (deflation of Robinson triangles, then paired into rhombi); the visible
/// "board" is a wandering connected subset of it. Every couple of seconds a tile
/// is added (a neighbour of the present set) or removed, and each tile's presence
/// P tweens smoothly. Particles respawn by inverse-CDF sampling weighted by
/// (P x area) and a P-mask scales their deposit, so tiles crystallize and dissolve
/// as flowing light. A breathing camera keeps the whole board in view; thin
/// borders trace each rhombus.
/// </summary>
public sealed unsafe class GpuPenroseSketch : IGpuSketch, IConfigurableSketch
{
    private const int MaxParticles = 1_000_000;
    private const int ThreadGroupSize = 256;
    private const int DeflationDepth = 5;
    private const int WorldSize = 2048;   // square world (trail + mask) texture
    private const int ReduceSize = 256;   // downsampled trail for per-tile brightness
    private const int GhostAddCount = 4;  // 'about to be born' candidates previewed at once
    private const float GhostRefreshInterval = 0.12f;  // candidates re-audition faster than commits

    private static readonly string[] ColorModeNames = { "Amber", "Ice", "Spectrum", "Viridian" };
    private static readonly string[] BorderNames = { "Off", "Gray", "Contrast" };
    private static readonly string[] OnOffNames = { "On", "Off" };

    public string Title => "Kallista · Penrose";

    private int _colorMode;
    private int _borderMode = 1;
    private int _activeCount = 400_000;
    private float _speed = 0.02f;
    private float _trailFade = 0.06f;
    private float _deposit = 1.0f;
    private float _exposure = 1.1f;
    private int _maxTiles = 120;
    private float _flowPull = 0.6f;
    private float _tileFill = 0.2f;

    private readonly Random _rng = new();

    // ---- CPU tile model ----
    private int _tileCount;
    private Vector2[] _tileVerts = Array.Empty<Vector2>();   // tileCount*4 corners
    private Vector2[] _tileCentroid = Array.Empty<Vector2>();
    private float[] _tileArea = Array.Empty<float>();
    private int[][] _adjacency = Array.Empty<int[]>();
    private float[] _tileP = Array.Empty<float>();
    private float[] _tileTarget = Array.Empty<float>();
    private float[] _tileCdf = Array.Empty<float>();
    private float _cdfTotal;
    private float _nextEventTime;
    private float _nextGhostRefresh;
    private bool _seeded;
    private bool _showGhosts = true;
    private float[] _tileGhostTarget = Array.Empty<float>();
    private float[] _tileGhostDisplay = Array.Empty<float>();

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;

    private ComPtr<ID3D11ComputeShader> _moveCs;
    private ComPtr<ID3D11VertexShader> _fullscreenVs;
    private ComPtr<ID3D11VertexShader> _maskVs;
    private ComPtr<ID3D11VertexShader> _splatVs;
    private ComPtr<ID3D11VertexShader> _borderVs;
    private ComPtr<ID3D11VertexShader> _ghostVs;
    private ComPtr<ID3D11PixelShader> _maskPs;
    private ComPtr<ID3D11PixelShader> _fadePs;
    private ComPtr<ID3D11PixelShader> _splatPs;
    private ComPtr<ID3D11PixelShader> _colorizePs;
    private ComPtr<ID3D11PixelShader> _borderPs;
    private ComPtr<ID3D11PixelShader> _ghostPs;
    private ComPtr<ID3D11PixelShader> _brightPs;
    private ComPtr<ID3D11PixelShader> _blurHPs;
    private ComPtr<ID3D11PixelShader> _blurVPs;
    private ComPtr<ID3D11PixelShader> _tonemapPs;

    private ComPtr<ID3D11Buffer> _particleBuffer;
    private ComPtr<ID3D11UnorderedAccessView> _particleUav;
    private ComPtr<ID3D11ShaderResourceView> _particleSrv;
    private ComPtr<ID3D11Buffer> _cb;

    private ComPtr<ID3D11Buffer> _tileVertsBuffer;
    private ComPtr<ID3D11ShaderResourceView> _tileVertsSrv;
    private ComPtr<ID3D11Buffer> _tilePBuffer;
    private ComPtr<ID3D11ShaderResourceView> _tilePSrv;
    private ComPtr<ID3D11Buffer> _tileCdfBuffer;
    private ComPtr<ID3D11ShaderResourceView> _tileCdfSrv;
    private ComPtr<ID3D11Buffer> _tileGhostBuffer;
    private ComPtr<ID3D11ShaderResourceView> _tileGhostSrv;

    private ComPtr<ID3D11BlendState> _additiveBlend;
    private ComPtr<ID3D11BlendState> _alphaBlend;
    private ComPtr<ID3D11SamplerState> _sampler;

    private ComPtr<ID3D11Texture2D> _trailTexA;
    private ComPtr<ID3D11RenderTargetView> _trailRtvA;
    private ComPtr<ID3D11ShaderResourceView> _trailSrvA;
    private ComPtr<ID3D11Texture2D> _trailTexB;
    private ComPtr<ID3D11RenderTargetView> _trailRtvB;
    private ComPtr<ID3D11ShaderResourceView> _trailSrvB;
    private bool _readIsA = true;

    private ComPtr<ID3D11Texture2D> _maskTex;
    private ComPtr<ID3D11RenderTargetView> _maskRtv;
    private ComPtr<ID3D11ShaderResourceView> _maskSrv;
    private ComPtr<ID3D11Texture2D> _screenTex;
    private ComPtr<ID3D11RenderTargetView> _screenRtv;
    private ComPtr<ID3D11ShaderResourceView> _screenSrv;
    private ComPtr<ID3D11Texture2D> _bloomTexA;
    private ComPtr<ID3D11RenderTargetView> _bloomRtvA;
    private ComPtr<ID3D11ShaderResourceView> _bloomSrvA;
    private ComPtr<ID3D11Texture2D> _bloomTexB;
    private ComPtr<ID3D11RenderTargetView> _bloomRtvB;
    private ComPtr<ID3D11ShaderResourceView> _bloomSrvB;
    private int _bloomWidth;
    private int _bloomHeight;
    private int _texWidth;
    private int _texHeight;
    private bool _clearTrails = true;

    private ComPtr<ID3D11Texture2D> _reduceTex;
    private ComPtr<ID3D11RenderTargetView> _reduceRtv;
    private ComPtr<ID3D11ShaderResourceView> _reduceSrv;
    private ComPtr<ID3D11Texture2D> _stagingTex;
    private ComPtr<ID3D11PixelShader> _reducePs;
    private readonly float[] _reduceData = new float[ReduceSize * ReduceSize];

    public IReadOnlyList<SketchOption> Options => new[]
    {
        new SketchOption { Name = "Color", Choices = ColorModeNames, DefaultIndex = 3, OnSelected = i => _colorMode = i },
        new SketchOption { Name = "Borders", Choices = BorderNames, DefaultIndex = 1, OnSelected = i => _borderMode = i },
        new SketchOption { Name = "Candidates", Choices = OnOffNames, DefaultIndex = 0, OnSelected = i => _showGhosts = i == 0 },
    };

    public IReadOnlyList<SketchSlider> Sliders => new[]
    {
        new SketchSlider { Name = "Max tiles", Min = 10, Max = 400, Default = 120, Format = "0", OnChanged = v => _maxTiles = (int)v },
        new SketchSlider { Name = "Particles", Min = 20_000, Max = MaxParticles, Default = 400_000, Steps = 196, Format = "#,0", OnChanged = v => _activeCount = (int)v },
        new SketchSlider { Name = "Flow", Min = 0, Max = 0.1, Default = 0.02, Format = "0.000", OnChanged = v => _speed = (float)v },
        new SketchSlider { Name = "Trail", Min = 0.01, Max = 0.2, Default = 0.06, Format = "0.000", OnChanged = v => _trailFade = (float)v },
        new SketchSlider { Name = "Deposit", Min = 0.1, Max = 3, Default = 1.0, Format = "0.00", OnChanged = v => _deposit = (float)v },
        new SketchSlider { Name = "Exposure", Min = 0.2, Max = 3, Default = 1.1, Format = "0.00", OnChanged = v => _exposure = (float)v },
        new SketchSlider { Name = "Flow pull", Min = 0, Max = 1, Default = 0.6, Format = "0.00", OnChanged = v => _flowPull = (float)v },
        new SketchSlider { Name = "Fill", Min = 0, Max = 0.6, Default = 0.2, Format = "0.00", OnChanged = v => _tileFill = (float)v },
    };

    private struct SimParams
    {
        public Vector2 Res;
        public float Time;
        public float Dt;
        public uint ParticleCount;
        public uint TileCount;
        public float CdfTotal;
        public float NoiseScale;
        public float FieldDrift;
        public float Speed;
        public float TrailFade;
        public float DepositAmount;
        public float TrailGain;
        public float Exposure;
        public float BloomStrength;
        public float BloomThreshold;
        public uint ColorMode;
        public float Inset;
        public Vector2 CamCenter;
        public float CamZoom;
        public uint BorderMode;
        public float TileFill;
#pragma warning disable CS0649 // padding to keep the constant buffer 16-byte aligned
        public float Pad;
#pragma warning restore CS0649
    }

    private struct Particle
    {
        public Vector2 Pos;
        public float Age;
        public float MaxAge;
        public float Seed;
        public float Pad;
    }

    public void Initialize(GpuContext ctx)
    {
        _device = ctx.Device;
        _context = ctx.Context;

        BuildPenrose();
        CompileShaders(ctx);
        CreateParticleBuffer();
        CreateTileBuffers();
        CreateConstantBuffer();
        CreateStates();
        CreateSizedResources(ctx);
        CreateReduceResources();
    }

    // ---- Penrose P3 generation: deflation of Robinson triangles ----
    private struct Tri { public int Color; public Vector2 A, B, C; }

    private void BuildPenrose()
    {
        double phi = (1 + Math.Sqrt(5)) / 2;
        var tris = new List<Tri>();
        for (int i = 0; i < 10; i++)
        {
            Vector2 b = FromPolar((2 * i - 1) * Math.PI / 10);
            Vector2 c = FromPolar((2 * i + 1) * Math.PI / 10);
            if (i % 2 == 0) (b, c) = (c, b);
            tris.Add(new Tri { Color = 0, A = Vector2.Zero, B = b, C = c });
        }

        for (int d = 0; d < DeflationDepth; d++)
        {
            var next = new List<Tri>(tris.Count * 3);
            foreach (var t in tris)
            {
                if (t.Color == 0)
                {
                    Vector2 p = t.A + (t.B - t.A) / (float)phi;
                    next.Add(new Tri { Color = 0, A = t.C, B = p, C = t.B });
                    next.Add(new Tri { Color = 1, A = p, B = t.C, C = t.A });
                }
                else
                {
                    Vector2 q = t.B + (t.A - t.B) / (float)phi;
                    Vector2 r = t.B + (t.C - t.B) / (float)phi;
                    next.Add(new Tri { Color = 1, A = r, B = t.C, C = t.A });
                    next.Add(new Tri { Color = 1, A = q, B = r, C = t.B });
                    next.Add(new Tri { Color = 0, A = r, B = q, C = t.A });
                }
            }
            tris = next;
        }

        PairIntoRhombi(tris);
        NormalizeTiles();
        BuildAdjacency();

        _tileP = new float[_tileCount];
        _tileTarget = new float[_tileCount];
        _tileCdf = new float[_tileCount];
        _tileGhostTarget = new float[_tileCount];
        _tileGhostDisplay = new float[_tileCount];
    }

    private static Vector2 FromPolar(double ang) => new((float)Math.Cos(ang), (float)Math.Sin(ang));

    // Pair triangles sharing a diagonal into rhombi (geometric test: the union is
    // a quad with four equal sides). Boundary halves without a partner are dropped.
    private void PairIntoRhombi(List<Tri> tris)
    {
        const float q = 1e5f;
        long Key(Vector2 a, Vector2 b)
        {
            long ka = ((long)MathF.Round(a.X * q) << 20) ^ (long)MathF.Round(a.Y * q);
            long kb = ((long)MathF.Round(b.X * q) << 20) ^ (long)MathF.Round(b.Y * q);
            return ka < kb ? (ka * 1000003L + kb) : (kb * 1000003L + ka);
        }

        var edgeMap = new Dictionary<long, List<int>>();
        void AddEdge(Vector2 a, Vector2 b, int tri)
        {
            long k = Key(a, b);
            if (!edgeMap.TryGetValue(k, out var l)) { l = new List<int>(); edgeMap[k] = l; }
            l.Add(tri);
        }
        for (int i = 0; i < tris.Count; i++)
        {
            AddEdge(tris[i].A, tris[i].B, i);
            AddEdge(tris[i].B, tris[i].C, i);
            AddEdge(tris[i].C, tris[i].A, i);
        }

        var used = new bool[tris.Count];
        var verts = new List<Vector2>();
        foreach (var kv in edgeMap)
        {
            if (kv.Value.Count != 2) continue;
            int i0 = kv.Value[0], i1 = kv.Value[1];
            if (used[i0] || used[i1]) continue;

            // shared edge endpoints
            (Vector2 u, Vector2 w) = SharedEdge(tris[i0], tris[i1]);
            Vector2 pa = Opposite(tris[i0], u, w);
            Vector2 pb = Opposite(tris[i1], u, w);
            // rhombus corners in order pa, u, pb, w
            float s1 = (pa - u).Length(), s2 = (u - pb).Length(), s3 = (pb - w).Length(), s4 = (w - pa).Length();
            float avg = (s1 + s2 + s3 + s4) * 0.25f;
            float tol = avg * 0.02f;
            if (MathF.Abs(s1 - avg) < tol && MathF.Abs(s2 - avg) < tol && MathF.Abs(s3 - avg) < tol && MathF.Abs(s4 - avg) < tol)
            {
                used[i0] = used[i1] = true;
                verts.Add(pa); verts.Add(u); verts.Add(pb); verts.Add(w);
            }
        }

        _tileCount = verts.Count / 4;
        _tileVerts = verts.ToArray();
        _tileCentroid = new Vector2[_tileCount];
        _tileArea = new float[_tileCount];
        for (int t = 0; t < _tileCount; t++)
        {
            Vector2 c0 = _tileVerts[t * 4 + 0], c1 = _tileVerts[t * 4 + 1], c2 = _tileVerts[t * 4 + 2], c3 = _tileVerts[t * 4 + 3];
            _tileCentroid[t] = (c0 + c1 + c2 + c3) * 0.25f;
            _tileArea[t] = 0.5f * MathF.Abs(Cross(c2 - c0, c3 - c1));
        }
    }

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    private static (Vector2, Vector2) SharedEdge(Tri a, Tri b)
    {
        Span<Vector2> va = stackalloc Vector2[] { a.A, a.B, a.C };
        Span<Vector2> vb = stackalloc Vector2[] { b.A, b.B, b.C };
        Vector2 first = default; bool haveFirst = false;
        foreach (var p in va)
            foreach (var qv in vb)
                if ((p - qv).LengthSquared() < 1e-8f)
                {
                    if (!haveFirst) { first = p; haveFirst = true; }
                    else return (first, p);
                }
        return (first, first);
    }

    private static Vector2 Opposite(Tri t, Vector2 u, Vector2 w)
    {
        if ((t.A - u).LengthSquared() > 1e-8f && (t.A - w).LengthSquared() > 1e-8f) return t.A;
        if ((t.B - u).LengthSquared() > 1e-8f && (t.B - w).LengthSquared() > 1e-8f) return t.B;
        return t.C;
    }

    private void NormalizeTiles()
    {
        var min = new Vector2(float.MaxValue);
        var max = new Vector2(float.MinValue);
        foreach (var v in _tileVerts) { min = Vector2.Min(min, v); max = Vector2.Max(max, v); }
        Vector2 size = max - min;
        float scale = 0.84f / MathF.Max(size.X, size.Y);
        Vector2 center = (min + max) * 0.5f;
        for (int i = 0; i < _tileVerts.Length; i++)
            _tileVerts[i] = (_tileVerts[i] - center) * scale + new Vector2(0.5f, 0.5f);
        for (int t = 0; t < _tileCount; t++)
        {
            _tileCentroid[t] = (_tileCentroid[t] - center) * scale + new Vector2(0.5f, 0.5f);
            _tileArea[t] *= scale * scale;
        }
    }

    private void BuildAdjacency()
    {
        const float q = 1e5f;
        long Key(Vector2 a, Vector2 b)
        {
            long ka = ((long)MathF.Round(a.X * q) << 20) ^ (long)MathF.Round(a.Y * q);
            long kb = ((long)MathF.Round(b.X * q) << 20) ^ (long)MathF.Round(b.Y * q);
            return ka < kb ? (ka * 1000003L + kb) : (kb * 1000003L + ka);
        }
        var edgeMap = new Dictionary<long, List<int>>();
        for (int t = 0; t < _tileCount; t++)
        {
            for (int e = 0; e < 4; e++)
            {
                Vector2 a = _tileVerts[t * 4 + e], b = _tileVerts[t * 4 + (e + 1) % 4];
                long k = Key(a, b);
                if (!edgeMap.TryGetValue(k, out var l)) { l = new List<int>(); edgeMap[k] = l; }
                if (!l.Contains(t)) l.Add(t);
            }
        }
        var adj = new List<int>[_tileCount];
        for (int t = 0; t < _tileCount; t++) adj[t] = new List<int>();
        foreach (var kv in edgeMap)
            if (kv.Value.Count == 2)
            {
                int a = kv.Value[0], b = kv.Value[1];
                if (!adj[a].Contains(b)) adj[a].Add(b);
                if (!adj[b].Contains(a)) adj[b].Add(a);
            }
        _adjacency = new int[_tileCount][];
        for (int t = 0; t < _tileCount; t++) _adjacency[t] = adj[t].ToArray();
    }

    private void SeedBoard()
    {
        // Seed a connected cluster of ~6 tiles nearest the centre.
        int start = 0;
        float best = float.MaxValue;
        for (int t = 0; t < _tileCount; t++)
        {
            float d = (_tileCentroid[t] - new Vector2(0.5f, 0.5f)).LengthSquared();
            if (d < best) { best = d; start = t; }
        }
        var frontier = new Queue<int>();
        frontier.Enqueue(start);
        int added = 0;
        while (frontier.Count > 0 && added < 6)
        {
            int t = frontier.Dequeue();
            if (_tileTarget[t] > 0.5f) continue;
            _tileTarget[t] = 1f;
            added++;
            foreach (int n in _adjacency[t]) frontier.Enqueue(n);
        }
        _seeded = true;
    }

    private int PresentCount()
    {
        int c = 0;
        for (int t = 0; t < _tileCount; t++) if (_tileTarget[t] > 0.5f) c++;
        return c;
    }

    private int PresentNeighbors(int t)
    {
        int c = 0;
        foreach (int n in _adjacency[t]) if (_tileTarget[n] > 0.5f) c++;
        return c;
    }

    // Would the present set stay a single connected region if 'remove' left it?
    private bool StaysConnectedWithout(int remove)
    {
        int total = 0, start = -1;
        for (int t = 0; t < _tileCount; t++)
            if (_tileTarget[t] > 0.5f && t != remove) { total++; if (start < 0) start = t; }
        if (start < 0) return true;

        var visited = new HashSet<int>();
        var q = new Queue<int>();
        q.Enqueue(start); visited.Add(start);
        while (q.Count > 0)
        {
            int u = q.Dequeue();
            foreach (int n in _adjacency[u])
                if (_tileTarget[n] > 0.5f && n != remove && visited.Add(n))
                    q.Enqueue(n);
        }
        return visited.Count == total;
    }

    // ---- Shared scoring: flow-brightness blended with neighbour compactness ----
    private float MaxPresentBrightness()
    {
        float maxB = 1e-6f;
        for (int t = 0; t < _tileCount; t++)
            if (_tileTarget[t] > 0.5f) maxB = MathF.Max(maxB, TileBrightness(t));
        return maxB;
    }

    private float ScoreTile(float normB, int presentNeighbors)
        => _flowPull * normB + (1f - _flowPull) * (presentNeighbors / 4f);

    // Absent frontier tiles that could be born next, brightest/most-enclosed first.
    private List<(int t, float score)> RankedAddCandidates(int k)
    {
        float maxB = MaxPresentBrightness();
        var list = new List<(int t, float score)>();
        for (int t = 0; t < _tileCount; t++)
        {
            if (_tileTarget[t] > 0.5f) continue;
            int pn = PresentNeighbors(t);
            if (pn == 0) continue;
            float nb = 0f;
            foreach (int n in _adjacency[t]) if (_tileTarget[n] > 0.5f) nb = MathF.Max(nb, TileBrightness(n));
            list.Add((t, ScoreTile(nb / maxB, pn)));
        }
        list.Sort((a, b) => b.score.CompareTo(a.score));
        if (list.Count > k) list.RemoveRange(k, list.Count - k);
        return list;
    }

    // The present boundary tile most eligible to be shed (dim, spiky, keeps the blob whole).
    private int BestRemoveCandidate()
    {
        if (PresentCount() <= 6) return -1;
        float maxB = MaxPresentBrightness();
        var cand = new List<(int t, float score)>();
        for (int t = 0; t < _tileCount; t++)
        {
            if (_tileTarget[t] < 0.5f) continue;
            bool onBoundary = _adjacency[t].Length < 4;
            if (!onBoundary)
                foreach (int n in _adjacency[t]) if (_tileTarget[n] < 0.5f) { onBoundary = true; break; }
            if (!onBoundary) continue;
            cand.Add((t, ScoreTile(TileBrightness(t) / maxB, PresentNeighbors(t))));
        }
        foreach (var c in cand.OrderBy(c => c.score))
            if (StaysConnectedWithout(c.t)) return c.t;
        return -1;
    }

    // Grow toward the flow's bright crests, shed its dim troughs -- while staying a
    // single compact connected container. Commits the leading ghost candidate.
    private void DoLifecycleEvent()
    {
        int present = PresentCount();
        bool add;
        if (present >= _maxTiles) add = false;
        else if (present < Math.Max(6, (int)(_maxTiles * 0.6))) add = true;
        else add = _rng.NextDouble() < 0.5;

        if (add)
        {
            var cands = RankedAddCandidates(1);
            if (cands.Count > 0) { _tileTarget[cands[0].t] = 1f; _tileGhostTarget[cands[0].t] = 0f; }
        }
        else
        {
            int rem = BestRemoveCandidate();
            if (rem >= 0) _tileTarget[rem] = 0f;
        }
    }

    // Re-audition the ghost candidates: tiles that *might* be born (+) or shed (-) next.
    // Runs far more often than a commit, so as the flow shifts these silhouettes drift.
    private void RefreshGhostCandidates()
    {
        Array.Clear(_tileGhostTarget, 0, _tileGhostTarget.Length);
        int present = PresentCount();

        if (present < _maxTiles)
        {
            var adds = RankedAddCandidates(GhostAddCount);
            if (adds.Count > 0)
            {
                float top = adds[0].score;
                float bottom = adds[^1].score;
                float range = MathF.Max(1e-4f, top - bottom);
                foreach (var (tt, score) in adds)
                    _tileGhostTarget[tt] = 0.4f + 0.6f * ((score - bottom) / range);  // leader brightest
            }
        }

        if (present > Math.Max(6, (int)(_maxTiles * 0.6)))
        {
            int rem = BestRemoveCandidate();
            if (rem >= 0) _tileGhostTarget[rem] = -1f;   // negative flags 'may be shed'
        }
    }

    // Ease the visible ghosts toward the freshly-auditioned set so shifts read as motion.
    private void UpdateGhosts(float dt)
    {
        float rate = dt / 0.22f;
        for (int t = 0; t < _tileCount; t++)
        {
            float target = _showGhosts ? _tileGhostTarget[t] : 0f;
            _tileGhostDisplay[t] = target > _tileGhostDisplay[t]
                ? MathF.Min(target, _tileGhostDisplay[t] + rate)
                : MathF.Max(target, _tileGhostDisplay[t] - rate);
        }
    }

    private void UpdateLifecycle(float time, float dt)
    {
        if (!_seeded) { SeedBoard(); _nextEventTime = time + 3f; }

        if (time >= _nextEventTime)
        {
            DoLifecycleEvent();
            _nextEventTime = time + 2f + (float)_rng.NextDouble();
        }

        float rate = dt / 1.4f;  // ~1.4s to fully tween
        float acc = 0f;
        for (int t = 0; t < _tileCount; t++)
        {
            float target = _tileTarget[t];
            _tileP[t] = target > _tileP[t] ? MathF.Min(target, _tileP[t] + rate) : MathF.Max(target, _tileP[t] - rate);
            acc += _tileP[t] * _tileArea[t];
            _tileCdf[t] = acc;
        }
        _cdfTotal = acc;
    }

    private void CompileShaders(GpuContext ctx)
    {
        byte[] cs = ctx.Compile(ShaderSource, "MoveCS", "cs_5_0");
        byte[] fsVs = ctx.Compile(ShaderSource, "FullscreenVS", "vs_5_0");
        byte[] maskVs = ctx.Compile(ShaderSource, "MaskVS", "vs_5_0");
        byte[] splatVs = ctx.Compile(ShaderSource, "SplatVS", "vs_5_0");
        byte[] borderVs = ctx.Compile(ShaderSource, "BorderVS", "vs_5_0");
        byte[] ghostVs = ctx.Compile(ShaderSource, "GhostVS", "vs_5_0");
        byte[] maskPs = ctx.Compile(ShaderSource, "MaskPS", "ps_5_0");
        byte[] fadePs = ctx.Compile(ShaderSource, "FadePS", "ps_5_0");
        byte[] splatPs = ctx.Compile(ShaderSource, "SplatPS", "ps_5_0");
        byte[] colorizePs = ctx.Compile(ShaderSource, "ColorizePS", "ps_5_0");
        byte[] borderPs = ctx.Compile(ShaderSource, "BorderPS", "ps_5_0");
        byte[] ghostPs = ctx.Compile(ShaderSource, "GhostPS", "ps_5_0");
        byte[] brightPs = ctx.Compile(ShaderSource, "BrightPS", "ps_5_0");
        byte[] blurHPs = ctx.Compile(ShaderSource, "BlurHPS", "ps_5_0");
        byte[] blurVPs = ctx.Compile(ShaderSource, "BlurVPS", "ps_5_0");
        byte[] tmPs = ctx.Compile(ShaderSource, "TonemapPS", "ps_5_0");
        byte[] reducePs = ctx.Compile(ShaderSource, "ReducePS", "ps_5_0");

        fixed (byte* p = cs) SilkMarshal.ThrowHResult(_device.CreateComputeShader(p, (nuint)cs.Length, (ID3D11ClassLinkage*)null, _moveCs.GetAddressOf()));
        fixed (byte* p = fsVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)fsVs.Length, (ID3D11ClassLinkage*)null, _fullscreenVs.GetAddressOf()));
        fixed (byte* p = maskVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)maskVs.Length, (ID3D11ClassLinkage*)null, _maskVs.GetAddressOf()));
        fixed (byte* p = splatVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)splatVs.Length, (ID3D11ClassLinkage*)null, _splatVs.GetAddressOf()));
        fixed (byte* p = borderVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)borderVs.Length, (ID3D11ClassLinkage*)null, _borderVs.GetAddressOf()));
        fixed (byte* p = ghostVs) SilkMarshal.ThrowHResult(_device.CreateVertexShader(p, (nuint)ghostVs.Length, (ID3D11ClassLinkage*)null, _ghostVs.GetAddressOf()));
        fixed (byte* p = maskPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)maskPs.Length, (ID3D11ClassLinkage*)null, _maskPs.GetAddressOf()));
        fixed (byte* p = fadePs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)fadePs.Length, (ID3D11ClassLinkage*)null, _fadePs.GetAddressOf()));
        fixed (byte* p = splatPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)splatPs.Length, (ID3D11ClassLinkage*)null, _splatPs.GetAddressOf()));
        fixed (byte* p = colorizePs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)colorizePs.Length, (ID3D11ClassLinkage*)null, _colorizePs.GetAddressOf()));
        fixed (byte* p = borderPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)borderPs.Length, (ID3D11ClassLinkage*)null, _borderPs.GetAddressOf()));
        fixed (byte* p = ghostPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)ghostPs.Length, (ID3D11ClassLinkage*)null, _ghostPs.GetAddressOf()));
        fixed (byte* p = brightPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)brightPs.Length, (ID3D11ClassLinkage*)null, _brightPs.GetAddressOf()));
        fixed (byte* p = blurHPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurHPs.Length, (ID3D11ClassLinkage*)null, _blurHPs.GetAddressOf()));
        fixed (byte* p = blurVPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)blurVPs.Length, (ID3D11ClassLinkage*)null, _blurVPs.GetAddressOf()));
        fixed (byte* p = tmPs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)tmPs.Length, (ID3D11ClassLinkage*)null, _tonemapPs.GetAddressOf()));
        fixed (byte* p = reducePs) SilkMarshal.ThrowHResult(_device.CreatePixelShader(p, (nuint)reducePs.Length, (ID3D11ClassLinkage*)null, _reducePs.GetAddressOf()));
    }

    private void CreateParticleBuffer()
    {
        var particles = new Particle[MaxParticles];
        for (int i = 0; i < MaxParticles; i++)
            particles[i] = new Particle
            {
                Pos = new Vector2((float)_rng.NextDouble(), (float)_rng.NextDouble()),
                Age = (float)_rng.NextDouble() * 2f,
                MaxAge = 1f + (float)_rng.NextDouble() * 2f,
                Seed = (float)_rng.NextDouble(),
                Pad = 0,
            };

        var desc = new BufferDesc
        {
            ByteWidth = (uint)(MaxParticles * sizeof(Particle)),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.ShaderResource | BindFlag.UnorderedAccess),
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = (uint)sizeof(Particle),
        };
        fixed (Particle* pData = particles)
        {
            var init = new SubresourceData { PSysMem = pData };
            SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, &init, _particleBuffer.GetAddressOf()));
        }
        var uav = new UnorderedAccessViewDesc { Format = Format.FormatUnknown, ViewDimension = UavDimension.Buffer };
        uav.Anonymous.Buffer = new BufferUav { FirstElement = 0, NumElements = MaxParticles, Flags = 0 };
        SilkMarshal.ThrowHResult(_device.CreateUnorderedAccessView((ID3D11Resource*)_particleBuffer.Handle, &uav, _particleUav.GetAddressOf()));
        var srv = new ShaderResourceViewDesc { Format = Format.FormatUnknown, ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer };
        srv.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = MaxParticles };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_particleBuffer.Handle, &srv, _particleSrv.GetAddressOf()));
    }

    private void CreateTileBuffers()
    {
        var vdesc = new BufferDesc
        {
            ByteWidth = (uint)(_tileVerts.Length * sizeof(Vector2)),
            Usage = Usage.Immutable,
            BindFlags = (uint)BindFlag.ShaderResource,
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = (uint)sizeof(Vector2),
        };
        fixed (Vector2* pv = _tileVerts)
        {
            var init = new SubresourceData { PSysMem = pv };
            SilkMarshal.ThrowHResult(_device.CreateBuffer(&vdesc, &init, _tileVertsBuffer.GetAddressOf()));
        }
        var vsrv = new ShaderResourceViewDesc { Format = Format.FormatUnknown, ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer };
        vsrv.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = (uint)_tileVerts.Length };
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)_tileVertsBuffer.Handle, &vsrv, _tileVertsSrv.GetAddressOf()));

        _tilePBuffer = CreateDynamicFloatBuffer(_tileCount, out _tilePSrv);
        _tileCdfBuffer = CreateDynamicFloatBuffer(_tileCount, out _tileCdfSrv);
        _tileGhostBuffer = CreateDynamicFloatBuffer(_tileCount, out _tileGhostSrv);
    }

    private ComPtr<ID3D11Buffer> CreateDynamicFloatBuffer(int count, out ComPtr<ID3D11ShaderResourceView> srv)
    {
        ComPtr<ID3D11Buffer> buf = default;
        var desc = new BufferDesc
        {
            ByteWidth = (uint)(count * sizeof(float)),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ShaderResource,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
            MiscFlags = (uint)ResourceMiscFlag.BufferStructured,
            StructureByteStride = sizeof(float),
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, (SubresourceData*)null, buf.GetAddressOf()));
        var s = new ShaderResourceViewDesc { Format = Format.FormatUnknown, ViewDimension = D3DSrvDimension.D3D11SrvDimensionBuffer };
        s.Anonymous.Buffer = new BufferSrv { FirstElement = 0, NumElements = (uint)count };
        ComPtr<ID3D11ShaderResourceView> sv = default;
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)buf.Handle, &s, sv.GetAddressOf()));
        srv = sv;
        return buf;
    }

    private void UploadFloatBuffer(ComPtr<ID3D11Buffer> buf, float[] data)
    {
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)buf.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        fixed (float* src = data)
            System.Buffer.MemoryCopy(src, mapped.PData, data.Length * sizeof(float), data.Length * sizeof(float));
        _context.Unmap((ID3D11Resource*)buf.Handle, 0);
    }

    private void CreateConstantBuffer()
    {
        var desc = new BufferDesc
        {
            ByteWidth = (uint)sizeof(SimParams),
            Usage = Usage.Dynamic,
            BindFlags = (uint)BindFlag.ConstantBuffer,
            CPUAccessFlags = (uint)CpuAccessFlag.Write,
        };
        SilkMarshal.ThrowHResult(_device.CreateBuffer(&desc, (SubresourceData*)null, _cb.GetAddressOf()));
    }

    private void CreateStates()
    {
        var additive = new BlendDesc();
        additive.RenderTarget[0].BlendEnable = 1;
        additive.RenderTarget[0].SrcBlend = Blend.One;
        additive.RenderTarget[0].DestBlend = Blend.One;
        additive.RenderTarget[0].BlendOp = BlendOp.Add;
        additive.RenderTarget[0].SrcBlendAlpha = Blend.One;
        additive.RenderTarget[0].DestBlendAlpha = Blend.One;
        additive.RenderTarget[0].BlendOpAlpha = BlendOp.Add;
        additive.RenderTarget[0].RenderTargetWriteMask = (byte)ColorWriteEnable.All;
        SilkMarshal.ThrowHResult(_device.CreateBlendState(&additive, _additiveBlend.GetAddressOf()));

        var alpha = new BlendDesc();
        alpha.RenderTarget[0].BlendEnable = 1;
        alpha.RenderTarget[0].SrcBlend = Blend.SrcAlpha;
        alpha.RenderTarget[0].DestBlend = Blend.InvSrcAlpha;
        alpha.RenderTarget[0].BlendOp = BlendOp.Add;
        alpha.RenderTarget[0].SrcBlendAlpha = Blend.One;
        alpha.RenderTarget[0].DestBlendAlpha = Blend.InvSrcAlpha;
        alpha.RenderTarget[0].BlendOpAlpha = BlendOp.Add;
        alpha.RenderTarget[0].RenderTargetWriteMask = (byte)ColorWriteEnable.All;
        SilkMarshal.ThrowHResult(_device.CreateBlendState(&alpha, _alphaBlend.GetAddressOf()));

        var samp = new SamplerDesc
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            ComparisonFunc = ComparisonFunc.Never,
            MaxLOD = float.MaxValue,
        };
        SilkMarshal.ThrowHResult(_device.CreateSamplerState(&samp, _sampler.GetAddressOf()));
    }

    private ComPtr<ID3D11Texture2D> CreateTarget(int w, int h, Format fmt, out ComPtr<ID3D11RenderTargetView> rtv, out ComPtr<ID3D11ShaderResourceView> srv)
    {
        ComPtr<ID3D11Texture2D> tex = default;
        var desc = new Texture2DDesc
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = fmt,
            SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Default,
            BindFlags = (uint)(BindFlag.RenderTarget | BindFlag.ShaderResource),
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(&desc, (SubresourceData*)null, tex.GetAddressOf()));
        ComPtr<ID3D11RenderTargetView> r = default;
        SilkMarshal.ThrowHResult(_device.CreateRenderTargetView((ID3D11Resource*)tex.Handle, (RenderTargetViewDesc*)null, r.GetAddressOf()));
        rtv = r;
        ComPtr<ID3D11ShaderResourceView> s = default;
        SilkMarshal.ThrowHResult(_device.CreateShaderResourceView((ID3D11Resource*)tex.Handle, (ShaderResourceViewDesc*)null, s.GetAddressOf()));
        srv = s;
        return tex;
    }

    public void Resize(GpuContext ctx) => CreateSizedResources(ctx);

    private void CreateSizedResources(GpuContext ctx)
    {
        DisposeTarget(ref _trailTexA, ref _trailRtvA, ref _trailSrvA);
        DisposeTarget(ref _trailTexB, ref _trailRtvB, ref _trailSrvB);
        DisposeTarget(ref _maskTex, ref _maskRtv, ref _maskSrv);
        DisposeTarget(ref _screenTex, ref _screenRtv, ref _screenSrv);
        DisposeTarget(ref _bloomTexA, ref _bloomRtvA, ref _bloomSrvA);
        DisposeTarget(ref _bloomTexB, ref _bloomRtvB, ref _bloomSrvB);

        _trailTexA = CreateTarget(WorldSize, WorldSize, Format.FormatR16Float, out _trailRtvA, out _trailSrvA);
        _trailTexB = CreateTarget(WorldSize, WorldSize, Format.FormatR16Float, out _trailRtvB, out _trailSrvB);
        _maskTex = CreateTarget(WorldSize, WorldSize, Format.FormatR16Float, out _maskRtv, out _maskSrv);
        _screenTex = CreateTarget(ctx.Width, ctx.Height, Format.FormatR16G16B16A16Float, out _screenRtv, out _screenSrv);
        _texWidth = ctx.Width; _texHeight = ctx.Height;
        _bloomWidth = Math.Max(1, (ctx.Width + 1) / 2);
        _bloomHeight = Math.Max(1, (ctx.Height + 1) / 2);
        _bloomTexA = CreateTarget(_bloomWidth, _bloomHeight, Format.FormatR16G16B16A16Float, out _bloomRtvA, out _bloomSrvA);
        _bloomTexB = CreateTarget(_bloomWidth, _bloomHeight, Format.FormatR16G16B16A16Float, out _bloomRtvB, out _bloomSrvB);
        _readIsA = true;
        _clearTrails = true;
    }

    private void DisposeTarget(ref ComPtr<ID3D11Texture2D> tex, ref ComPtr<ID3D11RenderTargetView> rtv, ref ComPtr<ID3D11ShaderResourceView> srv)
    {
        srv.Dispose(); srv = default;
        rtv.Dispose(); rtv = default;
        tex.Dispose(); tex = default;
    }

    private void CreateReduceResources()
    {
        _reduceTex = CreateTarget(ReduceSize, ReduceSize, Format.FormatR32Float, out _reduceRtv, out _reduceSrv);
        var sdesc = new Texture2DDesc
        {
            Width = ReduceSize, Height = ReduceSize, MipLevels = 1, ArraySize = 1,
            Format = Format.FormatR32Float, SampleDesc = new SampleDesc(1, 0),
            Usage = Usage.Staging, BindFlags = 0, CPUAccessFlags = (uint)CpuAccessFlag.Read,
        };
        SilkMarshal.ThrowHResult(_device.CreateTexture2D(&sdesc, (SubresourceData*)null, _stagingTex.GetAddressOf()));
    }

    // Downsample the trail and read it back so the lifecycle can 'feel' the flow.
    private void ReadTrailBrightness(ID3D11ShaderResourceView* trail)
    {
        SetViewport(ReduceSize, ReduceSize);
        ID3D11RenderTargetView* rtv = _reduceRtv.Handle;
        _context.OMSetRenderTargets(1, &rtv, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_reducePs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        _context.PSSetShaderResources(0, 1, &trail);
        _context.Draw(3, 0);
        ID3D11ShaderResourceView* nullSrv = null;
        _context.PSSetShaderResources(0, 1, &nullSrv);

        _context.CopyResource((ID3D11Resource*)_stagingTex.Handle, (ID3D11Resource*)_reduceTex.Handle);
        MappedSubresource m = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_stagingTex.Handle, 0, Map.Read, 0, ref m));
        for (int y = 0; y < ReduceSize; y++)
        {
            float* frow = (float*)((byte*)m.PData + y * (int)m.RowPitch);
            for (int x = 0; x < ReduceSize; x++) _reduceData[y * ReduceSize + x] = frow[x];
        }
        _context.Unmap((ID3D11Resource*)_stagingTex.Handle, 0);
    }

    private float TileBrightness(int t)
    {
        Vector2 c = _tileCentroid[t];
        int px = Math.Clamp((int)(c.X * ReduceSize), 0, ReduceSize - 1);
        int py = Math.Clamp((int)(c.Y * ReduceSize), 0, ReduceSize - 1);
        float s = 0; int n = 0;
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                int x = Math.Clamp(px + dx, 0, ReduceSize - 1), y = Math.Clamp(py + dy, 0, ReduceSize - 1);
                s += _reduceData[y * ReduceSize + x]; n++;
            }
        return s / n;
    }

    public void Render(GpuContext ctx, FrameInfo frame)
    {
        if (_clearTrails)
        {
            float* black = stackalloc float[4] { 0, 0, 0, 0 };
            _context.ClearRenderTargetView(_trailRtvA, black);
            _context.ClearRenderTargetView(_trailRtvB, black);
            _clearTrails = false;
        }

        float t = (float)frame.TotalSeconds;
        float dt = (float)Math.Clamp(frame.DeltaSeconds, 0, 1.0 / 20);
        if (_seeded && t >= _nextGhostRefresh)
        {
            ID3D11ShaderResourceView* lastTrail = _readIsA ? _trailSrvA.Handle : _trailSrvB.Handle;
            ReadTrailBrightness(lastTrail);
            RefreshGhostCandidates();
            _nextGhostRefresh = t + GhostRefreshInterval;
        }
        UpdateLifecycle(t, dt);
        UpdateGhosts(dt);
        UploadFloatBuffer(_tilePBuffer, _tileP);
        UploadFloatBuffer(_tileCdfBuffer, _tileCdf);
        UploadFloatBuffer(_tileGhostBuffer, _tileGhostDisplay);
        UpdateConstants(ctx, t, dt);

        ID3D11Buffer* cb = _cb.Handle;
        _context.CSSetConstantBuffers(0, 1, &cb);
        _context.VSSetConstantBuffers(0, 1, &cb);
        _context.PSSetConstantBuffers(0, 1, &cb);

        ID3D11ShaderResourceView* trailRead = _readIsA ? _trailSrvA.Handle : _trailSrvB.Handle;
        ID3D11RenderTargetView* trailWriteRtv = _readIsA ? _trailRtvB.Handle : _trailRtvA.Handle;
        ID3D11ShaderResourceView* trailWriteSrv = _readIsA ? _trailSrvB.Handle : _trailSrvA.Handle;

        MoveParticles();
        RenderMask();

        SetViewport(WorldSize, WorldSize);
        FadeTrail(trailWriteRtv, trailRead);
        Deposit(trailWriteRtv);

        SetViewport(_texWidth, _texHeight);
        Colorize(trailWriteSrv);
        Bloom();
        SetViewport(_texWidth, _texHeight);
        Composite(ctx);
        DrawGhosts(ctx);
        if (_borderMode != 0)
            DrawBorders(ctx);

        _readIsA = !_readIsA;
    }

    private void UpdateConstants(GpuContext ctx, float t, float dt)
    {
        var camCenter = new Vector2(0.5f + 0.05f * MathF.Sin(t * 0.08f), 0.5f + 0.025f * MathF.Sin(t * 0.06f));
        float camZoom = 1.03f + 0.05f * MathF.Sin(t * 0.045f);

        var sp = new SimParams
        {
            Res = new Vector2(ctx.Width, ctx.Height),
            Time = t,
            Dt = dt,
            ParticleCount = (uint)_activeCount,
            TileCount = (uint)_tileCount,
            CdfTotal = _cdfTotal,
            NoiseScale = 3.0f,
            FieldDrift = 0.03f,
            Speed = _speed,
            TrailFade = _trailFade,
            DepositAmount = _deposit,
            TrailGain = 0.15f,
            Exposure = _exposure,
            BloomStrength = 0.85f,
            BloomThreshold = 0.5f,
            ColorMode = (uint)_colorMode,
            Inset = 0.90f,
            CamCenter = camCenter,
            CamZoom = camZoom,
            BorderMode = (uint)_borderMode,
            TileFill = _tileFill,
        };
        MappedSubresource mapped = default;
        SilkMarshal.ThrowHResult(_context.Map((ID3D11Resource*)_cb.Handle, 0, Map.WriteDiscard, 0, ref mapped));
        *(SimParams*)mapped.PData = sp;
        _context.Unmap((ID3D11Resource*)_cb.Handle, 0);
    }

    private void SetViewport(int w, int h)
    {
        var vp = new Viewport(0, 0, w, h, 0, 1);
        _context.RSSetViewports(1, &vp);
    }

    private void MoveParticles()
    {
        ID3D11UnorderedAccessView* uav = _particleUav.Handle;
        var srvs = stackalloc ID3D11ShaderResourceView*[2] { _tileVertsSrv.Handle, _tileCdfSrv.Handle };
        _context.CSSetShader(_moveCs, (ID3D11ClassInstance**)null, 0);
        _context.CSSetShaderResources(0, 2, srvs);
        _context.CSSetUnorderedAccessViews(0, 1, &uav, (uint*)null);
        _context.Dispatch((uint)((_activeCount + ThreadGroupSize - 1) / ThreadGroupSize), 1, 1);

        ID3D11UnorderedAccessView* nullUav = null;
        var nullSrvs = stackalloc ID3D11ShaderResourceView*[2] { null, null };
        _context.CSSetUnorderedAccessViews(0, 1, &nullUav, (uint*)null);
        _context.CSSetShaderResources(0, 2, nullSrvs);
        _context.CSSetShader((ID3D11ComputeShader*)null, (ID3D11ClassInstance**)null, 0);
    }

    private void RenderMask()
    {
        SetViewport(WorldSize, WorldSize);
        float* black = stackalloc float[4] { 0, 0, 0, 0 };
        _context.ClearRenderTargetView(_maskRtv, black);

        ID3D11RenderTargetView* rtv = _maskRtv.Handle;
        _context.OMSetRenderTargets(1, &rtv, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_maskVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_maskPs, (ID3D11ClassInstance**)null, 0);
        var srvs = stackalloc ID3D11ShaderResourceView*[2] { _tileVertsSrv.Handle, _tilePSrv.Handle };
        _context.VSSetShaderResources(0, 2, srvs);
        _context.Draw((uint)(_tileCount * 6), 0);

        var nullSrvs = stackalloc ID3D11ShaderResourceView*[2] { null, null };
        _context.VSSetShaderResources(0, 2, nullSrvs);
    }

    private void FadeTrail(ID3D11RenderTargetView* target, ID3D11ShaderResourceView* source)
    {
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        FullscreenPass(_fadePs, target, source);
    }

    private void Deposit(ID3D11RenderTargetView* target)
    {
        _context.OMSetRenderTargets(1, &target, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState(_additiveBlend, (float*)null, 0xffffffff);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyPointlist);
        _context.VSSetShader(_splatVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_splatPs, (ID3D11ClassInstance**)null, 0);
        var srvs = stackalloc ID3D11ShaderResourceView*[2] { _particleSrv.Handle, _maskSrv.Handle };
        _context.VSSetShaderResources(0, 2, srvs);
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.VSSetSamplers(0, 1, &samp);
        _context.Draw((uint)_activeCount, 0);

        var nullSrvs = stackalloc ID3D11ShaderResourceView*[2] { null, null };
        _context.VSSetShaderResources(0, 2, nullSrvs);
    }

    private void Colorize(ID3D11ShaderResourceView* trailSource)
    {
        ID3D11RenderTargetView* rtv = _screenRtv.Handle;
        _context.OMSetRenderTargets(1, &rtv, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_colorizePs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        var srvs = stackalloc ID3D11ShaderResourceView*[2] { trailSource, _maskSrv.Handle };
        _context.PSSetShaderResources(0, 2, srvs);
        _context.Draw(3, 0);
        var nullSrvs = stackalloc ID3D11ShaderResourceView*[2] { null, null };
        _context.PSSetShaderResources(0, 2, nullSrvs);
    }

    private void Bloom()
    {
        SetViewport(_bloomWidth, _bloomHeight);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        FullscreenPass(_brightPs, _bloomRtvA.Handle, _screenSrv.Handle);
        FullscreenPass(_blurHPs, _bloomRtvB.Handle, _bloomSrvA.Handle);
        FullscreenPass(_blurVPs, _bloomRtvA.Handle, _bloomSrvB.Handle);
    }

    private void FullscreenPass(ComPtr<ID3D11PixelShader> ps, ID3D11RenderTargetView* target, ID3D11ShaderResourceView* source)
    {
        _context.OMSetRenderTargets(1, &target, (ID3D11DepthStencilView*)null);
        _context.PSSetShader(ps, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShaderResources(0, 1, &source);
        _context.Draw(3, 0);
        ID3D11ShaderResourceView* nullSrv = null;
        _context.PSSetShaderResources(0, 1, &nullSrv);
    }

    private void Composite(GpuContext ctx)
    {
        ID3D11RenderTargetView* backbuffer = ctx.BackbufferRtv.Handle;
        _context.OMSetRenderTargets(1, &backbuffer, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState((ID3D11BlendState*)null, (float*)null, 0xffffffff);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_fullscreenVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_tonemapPs, (ID3D11ClassInstance**)null, 0);
        var srvs = stackalloc ID3D11ShaderResourceView*[2] { _screenSrv.Handle, _bloomSrvA.Handle };
        _context.PSSetShaderResources(0, 2, srvs);
        ID3D11SamplerState* samp = _sampler.Handle;
        _context.PSSetSamplers(0, 1, &samp);
        _context.Draw(3, 0);
        var nullSrvs = stackalloc ID3D11ShaderResourceView*[2] { null, null };
        _context.PSSetShaderResources(0, 2, nullSrvs);
    }

    // Translucent silhouettes of the tiles that may be born (+) or shed (-) next event.
    private void DrawGhosts(GpuContext ctx)
    {
        ID3D11RenderTargetView* backbuffer = ctx.BackbufferRtv.Handle;
        _context.OMSetRenderTargets(1, &backbuffer, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState(_alphaBlend, (float*)null, 0xffffffff);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);
        _context.VSSetShader(_ghostVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_ghostPs, (ID3D11ClassInstance**)null, 0);
        var srvs = stackalloc ID3D11ShaderResourceView*[2] { _tileVertsSrv.Handle, _tileGhostSrv.Handle };
        _context.VSSetShaderResources(0, 2, srvs);
        _context.Draw((uint)(_tileCount * 6), 0);
        var nullSrvs = stackalloc ID3D11ShaderResourceView*[2] { null, null };
        _context.VSSetShaderResources(0, 2, nullSrvs);
    }

    private void DrawBorders(GpuContext ctx)
    {
        ID3D11RenderTargetView* backbuffer = ctx.BackbufferRtv.Handle;
        _context.OMSetRenderTargets(1, &backbuffer, (ID3D11DepthStencilView*)null);
        _context.OMSetBlendState(_alphaBlend, (float*)null, 0xffffffff);
        _context.IASetInputLayout((ID3D11InputLayout*)null);
        _context.IASetPrimitiveTopology(D3DPrimitiveTopology.D3DPrimitiveTopologyLinelist);
        _context.VSSetShader(_borderVs, (ID3D11ClassInstance**)null, 0);
        _context.PSSetShader(_borderPs, (ID3D11ClassInstance**)null, 0);
        var srvs = stackalloc ID3D11ShaderResourceView*[2] { _tileVertsSrv.Handle, _tilePSrv.Handle };
        _context.VSSetShaderResources(0, 2, srvs);
        _context.Draw((uint)(_tileCount * 8), 0);
        var nullSrvs = stackalloc ID3D11ShaderResourceView*[2] { null, null };
        _context.VSSetShaderResources(0, 2, nullSrvs);
    }

    public void Dispose()
    {
        DisposeTarget(ref _bloomTexB, ref _bloomRtvB, ref _bloomSrvB);
        DisposeTarget(ref _bloomTexA, ref _bloomRtvA, ref _bloomSrvA);
        DisposeTarget(ref _screenTex, ref _screenRtv, ref _screenSrv);
        DisposeTarget(ref _maskTex, ref _maskRtv, ref _maskSrv);
        DisposeTarget(ref _trailTexB, ref _trailRtvB, ref _trailSrvB);
        DisposeTarget(ref _trailTexA, ref _trailRtvA, ref _trailSrvA);
        _sampler.Dispose(); _alphaBlend.Dispose(); _additiveBlend.Dispose();
        _reducePs.Dispose();
        _stagingTex.Dispose();
        DisposeTarget(ref _reduceTex, ref _reduceRtv, ref _reduceSrv);
        _tileGhostSrv.Dispose(); _tileGhostBuffer.Dispose();
        _tileCdfSrv.Dispose(); _tileCdfBuffer.Dispose();
        _tilePSrv.Dispose(); _tilePBuffer.Dispose();
        _tileVertsSrv.Dispose(); _tileVertsBuffer.Dispose();
        _cb.Dispose();
        _particleSrv.Dispose(); _particleUav.Dispose(); _particleBuffer.Dispose();
        _tonemapPs.Dispose(); _blurVPs.Dispose(); _blurHPs.Dispose(); _brightPs.Dispose();
        _ghostPs.Dispose(); _borderPs.Dispose(); _colorizePs.Dispose(); _splatPs.Dispose(); _fadePs.Dispose(); _maskPs.Dispose();
        _ghostVs.Dispose(); _borderVs.Dispose(); _splatVs.Dispose(); _maskVs.Dispose(); _fullscreenVs.Dispose(); _moveCs.Dispose();
    }

    private const string ShaderSource = """
        cbuffer CB : register(b0)
        {
            float2 Res;
            float Time;
            float Dt;
            uint ParticleCount;
            uint TileCount;
            float CdfTotal;
            float NoiseScale;
            float FieldDrift;
            float Speed;
            float TrailFade;
            float DepositAmount;
            float TrailGain;
            float Exposure;
            float BloomStrength;
            float BloomThreshold;
            uint ColorMode;
            float Inset;
            float2 CamCenter;
            float CamZoom;
            uint BorderMode;
            float TileFill;
            float Pad;
        };

        struct Particle { float2 pos; float age; float maxAge; float seed; float _p; };

        RWStructuredBuffer<Particle> ParticlesRW : register(u0);
        StructuredBuffer<Particle> Particles : register(t0);
        StructuredBuffer<float2> TileVerts : register(t0);
        StructuredBuffer<float> TileCdf : register(t1);
        StructuredBuffer<float> TileP : register(t1);
        Texture2D Tex0 : register(t0);
        Texture2D MaskTex : register(t1);
        Texture2D Tex1 : register(t1);
        StructuredBuffer<float> TileGhost : register(t1);
        SamplerState Samp : register(s0);

        float hashU(uint n)
        {
            n = (n << 13) ^ n;
            n = n * (n * n * 15731u + 789221u) + 1376312589u;
            return (n & 0x7fffffffu) / 2147483647.0;
        }

        float hash21(float2 p) { p = frac(p * float2(123.34, 345.45)); p += dot(p, p + 34.345); return frac(p.x * p.y); }
        float vnoise(float2 p)
        {
            float2 i = floor(p), f = frac(p);
            float2 u = f * f * (3.0 - 2.0 * f);
            float a = hash21(i), b = hash21(i + float2(1, 0)), c = hash21(i + float2(0, 1)), d = hash21(i + float2(1, 1));
            return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
        }
        float fbm(float2 p) { float s = 0, a = 0.5; [unroll] for (int k = 0; k < 3; k++) { s += a * vnoise(p); p *= 2.0; a *= 0.5; } return s; }
        float2 curl(float2 p)
        {
            float e = 0.01;
            float n1 = fbm(p + float2(0, e)), n2 = fbm(p - float2(0, e));
            float n3 = fbm(p + float2(e, 0)), n4 = fbm(p - float2(e, 0));
            return float2(n1 - n2, -(n3 - n4)) / (2.0 * e);
        }

        float2 respawn(uint i, float t)
        {
            if (CdfTotal < 1e-6) return float2(-1, -1);
            float u = hashU(i * 747796405u + (uint)(t * 60.0)) * CdfTotal;
            uint lo = 0, hi = TileCount - 1;
            [loop] while (lo < hi)
            {
                uint mid = (lo + hi) >> 1;
                if (TileCdf[mid] > u) hi = mid; else lo = mid + 1;
            }
            uint tile = lo;
            float2 c0 = TileVerts[tile * 4 + 0];
            float2 c1 = TileVerts[tile * 4 + 1];
            float2 c2 = TileVerts[tile * 4 + 2];
            float2 c3 = TileVerts[tile * 4 + 3];
            // pick one of the two sub-triangles (0,1,2) or (0,2,3), 50/50
            float pick = hashU(i * 2246822519u + (uint)(t * 51.0));
            float2 A = c0, B, C;
            if (pick < 0.5) { B = c1; C = c2; } else { B = c2; C = c3; }
            float r1 = hashU(i * 2654435761u + (uint)(t * 97.0));
            float r2 = hashU(i * 40503u + (uint)(t * 131.0));
            float su = sqrt(r1);
            return A * (1.0 - su) + B * (su * (1.0 - r2)) + C * (su * r2);
        }

        [numthreads(256, 1, 1)]
        void MoveCS(uint3 tid : SV_DispatchThreadID)
        {
            uint i = tid.x;
            if (i >= ParticleCount) return;
            Particle p = ParticlesRW[i];
            float2 v = curl(p.pos * NoiseScale + FieldDrift * Time);
            float len = length(v);
            float2 dir = len > 1e-6 ? v / len : float2(1, 0);
            p.pos += dir * Speed * Dt;
            p.age += Dt;
            bool dead = p.age > p.maxAge || p.pos.x < 0.0 || p.pos.x > 1.0 || p.pos.y < 0.0 || p.pos.y > 1.0;
            if (dead)
            {
                p.pos = respawn(i, Time);
                p.age = 0.0;
                p.maxAge = 1.0 + 2.0 * hashU(i * 22695477u + (uint)(Time * 13.0));
                p.seed = frac(p.seed + 0.618);
            }
            ParticlesRW[i] = p;
        }

        // ---- P-mask: rhombus tiles (2 triangles), inset toward centroid ----
        struct MaskOut { float4 pos : SV_Position; float p : COLOR0; };
        static const uint TRIIDX[6] = { 0, 1, 2, 0, 2, 3 };
        MaskOut MaskVS(uint vid : SV_VertexID)
        {
            uint tile = vid / 6u;
            uint corner = TRIIDX[vid % 6u];
            float2 v = TileVerts[tile * 4u + corner];
            float2 cen = (TileVerts[tile * 4u] + TileVerts[tile * 4u + 1u] + TileVerts[tile * 4u + 2u] + TileVerts[tile * 4u + 3u]) * 0.25;
            float2 pos = lerp(cen, v, Inset);
            MaskOut o;
            o.pos = float4(pos.x * 2.0 - 1.0, 1.0 - pos.y * 2.0, 0, 1);
            o.p = TileP[tile];
            return o;
        }
        float4 MaskPS(MaskOut i) : SV_Target { return float4(i.p, 0, 0, 1); }

        struct FSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
        FSOut FullscreenVS(uint vid : SV_VertexID)
        {
            FSOut o;
            o.uv = float2((vid << 1) & 2, vid & 2);
            o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }

        float4 FadePS(FSOut i) : SV_Target
        {
            float c = max(Tex0.SampleLevel(Samp, i.uv, 0).r, 0.0);
            return float4(c * (1.0 - TrailFade), 0, 0, 1);
        }

        struct SplatOut { float4 pos : SV_Position; float amt : COLOR0; };
        SplatOut SplatVS(uint vid : SV_VertexID)
        {
            Particle p = Particles[vid];
            float pmask = MaskTex.SampleLevel(Samp, p.pos, 0).r;
            float life = saturate(1.0 - p.age / max(p.maxAge, 0.001)) * saturate(p.age * 6.0);
            SplatOut o;
            o.pos = float4(p.pos.x * 2.0 - 1.0, 1.0 - p.pos.y * 2.0, 0, 1);
            o.amt = DepositAmount * pmask * life;
            return o;
        }
        float4 SplatPS(SplatOut i) : SV_Target { return float4(i.amt, 0, 0, 1); }

        // World is square; letterbox it into a centred square of the window.
        float2 aspectScale() { return Res.x >= Res.y ? float2(Res.x / Res.y, 1.0) : float2(1.0, Res.y / Res.x); }
        float2 screenToWorld(float2 s) { return (s - 0.5) * aspectScale() / CamZoom + CamCenter; }
        float2 worldToScreen(float2 w) { return (w - CamCenter) * CamZoom / aspectScale() + 0.5; }

        float3 hsv2rgb(float3 c)
        {
            float3 rgb = clamp(abs(fmod(c.x * 6.0 + float3(0, 4, 2), 6.0) - 3.0) - 1.0, 0.0, 1.0);
            rgb = rgb * rgb * (3.0 - 2.0 * rgb);
            return c.z * lerp(float3(1, 1, 1), rgb, c.y);
        }
        float3 palette(uint mode, float t)
        {
            if (mode == 0) return lerp(float3(0.02, 0.008, 0.03), lerp(float3(0.9, 0.28, 0.05), float3(1.0, 0.95, 0.75), smoothstep(0.55, 1.0, t)), smoothstep(0.0, 0.55, t));
            if (mode == 1) return lerp(float3(0.01, 0.02, 0.05), lerp(float3(0.10, 0.45, 0.95), float3(0.85, 0.95, 1.0), smoothstep(0.55, 1.0, t)), smoothstep(0.0, 0.55, t));
            if (mode == 2) return hsv2rgb(float3(frac(0.62 + t * 0.6), 0.8, saturate(t * 1.2)));
            return lerp(float3(0.01, 0.03, 0.03), lerp(float3(0.05, 0.6, 0.45), float3(0.85, 1.0, 0.7), smoothstep(0.55, 1.0, t)), smoothstep(0.0, 0.55, t));
        }

        float4 ColorizePS(FSOut i) : SV_Target
        {
            float2 w = screenToWorld(i.uv);
            bool inb = !(w.x < 0.0 || w.x > 1.0 || w.y < 0.0 || w.y > 1.0);
            float raw = inb ? Tex0.SampleLevel(Samp, w, 0).r : 0.0;
            float pmask = inb ? Tex1.SampleLevel(Samp, w, 0).r : 0.0;
            float t = saturate(raw * TrailGain);
            float3 col = palette(ColorMode, t) * (0.3 + 1.9 * t);
            col += float3(0.62, 0.62, 0.68) * (TileFill * pmask);   // faint fill marks live tiles
            return float4(col, 1.0);
        }

        // ---- Borders: rhombus outlines, brightness follows tile P ----
        struct BorderOut { float4 pos : SV_Position; float p : COLOR0; };
        static const uint EDGE[8] = { 0, 1, 1, 2, 2, 3, 3, 0 };
        BorderOut BorderVS(uint vid : SV_VertexID)
        {
            uint tile = vid / 8u;
            uint corner = EDGE[vid % 8u];
            float2 w = TileVerts[tile * 4u + corner];
            float2 s = worldToScreen(w);
            BorderOut o;
            o.pos = float4(s.x * 2.0 - 1.0, 1.0 - s.y * 2.0, 0, 1);
            o.p = TileP[tile];
            return o;
        }
        float4 BorderPS(BorderOut i) : SV_Target
        {
            float3 col = (BorderMode == 2) ? float3(0.2, 0.95, 0.85) : float3(0.6, 0.6, 0.66);
            float a = 0.55 * smoothstep(0.05, 0.5, i.p);
            return float4(col, a);
        }

        // ---- Ghost candidates: silhouettes of tiles that may be born (+) or shed (-) ----
        struct GhostOut { float4 pos : SV_Position; float w : COLOR0; float2 seed : COLOR1; };
        GhostOut GhostVS(uint vid : SV_VertexID)
        {
            uint tile = vid / 6u;
            uint corner = TRIIDX[vid % 6u];
            float2 v = TileVerts[tile * 4u + corner];
            float2 cen = (TileVerts[tile * 4u] + TileVerts[tile * 4u + 1u] + TileVerts[tile * 4u + 2u] + TileVerts[tile * 4u + 3u]) * 0.25;
            float2 world = lerp(cen, v, 0.80);
            float2 s = worldToScreen(world);
            GhostOut o;
            o.pos = float4(s.x * 2.0 - 1.0, 1.0 - s.y * 2.0, 0, 1);
            o.w = TileGhost[tile];
            o.seed = cen;
            return o;
        }
        float4 GhostPS(GhostOut i) : SV_Target
        {
            float w = i.w;
            if (abs(w) < 0.01) discard;
            float phase = frac(dot(i.seed, float2(12.9898, 78.233))) * 6.2831853;
            float pulse = 0.55 + 0.45 * sin(Time * 3.0 + phase);
            float3 born = float3(0.30, 1.0, 0.85);   // cyan-mint: may be created
            float3 shed = float3(1.0, 0.35, 0.5);    // rose: may be removed
            float3 col = w >= 0.0 ? born : shed;
            float a = (w >= 0.0 ? w * 0.42 : (-w) * 0.32) * pulse;
            return float4(col, a);
        }

        float4 BrightPS(FSOut i) : SV_Target
        {
            float3 c = max(Tex0.SampleLevel(Samp, i.uv, 0).rgb, 0.0);
            float luma = max(c.r, max(c.g, c.b));
            float knee = smoothstep(BloomThreshold, BloomThreshold * 2.0 + 0.001, luma);
            return float4(c * knee, 1.0);
        }
        float3 blur13(float2 uv, float2 dir)
        {
            float3 sum = Tex0.SampleLevel(Samp, uv, 0).rgb * 0.2270270270;
            float2 o1 = dir * 1.3846153846, o2 = dir * 3.2307692308;
            sum += Tex0.SampleLevel(Samp, uv + o1, 0).rgb * 0.3162162162;
            sum += Tex0.SampleLevel(Samp, uv - o1, 0).rgb * 0.3162162162;
            sum += Tex0.SampleLevel(Samp, uv + o2, 0).rgb * 0.0702702703;
            sum += Tex0.SampleLevel(Samp, uv - o2, 0).rgb * 0.0702702703;
            return sum;
        }
        float4 BlurHPS(FSOut i) : SV_Target { float2 t = 2.0 / Res; return float4(blur13(i.uv, float2(t.x, 0)), 1.0); }
        float4 BlurVPS(FSOut i) : SV_Target { float2 t = 2.0 / Res; return float4(blur13(i.uv, float2(0, t.y)), 1.0); }

        float4 TonemapPS(FSOut i) : SV_Target
        {
            float3 acc = max(Tex0.SampleLevel(Samp, i.uv, 0).rgb, 0.0);
            float3 bloom = max(Tex1.SampleLevel(Samp, i.uv, 0).rgb, 0.0);
            float3 hdr = (acc + bloom * BloomStrength) * Exposure;
            float3 mapped = 1.0 - exp(-hdr);
            mapped = pow(max(mapped, 0.0), 1.0 / 2.2);
            float2 q = i.uv - 0.5;
            float vig = smoothstep(0.95, 0.35, length(q));
            mapped *= lerp(0.85, 1.0, vig);
            return float4(mapped, 1.0);
        }

        // Downsample the trail to a low-res brightness map (read back to CPU).
        float4 ReducePS(FSOut i) : SV_Target
        {
            float s = 0.0;
            [unroll] for (int y = -1; y <= 2; y++)
                [unroll] for (int x = -1; x <= 2; x++)
                    s += Tex0.SampleLevel(Samp, i.uv + float2(x - 0.5, y - 0.5) * (1.0 / 300.0), 0).r;
            return float4(s / 16.0, 0, 0, 1);
        }
        """;
}
