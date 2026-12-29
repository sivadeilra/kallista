internal static class SoapBubbleShaders {
    public const string Source = @"
cbuffer SoapParams : register(b0) {
    row_major float4x4 ViewProj;
    float2 Resolution;
    float  Time;
    float  Dt;
    float3 CamRight;
    uint   ActiveRopes;
    float3 CamUp;
    uint   MoteCount;
    uint   Palette;
    float  FilmLuminance;
    float  Exposure;
    float  BloomStrength;
    float  SanctuaryRadius;
    float  ShimmerSpeed;
    float  CamDist;
    float  DomeWeight;
};

struct RopePoint {
    float4 PosAndStretch; // xyz = world pos, w = stretch
};

struct RopeMeta {
    float HarmonicHue;
    float BirthGlow;
    float Opacity;
    uint  Flags;
};

struct SpokeSeg {
    float4 PosA;
    float4 PosB;
    float4 Meta; // x = primeHue, y = glow, z = depthNorm, w = vis
};

struct FoamNode {
    float4 PosAndSize; // xyz = world pos, w = size
    float4 Meta;       // x = hue, y = glow, z = kind (0=origin, 1=spoke, 2=junction), w = vis
};

struct Mote {
    uint  RopeIdx;
    float U;
    float Speed;
    float Seed;
};

StructuredBuffer<RopePoint> RopePoints : register(t0);
StructuredBuffer<RopeMeta>  RopeMetas  : register(t1);
StructuredBuffer<SpokeSeg>  SpokeSegs  : register(t2);
StructuredBuffer<FoamNode>  FoamNodes  : register(t3);
StructuredBuffer<Mote>      MotesSrv   : register(t4);

RWStructuredBuffer<Mote>    MotesUav   : register(u0);

static const uint POINTS_PER_ROPE = 17;
static const uint ROPE_SUBDIVS    = 48;

uint HashU32(uint x) {
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

float Hash01(uint x) {
    return (HashU32(x) & 0x00ffffffu) / 16777216.0;
}

// Evaluate smooth Catmull-Rom point along rope r at parameter u in [0, 1]
float4 EvalRopeSpline(uint ropeIdx, float u, out float3 tangent) {
    float scaled = saturate(u) * (float)(POINTS_PER_ROPE - 1);
    int seg = min((int)floor(scaled), (int)POINTS_PER_ROPE - 2);
    float t = scaled - (float)seg;

    uint baseIdx = ropeIdx * POINTS_PER_ROPE;
    int i0 = max(seg - 1, 0);
    int i1 = seg;
    int i2 = min(seg + 1, (int)POINTS_PER_ROPE - 1);
    int i3 = min(seg + 2, (int)POINTS_PER_ROPE - 1);

    float4 p0 = RopePoints[baseIdx + (uint)i0].PosAndStretch;
    float4 p1 = RopePoints[baseIdx + (uint)i1].PosAndStretch;
    float4 p2 = RopePoints[baseIdx + (uint)i2].PosAndStretch;
    float4 p3 = RopePoints[baseIdx + (uint)i3].PosAndStretch;

    float t2 = t * t;
    float t3 = t2 * t;

    float4 pos = 0.5 * (
        (2.0 * p1) +
        (-p0 + p2) * t +
        (2.0 * p0 - 5.0 * p1 + 4.0 * p2 - p3) * t2 +
        (-p0 + 3.0 * p1 - 3.0 * p2 + p3) * t3);

    float3 deriv = 0.5 * (
        (-p0.xyz + p2.xyz) +
        (4.0 * p0.xyz - 10.0 * p1.xyz + 8.0 * p2.xyz - 2.0 * p3.xyz) * t +
        (-3.0 * p0.xyz + 9.0 * p1.xyz - 9.0 * p2.xyz + 3.0 * p3.xyz) * t2);

    float dLen = length(deriv);
    tangent = dLen > 1e-5 ? (deriv / dLen) : float3(1.0, 0.0, 0.0);
    return pos;
}

// Optical thin-film interference palette: maps optical path phase into soap-bubble fringes
float3 ThinFilmColor(float phase, float stretch, uint palette) {
    float p = frac(phase);
    if (palette == 0u) {
        // Iridescent Soap Film: Newton silver-blue -> champagne gold -> rose-opal -> peacock cyan
        float d = 1.65 + 2.35 * p + 0.35 * (stretch - 1.0);
        float3 wave = 0.5 + 0.5 * cos(6.2831853 * (d * float3(0.76, 0.91, 1.08) + float3(0.00, 0.08, 0.19)));
        float3 pearl = float3(0.74, 0.86, 0.98);
        return lerp(pearl, wave * float3(1.06, 0.98, 1.08), 0.72);
    }
    if (palette == 1u) {
        // Venetian Blown Glass: warm Murano amber, champagne, and deep cobalt-teal
        float3 c0 = float3(0.24, 0.64, 0.88);
        float3 c1 = float3(0.58, 0.86, 0.88);
        float3 c2 = float3(0.98, 0.78, 0.44);
        float3 c3 = float3(0.92, 0.52, 0.36);
        if (p < 0.33) return lerp(c0, c1, p / 0.33);
        if (p < 0.68) return lerp(c1, c2, (p - 0.33) / 0.35);
        return lerp(c2, c3, (p - 0.68) / 0.32);
    }
    if (palette == 2u) {
        // Bioluminescent Radiolaria: abyssal cyan, emerald, and electric periwinkle
        float3 c0 = float3(0.16, 0.74, 0.96);
        float3 c1 = float3(0.26, 0.94, 0.76);
        float3 c2 = float3(0.72, 0.88, 1.00);
        float3 c3 = float3(0.54, 0.52, 0.98);
        if (p < 0.35) return lerp(c0, c1, p / 0.35);
        if (p < 0.70) return lerp(c1, c2, (p - 0.35) / 0.35);
        return lerp(c2, c3, (p - 0.70) / 0.30);
    }
    // Monochrome Architectural Silver
    float lum = 0.76 + 0.24 * cos(6.2831853 * p);
    return float3(0.90, 0.93, 0.98) * lum;
}

// ============================================================================
// 1. Compute Shader: Iridescent convection motes drifting along live catenaries
// ============================================================================
[numthreads(256, 1, 1)]
void MoteSimCS(uint3 id : SV_DispatchThreadID) {
    uint idx = id.x;
    if (idx >= MoteCount) {
        return;
    }

    Mote m = MotesUav[idx];
    if (ActiveRopes == 0u) {
        m.RopeIdx = 0u;
        m.U = Hash01(idx * 747796405u + 1u);
        MotesUav[idx] = m;
        return;
    }

    if (m.RopeIdx >= ActiveRopes || m.Speed == 0.0) {
        uint h = HashU32(idx * 1664525u + (uint)(Time * 60.0) + 1013904223u);
        m.RopeIdx = h % ActiveRopes;
        m.U = Hash01(h ^ 0x9e3779b9u);
        float dir = ((h & 1u) == 0u) ? 1.0 : -1.0;
        m.Speed = dir * (0.09 + 0.18 * Hash01(h ^ 0x85ebca6bu));
        m.Seed = Hash01(h ^ 0xc2b2ae35u);
    }

    m.U += m.Speed * ShimmerSpeed * Dt;
    if (m.U > 1.0 || m.U < 0.0) {
        uint h = HashU32(idx * 2246822519u + (uint)(Time * 120.0));
        m.RopeIdx = h % ActiveRopes;
        m.U = (m.Speed > 0.0) ? 0.0 : 1.0;
    }

    MotesUav[idx] = m;
}

// ============================================================================
// 2. Catenary Soap-Film Ribbons (Smooth Catmull-Rom + Plateau Meniscus Flares)
// ============================================================================
struct RopeVSOut {
    float4 Pos   : SV_Position;
    float2 Local : TEXCOORD0; // x in [-1, 1] across width, y = u along rope [0, 1]
    float3 Color : TEXCOORD1;
    float  Alpha : TEXCOORD2;
};

static const float2 QuadCorners[6] = {
    float2(0.0, -1.0),
    float2(1.0, -1.0),
    float2(1.0,  1.0),
    float2(0.0, -1.0),
    float2(1.0,  1.0),
    float2(0.0,  1.0),
};

// ============================================================================
// 2a. Translucent Fresnel Soap-Bubble Membranes (World-Space Lunette Veil)
//     Spans the inflated crescent between baseline and curved meniscus,
//     brightest near the grazing rim (v -> 1) and vanishing to #000000 inside!
// ============================================================================
struct MembraneVSOut {
    float4 Pos   : SV_Position;
    float2 UV    : TEXCOORD0; // x = u along arch [0,1], y = v from inner fade (0) to rim (1)
    float3 Color : TEXCOORD1;
    float  Alpha : TEXCOORD2;
    float  Phase : TEXCOORD3;
};

MembraneVSOut MembraneVS(uint vid : SV_VertexID) {
    MembraneVSOut o = (MembraneVSOut)0;

    uint subIdx = vid / 6u;
    uint corner = vid % 6u;
    uint ropeIdx = subIdx / ROPE_SUBDIVS;
    uint segInRope = subIdx % ROPE_SUBDIVS;

    if (ropeIdx >= ActiveRopes) {
        o.Pos = float4(0.0, 0.0, 0.0, 0.0);
        return o;
    }

    RopeMeta meta = RopeMetas[ropeIdx];
    float2 qc = QuadCorners[corner];
    float v = qc.y * 0.5 + 0.5; // 0 = inner veil boundary, 1 = curved soap rim

    float u0 = (float)segInRope / (float)ROPE_SUBDIVS;
    float u1 = (float)(segInRope + 1u) / (float)ROPE_SUBDIVS;
    float u = lerp(u0, u1, qc.x);

    uint baseIdx = ropeIdx * POINTS_PER_ROPE;
    float3 anchorA = RopePoints[baseIdx].PosAndStretch.xyz;
    float3 anchorB = RopePoints[baseIdx + POINTS_PER_ROPE - 1u].PosAndStretch.xyz;

    float3 tanVec;
    float4 rimSample = EvalRopeSpline(ropeIdx, u, tanVec);
    float3 rimPos = rimSample.xyz;

    // Chord baseline pushed gently outside the origin core so wide wraps form clean crescent veils
    float3 chordPos = lerp(anchorA, anchorB, u);
    float chordR = length(chordPos.xy);
    if (chordR < 1.85 && chordR > 1e-4) {
        chordPos.xy *= (1.85 / chordR);
    }

    // Span 62% of the inflated lunette inward from the rim (fading smoothly to 0 at v=0 so no chord line ever shows!)
    float3 innerEdge = lerp(chordPos, rimPos, 0.36);
    float3 worldPos = lerp(innerEdge, rimPos, v);

    float4 clip = mul(float4(worldPos, 1.0), ViewProj);
    if (clip.w <= 0.01) {
        o.Pos = float4(0.0, 0.0, 0.0, 0.0);
        return o;
    }

    float degA = max(1.0, (float)(meta.Flags & 0xffu));
    float degB = max(1.0, (float)((meta.Flags >> 8) & 0xffu));
    float attenA = lerp(1.0 / pow(degA, 0.65), 1.0, smoothstep(0.0, 0.24, u));
    float attenB = lerp(1.0 / pow(degB, 0.65), 1.0, smoothstep(0.0, 0.24, 1.0 - u));
    float hubTaper = attenA * attenB;

    float relDepth = (clip.w - CamDist * 0.72) / max(1.0, CamDist * 0.46);
    float depthGain = lerp(1.0, lerp(1.25, 0.16, saturate(relDepth)), DomeWeight);

    float archBelly = sin(3.14159265 * saturate(u));
    float phase = meta.HarmonicHue + 0.12 * sin(u * 6.28318 - Time * 0.35 * ShimmerSpeed);
    float3 col = ThinFilmColor(phase, rimSample.w, Palette);
    col = lerp(col, float3(0.24, 0.48, 0.88), 0.42 * DomeWeight * saturate(relDepth));

    o.Pos = clip;
    o.UV = float2(u, v);
    o.Color = col;
    o.Alpha = FilmLuminance * meta.Opacity * hubTaper * depthGain * archBelly * (0.13 + 0.22 * meta.BirthGlow);
    o.Phase = phase;
    return o;
}

float4 MembranePS(MembraneVSOut i) : SV_Target {
    float u = i.UV.x;
    float v = saturate(i.UV.y);

    // Smooth Fresnel-like thin-film grazing reflectance: 0 at inner edge (v=0), shimmering band toward rim (v->1)
    float fresnel = v * v * smoothstep(0.0, 0.35, v);
    // Flowing Newton interference fringes across the soap film thickness!
    float fringePhase = i.Phase + (1.0 - v) * 0.55 + 0.06 * sin(u * 15.708 + Time * 0.45);
    float3 filmCol = ThinFilmColor(fringePhase, 1.0 + 0.3 * (1.0 - v), Palette);
    float val = fresnel * i.Alpha;
    return float4(filmCol * val, val);
}

// ============================================================================
// 2b. Crisp Catenary Soap-Film Rims
// ============================================================================
RopeVSOut RopeVS(uint vid : SV_VertexID) {
    RopeVSOut o = (RopeVSOut)0;

    uint subIdx = vid / 6u;
    uint corner = vid % 6u;
    uint ropeIdx = subIdx / ROPE_SUBDIVS;
    uint segInRope = subIdx % ROPE_SUBDIVS;

    if (ropeIdx >= ActiveRopes) {
        o.Pos = float4(0.0, 0.0, 0.0, 0.0);
        return o;
    }

    RopeMeta meta = RopeMetas[ropeIdx];
    float2 qc = QuadCorners[corner];

    float u0 = (float)segInRope / (float)ROPE_SUBDIVS;
    float u1 = (float)(segInRope + 1u) / (float)ROPE_SUBDIVS;
    float u = lerp(u0, u1, qc.x);

    float3 tan0;
    float3 tan1;
    float4 s0 = EvalRopeSpline(ropeIdx, u0, tan0);
    float4 s1 = EvalRopeSpline(ropeIdx, u1, tan1);

    float4 clip0 = mul(float4(s0.xyz, 1.0), ViewProj);
    float4 clip1 = mul(float4(s1.xyz, 1.0), ViewProj);
    if (clip0.w <= 0.01 || clip1.w <= 0.01) {
        o.Pos = float4(0.0, 0.0, 0.0, 0.0);
        return o;
    }

    float2 ndc0 = clip0.xy / clip0.w;
    float2 ndc1 = clip1.xy / clip1.w;
    float2 screen0 = ndc0 * 0.5 * Resolution;
    float2 screen1 = ndc1 * 0.5 * Resolution;
    float2 dirPx = screen1 - screen0;
    float segLenPx = length(dirPx);
    float2 unitDir = segLenPx > 1e-3 ? (dirPx / segLenPx) : float2(1.0, 0.0);
    float2 perpPx = float2(-unitDir.y, unitDir.x);

    float archBelly = sin(3.14159265 * saturate(u));
    float halfWidthPx = 1.45 * (1.0 + 0.55 * meta.BirthGlow);

    float4 clip = lerp(clip0, clip1, qc.x);
    float2 offsetNdc = (perpPx * (qc.y * halfWidthPx * 2.0)) / max(Resolution, float2(1.0, 1.0));
    clip.xy += offsetNdc * clip.w;

    float degA = max(1.0, (float)(meta.Flags & 0xffu));
    float degB = max(1.0, (float)((meta.Flags >> 8) & 0xffu));
    float attenA = lerp(1.0 / pow(degA, 0.65), 1.0, smoothstep(0.0, 0.22, u));
    float attenB = lerp(1.0 / pow(degB, 0.65), 1.0, smoothstep(0.0, 0.22, 1.0 - u));
    float hubTaper = attenA * attenB;

    float relDepth = (clip.w - CamDist * 0.72) / max(1.0, CamDist * 0.46);
    float depthGain = lerp(1.0, lerp(1.30, 0.20, saturate(relDepth)), DomeWeight);

    float stretch = lerp(s0.w, s1.w, qc.x);
    float shimmer = 0.08 * sin(u * 9.424778 - Time * 0.55 * ShimmerSpeed + meta.HarmonicHue * 6.28318);
    float3 col = ThinFilmColor(meta.HarmonicHue + shimmer + 0.16 * archBelly, stretch, Palette);
    col = lerp(col, float3(0.26, 0.48, 0.90), 0.45 * DomeWeight * saturate(relDepth));
    col = lerp(col, float3(1.00, 0.97, 0.90), 0.52 * saturate(meta.BirthGlow));

    o.Pos = clip;
    o.Local = float2(qc.y, archBelly);
    o.Color = col;
    o.Alpha = FilmLuminance * meta.Opacity * hubTaper * depthGain * (0.36 + 0.92 * meta.BirthGlow);
    return o;
}

float4 RopePS(RopeVSOut i) : SV_Target {
    float d = abs(i.Local.x);
    float core = exp(-d * d * 6.2);
    float rimHalo = 0.14 * exp(-d * d * 1.4);
    float intensity = (core + rimHalo) * i.Alpha;
    return float4(i.Color * intensity, intensity);
}

// ============================================================================
// 3. Prime-Power Radial Spokes (Origin -> v_p(1) -> v_p(2) -> ...)
// ============================================================================
struct SpokeVSOut {
    float4 Pos   : SV_Position;
    float2 Local : TEXCOORD0;
    float3 Color : TEXCOORD1;
    float  Alpha : TEXCOORD2;
};

SpokeVSOut SpokeVS(uint vid : SV_VertexID) {
    SpokeVSOut o = (SpokeVSOut)0;
    uint segIdx = vid / 6u;
    uint corner = vid % 6u;

    SpokeSeg seg = SpokeSegs[segIdx];
    if (seg.Meta.w <= 0.001) {
        o.Pos = float4(0.0, 0.0, 0.0, 0.0);
        return o;
    }

    float2 qc = QuadCorners[corner];
    float4 clip0 = mul(float4(seg.PosA.xyz, 1.0), ViewProj);
    float4 clip1 = mul(float4(seg.PosB.xyz, 1.0), ViewProj);
    if (clip0.w <= 0.01 || clip1.w <= 0.01) {
        o.Pos = float4(0.0, 0.0, 0.0, 0.0);
        return o;
    }

    float2 screen0 = (clip0.xy / clip0.w) * 0.5 * Resolution;
    float2 screen1 = (clip1.xy / clip1.w) * 0.5 * Resolution;
    float2 dirPx = screen1 - screen0;
    float lenPx = length(dirPx);
    float2 unitDir = lenPx > 1e-3 ? (dirPx / lenPx) : float2(1.0, 0.0);
    float2 perpPx = float2(-unitDir.y, unitDir.x);

    float wScale = lerp(seg.PosA.w, seg.PosB.w, qc.x);
    float halfWidthPx = 2.75 * wScale * (1.0 + 0.25 * seg.Meta.y);

    float4 clip = lerp(clip0, clip1, qc.x);
    clip.xy += ((perpPx * (qc.y * halfWidthPx * 2.0)) / max(Resolution, float2(1.0, 1.0))) * clip.w;

    // Architectural platinum-gold structural ribs tinted by each prime's harmonic identity
    float3 tint = ThinFilmColor(seg.Meta.x, 1.0, Palette);
    float3 ribGold = float3(0.97, 0.94, 0.88);
    float3 col = lerp(ribGold, tint, 0.34);
    col = lerp(col, float3(1.0, 0.99, 0.95), 0.55 * saturate(seg.Meta.y));

    float relDepth = (clip.w - CamDist * 0.72) / max(1.0, CamDist * 0.46);
    float depthGain = lerp(1.0, lerp(1.18, 0.42, saturate(relDepth)), DomeWeight);

    o.Pos = clip;
    o.Local = float2(qc.y, qc.x);
    o.Color = col * depthGain;
    o.Alpha = (0.76 + 0.35 * seg.Meta.y) * (1.0 - 0.12 * seg.Meta.z);
    return o;
}

// Premultiplied-alpha output (rgb, occlusionAlpha) gives spokes a subtle dark velvet collar
// so Origin -> v_F(1) -> v_F(2)... reads clearly across dense underlying soap films!
float4 SpokePS(SpokeVSOut i) : SV_Target {
    float d = abs(i.Local.x);
    float collar = 0.58 * exp(-d * d * 2.4);
    float core = exp(-d * d * 11.5) * i.Alpha;
    return float4(i.Color * core, saturate(collar));
}

// ============================================================================
// 4. Origin Sanctuary Ring, Prime Pearls v_p(e), and Plateau 120-deg Junctions
// ============================================================================
struct NodeVSOut {
    float4 Pos   : SV_Position;
    float2 UV    : TEXCOORD0;
    float3 Color : TEXCOORD1;
    float  Kind  : TEXCOORD2;
    float  Glow  : TEXCOORD3;
};

static const float2 BillboardQuad[6] = {
    float2(-1.0, -1.0),
    float2( 1.0, -1.0),
    float2( 1.0,  1.0),
    float2(-1.0, -1.0),
    float2( 1.0,  1.0),
    float2(-1.0,  1.0),
};

NodeVSOut NodeVS(uint vid : SV_VertexID) {
    NodeVSOut o = (NodeVSOut)0;
    uint nodeIdx = vid / 6u;
    uint corner = vid % 6u;

    FoamNode n = FoamNodes[nodeIdx];
    if (n.Meta.w <= 0.001) {
        o.Pos = float4(0.0, 0.0, 0.0, 0.0);
        return o;
    }

    float2 q = BillboardQuad[corner];
    float kind = n.Meta.z;

    if (kind < 0.5) {
        // Origin (1): world-space sanctuary disk so the faint repulsion aura scales accurately with zoom!
        float worldR = SanctuaryRadius * 1.06;
        float3 worldPos = n.PosAndSize.xyz + float3(q.x * worldR, q.y * worldR, 0.0);
        o.Pos = mul(float4(worldPos, 1.0), ViewProj);
        o.UV = q;
        o.Color = float3(0.95, 0.96, 1.00);
        o.Kind = 0.0;
        o.Glow = n.Meta.y;
        return o;
    }

    // Screen-space anti-aliased jewel pearl for prime vertices (kind=1) & Plateau junctions (kind=2)
    float4 clip = mul(float4(n.PosAndSize.xyz, 1.0), ViewProj);
    if (clip.w <= 0.01) {
        o.Pos = float4(0.0, 0.0, 0.0, 0.0);
        return o;
    }

    float basePx = (kind < 2.5) ? 5.8 : 3.4;
    float radiusPx = basePx * n.PosAndSize.w * (1.0 + 0.30 * n.Meta.y);
    clip.xy += ((q * radiusPx * 2.0) / max(Resolution, float2(1.0, 1.0))) * clip.w;

    float3 tint = ThinFilmColor(n.Meta.x, 1.0, Palette);
    float3 pearl = (kind < 2.5)
        ? lerp(float3(0.98, 0.96, 0.92), tint, 0.38)
        : lerp(tint, float3(1.00, 0.96, 0.88), 0.48);

    float relDepth = (clip.w - CamDist * 0.74) / max(1.0, CamDist * 0.52);
    float depthGain = lerp(1.0, lerp(1.18, 0.42, saturate(relDepth)), DomeWeight);

    o.Pos = clip;
    o.UV = q;
    o.Color = pearl * depthGain;
    o.Kind = kind;
    o.Glow = n.Meta.y;
    return o;
}

float4 NodePS(NodeVSOut i) : SV_Target {
    float r = length(i.UV);
    if (r > 1.0) {
        discard;
    }

    if (i.Kind < 0.5) {
        float centerDot = exp(-r * r * 140.0) * (1.25 + 0.55 * i.Glow);
        float innerHalo = 0.10 * exp(-r * r * 18.0);
        float fw = max(fwidth(r), 0.004);
        float ring = 0.09 * exp(-pow((r - 0.62) / (fw * 1.6), 2.0));
        float v = centerDot + innerHalo + ring;
        return float4(i.Color * v, 0.0);
    }

    if (i.Kind < 2.5) {
        // Premultiplied-alpha ringed prime vertebra: dark inner disc clears crossing noise so chains pop!
        float disc = smoothstep(0.84, 0.52, r) * 0.72;
        float core = exp(-r * r * 18.0) * 1.12;
        float fw = max(fwidth(r), 0.04);
        float ringR = (i.Kind < 1.5) ? 0.72 : 0.64;
        float ring = 0.58 * exp(-pow((r - ringR) / (fw * 1.35), 2.0));
        float amp = 0.85 + 0.60 * i.Glow;
        return float4(i.Color * (core + ring) * amp, disc);
    }

    float jCore = exp(-r * r * 12.0);
    float jRim = 0.22 * exp(-r * r * 2.8);
    float jVal = (jCore + jRim) * (0.52 + 0.68 * i.Glow);
    return float4(i.Color * jVal, 0.25 * exp(-r * r * 4.0));
}

// ============================================================================
// 5. Shimmering Soap-Film Motes
// ============================================================================
struct MoteVSOut {
    float4 Pos   : SV_Position;
    float2 UV    : TEXCOORD0;
    float3 Color : TEXCOORD1;
    float  Alpha : TEXCOORD2;
};

MoteVSOut MoteVS(uint vid : SV_VertexID) {
    MoteVSOut o = (MoteVSOut)0;
    uint mIdx = vid / 6u;
    uint corner = vid % 6u;

    if (mIdx >= MoteCount || ActiveRopes == 0u) {
        o.Pos = float4(0.0, 0.0, 0.0, 0.0);
        return o;
    }

    Mote m = MotesSrv[mIdx];
    if (m.RopeIdx >= ActiveRopes) {
        o.Pos = float4(0.0, 0.0, 0.0, 0.0);
        return o;
    }

    float3 tanVec;
    float4 sp = EvalRopeSpline(m.RopeIdx, m.U, tanVec);
    RopeMeta meta = RopeMetas[m.RopeIdx];

    float4 clip = mul(float4(sp.xyz, 1.0), ViewProj);
    if (clip.w <= 0.01) {
        o.Pos = float4(0.0, 0.0, 0.0, 0.0);
        return o;
    }

    float2 q = BillboardQuad[corner];
    float sizePx = 1.55 + 1.10 * m.Seed;
    clip.xy += ((q * sizePx * 2.0) / max(Resolution, float2(1.0, 1.0))) * clip.w;

    float endFade = sin(3.14159265 * saturate(m.U));
    float3 col = ThinFilmColor(meta.HarmonicHue + 0.22 * m.Seed + 0.08 * Time, sp.w, Palette);

    o.Pos = clip;
    o.UV = q;
    o.Color = col;
    o.Alpha = 0.095 * FilmLuminance * meta.Opacity * endFade * (1.0 + 1.4 * meta.BirthGlow);
    return o;
}

float4 MotePS(MoteVSOut i) : SV_Target {
    float r2 = dot(i.UV, i.UV);
    if (r2 > 1.0) {
        discard;
    }
    float v = exp(-r2 * 4.5) * i.Alpha;
    return float4(i.Color * v, v);
}

// ============================================================================
// 6. Fullscreen Bloom & Chroma-Preserving Museum Tonemap onto #000000
// ============================================================================
Texture2D<float4> SrcTexA : register(t0);
Texture2D<float4> SrcTexB : register(t1);
SamplerState      LinSamp : register(s0);

struct FullVSOut {
    float4 Pos : SV_Position;
    float2 UV  : TEXCOORD0;
};

FullVSOut FullscreenVS(uint vid : SV_VertexID) {
    FullVSOut o;
    float2 uv = float2((vid << 1) & 2, vid & 2);
    o.UV = uv;
    o.Pos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
    return o;
}

float4 BrightPS(FullVSOut i) : SV_Target {
    float3 hdr = SrcTexA.Sample(LinSamp, i.UV).rgb;
    float peak = max(hdr.r, max(hdr.g, hdr.b));
    float knee = smoothstep(0.42, 1.45, peak);
    return float4(hdr * knee * 0.65, 1.0);
}

static const float BlurWeights[5] = {
    0.227027,
    0.1945946,
    0.1216216,
    0.054054,
    0.016216,
};

float4 BlurHPS(FullVSOut i) : SV_Target {
    uint w;
    uint h;
    SrcTexA.GetDimensions(w, h);
    float2 texel = 1.0 / max(float2(w, h), float2(1.0, 1.0));
    float3 sum = SrcTexA.Sample(LinSamp, i.UV).rgb * BlurWeights[0];
    [unroll]
    for (int k = 1; k < 5; k++) {
        float2 off = float2(texel.x * (float)k * 1.65, 0.0);
        sum += SrcTexA.Sample(LinSamp, i.UV + off).rgb * BlurWeights[k];
        sum += SrcTexA.Sample(LinSamp, i.UV - off).rgb * BlurWeights[k];
    }
    return float4(sum, 1.0);
}

float4 BlurVPS(FullVSOut i) : SV_Target {
    uint w;
    uint h;
    SrcTexA.GetDimensions(w, h);
    float2 texel = 1.0 / max(float2(w, h), float2(1.0, 1.0));
    float3 sum = SrcTexA.Sample(LinSamp, i.UV).rgb * BlurWeights[0];
    [unroll]
    for (int k = 1; k < 5; k++) {
        float2 off = float2(0.0, texel.y * (float)k * 1.65);
        sum += SrcTexA.Sample(LinSamp, i.UV + off).rgb * BlurWeights[k];
        sum += SrcTexA.Sample(LinSamp, i.UV - off).rgb * BlurWeights[k];
    }
    return float4(sum, 1.0);
}

float4 TonemapPS(FullVSOut i) : SV_Target {
    float3 hdr = SrcTexA.Sample(LinSamp, i.UV).rgb;
    float3 bloom = SrcTexB.Sample(LinSamp, i.UV).rgb;
    float3 c = (hdr + bloom * BloomStrength) * Exposure;

    // Luminance-preserving saturation curve so iridescent soap fringes stay crisp & jewel-toned!
    float peak = max(c.r, max(c.g, c.b));
    if (peak > 1e-5) {
        float mapped = peak * (1.0 + peak * 0.14) / (1.0 + peak * 0.92);
        c *= (mapped / peak);
    }

    c = saturate(c);
    c = pow(c, 1.0 / 2.2);
    return float4(c, 1.0);
}
";
}
