internal static class HailstoneShaders {
    public const string Source = @"
cbuffer HailParams : register(b0)
{
    row_major float4x4 ViewProj;
    float3 CamPos;       float Time;
    float3 CamRight;     float Dt;
    float3 CamUp;        uint  NodeCount;
    float  MorphAlpha;   float FromIsCyclone; float ToIsCyclone; uint Palette;
    float2 Resolution;   float FlowSpeed;     float CanopyGlow;
    float3 CometPos;     float CometGlow;
    float3 RootPos;      float RootPulse;
    float2 HoloCenter;   float HoloScale;     float ConcentricGuideWeight;
    float  Exposure;     float BloomStrength; uint  ParticleCount; float Aspect;
    float DotProminence; float RingNormScale; float IsGenesis; float PlanarRootMix;
    float BranchDensityScale; float SparkDensityScale; float PadCb0; float PadCb1;
};

struct GpuNode
{
    uint  ParentIdx;
    uint  GrandParentIdx;
    uint  Flags;
    float LogMass;
    float PitchClass;
    float NormDepth;
    float Log2Val;
    float Pad0;
};

struct HailParticle
{
    uint   NodeIdx;
    float  EdgeT;
    float  Speed;
    float  Energy;
    float  Seed;
    float3 PrevPos;
};

StructuredBuffer<GpuNode>        Nodes       : register(t0);
StructuredBuffer<float>          NodeGlow    : register(t1);
StructuredBuffer<HailParticle>   Particles   : register(t2);
StructuredBuffer<float4>         HoloArcs    : register(t3); // (x0, x1, isOdd, intensity)
StructuredBuffer<float4>         PosFrom     : register(t4); // (x, y, z, visibility)
StructuredBuffer<float4>         PosTo       : register(t5); // (x, y, z, visibility)

RWStructuredBuffer<HailParticle> ParticlesRW : register(u0);

Texture2D<float4> HdrTex   : register(t0);
Texture2D<float4> BloomTex : register(t1);
SamplerState      LinClamp : register(s0);

static const float PI = 3.14159265359;

uint HashU(uint x)
{
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

float Hash01(uint x)
{
    return (HashU(x) & 0x00FFFFFFu) / 16777216.0;
}

float4 EvalNodePosVis(uint idx)
{
    return lerp(PosFrom[idx], PosTo[idx], MorphAlpha);
}

// Helical cylindrical arc evaluation for Cyclone so 210.6-degree odd jumps swirl around the
// hollow eye of the funnel instead of cutting straight chords across the central 2^k lightning spire!
float3 EvalCycloneArc(float3 c0, float3 c2, bool isOddStep, float t, out float3 tanCyc)
{
    float r0 = length(c0.xz);
    float r2 = length(c2.xz);
    float y = lerp(c0.y, c2.y, t);
    float dy = c2.y - c0.y;

    if (r0 < 1e-4 && r2 < 1e-4)
    {
        tanCyc = float3(0.0, dy, 0.0);
        return float3(0.0, y, 0.0);
    }

    float a0 = (r0 >= 1e-4) ? atan2(c0.z, c0.x) : atan2(c2.z, c2.x);
    float a2 = (r2 >= 1e-4) ? atan2(c2.z, c2.x) : a0;

    float dTheta = a2 - a0;
    while (dTheta >  PI) dTheta -= 2.0 * PI;
    while (dTheta < -PI) dTheta += 2.0 * PI;

    // Odd step (u -> 3u+1) advances counterclockwise around the storm wall;
    // branches entering the central 2^k spire (r2 == 0) whirlpool tangentially into the eye!
    if (r2 < 1e-4 && r0 >= 1e-4)
        dTheta = 0.85 * PI;
    else if (isOddStep && r0 >= 1e-4 && r2 >= 1e-4 && dTheta < 0.0)
        dTheta += 2.0 * PI;

    // Ease radius r(t) (NOT theta!) so dr/dt == 0 at endpoints -> pure smooth circumferential flow with zero radial spikes!
    float tr = t * t * (3.0 - 2.0 * t);
    float dtr = 6.0 * t * (1.0 - t);
    float r = lerp(r0, r2, tr);
    float dr = (r2 - r0) * dtr;
    float ang = a0 + dTheta * t;
    float ca = cos(ang);
    float sa = sin(ang);

    tanCyc = float3(dr * ca - r * dTheta * sa, dy, dr * sa + r * dTheta * ca);
    return float3(r * ca, y, r * sa);
}

float3 EvalSingleEndpointBezier(float3 p0, float3 p2, float3 pNext, bool hasNext, float t, out float3 bezTan)
{
    float3 chord = p2 - p0;
    float chordLen = max(1e-5, length(chord));
    float3 nextChord = pNext - p2;
    float nextLen = length(nextChord);

    float3 bow = 0;
    if (nextLen > 1e-5 && hasNext)
    {
        float3 dirNext = nextChord / nextLen;
        float3 dirCur = chord / chordLen;
        bow = (dirCur - dirNext) * (0.18 * chordLen);
        float bowLen = length(bow);
        if (bowLen > 0.24 * chordLen)
            bow *= (0.24 * chordLen) / bowLen;
    }

    float3 p1 = 0.5 * (p0 + p2) + bow;
    float omt = 1.0 - t;
    bezTan = 2.0 * omt * (p1 - p0) + 2.0 * t * (p2 - p1);
    return omt * omt * p0 + 2.0 * omt * t * p1 + t * t * p2;
}

// Evaluates exact curve along edge (u -> Parent[u]), tweening seamlessly between PosFrom and PosTo!
float3 EvalEdgeCurve(uint u, float t, out float3 tangent, out float edgeVis)
{
    GpuNode nu = Nodes[u];
    uint p = nu.ParentIdx;
    uint gp = nu.GrandParentIdx;
    bool isOdd = (nu.Flags & 1u) != 0u;
    bool hasNext = (p != gp);

    float4 fU = PosFrom[u];
    float4 fP = PosFrom[p];
    float4 fG = PosFrom[gp];

    float4 tU = PosTo[u];
    float4 tP = PosTo[p];
    float4 tG = PosTo[gp];

    edgeVis = min(lerp(fU.w, tU.w, MorphAlpha), lerp(fP.w, tP.w, MorphAlpha));

    float3 posA;
    float3 tanA;
    if (FromIsCyclone > 0.5)
        posA = EvalCycloneArc(fU.xyz, fP.xyz, isOdd, t, tanA);
    else
        posA = EvalSingleEndpointBezier(fU.xyz, fP.xyz, fG.xyz, hasNext, t, tanA);

    float3 posB;
    float3 tanB;
    if (ToIsCyclone > 0.5)
        posB = EvalCycloneArc(tU.xyz, tP.xyz, isOdd, t, tanB);
    else
        posB = EvalSingleEndpointBezier(tU.xyz, tP.xyz, tG.xyz, hasNext, t, tanB);

    tangent = lerp(tanA, tanB, MorphAlpha);
    return lerp(posA, posB, MorphAlpha);
}

float3 HSVtoRGB(float h, float s, float v)
{
    float3 k = frac(h + float3(1.0, 2.0 / 3.0, 1.0 / 3.0));
    float3 p = abs(k * 6.0 - 3.0);
    return v * lerp(float3(1, 1, 1), saturate(p - 1.0), s);
}

// Spatial + dynamic jewel palette: avoids 180-degree complementary gray cancellation in additive blending!
float3 SamplePalette(float energy, float logMass, float pitchClass, float normDepth, float spotlight)
{
    float3 canopy;
    float3 stream;
    float3 trunk;
    float3 bolt;

    if (Palette == 1u) // Abyssal Coral
    {
        canopy = float3(0.03, 0.52, 0.72);
        stream = float3(0.10, 0.88, 0.76);
        trunk  = float3(1.00, 0.44, 0.24);
        bolt   = float3(1.00, 0.78, 0.36);
    }
    else if (Palette == 2u) // Nocturne Ink
    {
        canopy = float3(0.32, 0.42, 0.58);
        stream = float3(0.72, 0.78, 0.88);
        trunk  = float3(0.96, 0.90, 0.78);
        bolt   = float3(1.00, 0.46, 0.18);
    }
    else if (Palette == 3u) // Prism Fifths (pitch-class hue wheel)
    {
        canopy = HSVtoRGB(frac(pitchClass + 0.55), 0.78, 0.92);
        stream = HSVtoRGB(frac(pitchClass + 0.55), 0.62, 1.00);
        trunk  = float3(1.00, 0.84, 0.42);
        bolt   = float3(1.00, 0.94, 0.62);
    }
    else // 0: Cumulonimbus (Vivid Electric Cobalt outer canopy -> Luminous Cyan streams -> Molten Gold trunks!)
    {
        canopy = float3(0.10, 0.38, 1.00);
        stream = float3(0.06, 0.80, 0.98);
        trunk  = float3(1.00, 0.72, 0.14);
        bolt   = float3(1.00, 0.58, 0.08);
    }

    // Smooth spatial transition keeping outer canopy strongly cobalt-blue before warming into turquoise & gold
    float3 spatial = lerp(canopy, stream, smoothstep(0.14, 0.52, logMass));
    spatial = lerp(spatial, trunk, smoothstep(0.38, 0.84, logMass));

    // Odd 3n+1 surges warm the hue gently toward amber without fighting the spatial jewel gradient
    float3 surged = lerp(spatial, lerp(trunk, bolt, 0.55), saturate(energy) * (0.28 + 0.35 * (1.0 - normDepth)));

    // Featured Hailstone lightning trace blazes unmistakable incandescent gold-amber
    return lerp(surged, float3(1.00, 0.84, 0.26), saturate(spotlight) * 0.96);
}

// ============================================================================
// 1. GPU Compute: 327,680 live hailstones descending & surging through tree
// ============================================================================
[numthreads(256, 1, 1)]
void HailstoneSimCS(uint3 dtid : SV_DispatchThreadID)
{
    uint id = dtid.x;
    if (id >= ParticleCount) return;

    HailParticle pt = ParticlesRW[id];
    if (pt.NodeIdx == 0u || pt.NodeIdx >= NodeCount)
    {
        uint rnd = HashU(id * 1973u + (uint)(Time * 120.0) * 9277u + 17u);
        pt.NodeIdx = 1u + (rnd % max(1u, NodeCount - 1u));
        pt.EdgeT = Hash01(rnd ^ 0x5A17u);
        pt.Energy = (Nodes[pt.NodeIdx].Flags & 1u) ? 0.85 : 0.20;
        float3 dummyTan;
        float dummyVis;
        pt.PrevPos = EvalEdgeCurve(pt.NodeIdx, pt.EdgeT, dummyTan, dummyVis);
    }

    float3 curTan;
    float curVis;
    float3 curPos = EvalEdgeCurve(pt.NodeIdx, pt.EdgeT, curTan, curVis);
    pt.PrevPos = curPos;

    // In Concentric (Grow), if a particle sits on an undiscovered node, re-roll gently until it lands on an alive branch
    if (curVis < 0.05)
    {
        uint rnd = HashU(id * 31337u + (uint)(Time * 600.0) * 1973u + 7u);
        pt.NodeIdx = 1u + (rnd % max(1u, NodeCount - 1u));
        pt.EdgeT = Hash01(rnd ^ 0x2B91u) * 0.4;
        float3 rTan; float rVis;
        pt.PrevPos = EvalEdgeCurve(pt.NodeIdx, pt.EdgeT, rTan, rVis);
        ParticlesRW[id] = pt;
        return;
    }

    // Step along the discrete Collatz edge; odd 3n+1 updrafts surge faster & hotter
    GpuNode nd = Nodes[pt.NodeIdx];
    bool isOdd = (nd.Flags & 1u) != 0u;
    float rate = FlowSpeed * (0.75 + 0.55 * pt.Speed) * (isOdd ? 1.32 : 1.0) * (1.0 + 0.65 * nd.LogMass);
    pt.EdgeT += Dt * rate * 5.2;

    uint guard = 0u;
    while (pt.EdgeT >= 1.0 && guard < 6u)
    {
        pt.EdgeT -= 1.0;
        uint nextIdx = Nodes[pt.NodeIdx].ParentIdx;
        if (nextIdx == 0u || nextIdx == pt.NodeIdx)
        {
            // Arrived at root 1 -> reincarnate in outer storm canopy!
            uint rnd = HashU(id * 65537u + (uint)(Time * 240.0) * 31337u + guard);
            pt.NodeIdx = 1u + (rnd % max(1u, NodeCount - 1u));
            pt.EdgeT = Hash01(rnd ^ 0x9E37u) * 0.35;
            pt.Energy = (Nodes[pt.NodeIdx].Flags & 1u) ? 0.85 : 0.18;
            float3 resetTan; float resetVis;
            pt.PrevPos = EvalEdgeCurve(pt.NodeIdx, pt.EdgeT, resetTan, resetVis);
            break;
        }

        pt.NodeIdx = nextIdx;
        bool nextOdd = (Nodes[nextIdx].Flags & 1u) != 0u;
        pt.Energy = nextOdd ? min(1.0, pt.Energy * 0.45 + 0.85) : (pt.Energy * 0.68);
        guard++;
    }

    ParticlesRW[id] = pt;
}

// ============================================================================
// 2. Anti-Aliased Cubic/Helical Arbor Branches (20 sub-segments = 120 verts/edge)
// ============================================================================
struct BranchVSOut
{
    float4 Pos   : SV_Position;
    float3 Color : TEXCOORD0;
    float2 EdgeUV: TEXCOORD1;
    float  Alpha : TEXCOORD2;
};

static const uint BranchSubSegs = 20u;

static const float2 QuadCorners[6] = {
    float2(-0.12, -1.0), float2(1.12, -1.0), float2(1.12,  1.0),
    float2(-0.12, -1.0), float2(1.12,  1.0), float2(-0.12,  1.0)
};

BranchVSOut BranchVS(uint vid : SV_VertexID)
{
    BranchVSOut o;
    uint subIdx = vid / 6u;
    uint corner = vid % 6u;

    uint edgeNode = 1u + (subIdx / BranchSubSegs);
    uint segPart  = subIdx % BranchSubSegs;

    if (edgeNode >= NodeCount)
    {
        o.Pos = float4(0, 0, 0, 0);
        o.Color = 0; o.EdgeUV = 0; o.Alpha = 0;
        return o;
    }

    float2 qc = QuadCorners[corner];
    float invSub = 1.0 / (float)BranchSubSegs;
    float t0 = segPart * invSub;
    float t1 = (segPart + 1u) * invSub;
    float tMid = 0.5 * (t0 + t1);

    // True endpoint-to-endpoint screen-space capsule segment between exact curve points t0 and t1!
    float3 dummyTan0;
    float3 dummyTan1;
    float vis0;
    float vis1;
    float3 wPos0 = EvalEdgeCurve(edgeNode, t0, dummyTan0, vis0);
    float3 wPos1 = EvalEdgeCurve(edgeNode, t1, dummyTan1, vis1);
    if (vis0 <= 0.002)
    {
        o.Pos = float4(0, 0, 0, 0);
        o.Color = 0; o.EdgeUV = 0; o.Alpha = 0;
        return o;
    }

    float4 clip0 = mul(float4(wPos0, 1.0), ViewProj);
    float4 clip1 = mul(float4(wPos1, 1.0), ViewProj);
    float2 ndc0 = clip0.xy / max(1e-4, clip0.w);
    float2 ndc1 = clip1.xy / max(1e-4, clip1.w);

    float2 segPx = (ndc1 - ndc0) * (Resolution * 0.5);
    float segLenPx = length(segPx);
    float2 dirPx = (segLenPx > 1e-3) ? (segPx / segLenPx) : float2(0.0, 1.0);
    float2 nrmPx = float2(-dirPx.y, dirPx.x);

    GpuNode nu = Nodes[edgeNode];
    GpuNode np = Nodes[nu.ParentIdx];
    float tClamped = saturate(qc.x);
    float logMass = lerp(nu.LogMass, np.LogMass, tClamped);
    float normDepth = lerp(nu.NormDepth, np.NormDepth, tClamped);
    float glowU = NodeGlow[edgeNode];
    float glowP = NodeGlow[nu.ParentIdx];
    float spot = lerp(glowU, glowP, tClamped);
    bool isOdd = (nu.Flags & 1u) != 0u;
    bool isPow2Spine = ((nu.Flags & 16u) != 0u) && ((np.Flags & 16u) != 0u);

    float cycMix = lerp(FromIsCyclone, ToIsCyclone, MorphAlpha);
    float cycSpineBoost = isPow2Spine ? (cycMix * 2.60) : 0.0;
    float cycRibbonScale = isPow2Spine ? 1.0 : lerp(1.0, 0.72, cycMix);
    // Keep connecting threads ultra-delicate in Genesis & planar dot views so discrete integer dots pop cleanly!
    float genesisThin = lerp(1.0, 0.62, IsGenesis);
    float spotWidth = lerp(0.95, 0.45, PlanarRootMix) * saturate(spot);
    float pxHalfWidth = (0.68 + 0.95 * pow(logMass, 2.2) + spotWidth) * cycRibbonScale * genesisThin + cycSpineBoost * 0.65;

    float4 clipBase = lerp(clip0, clip1, tClamped);
    float capExt = (qc.x < 0.0) ? -pxHalfWidth * 0.85 : ((qc.x > 1.0) ? pxHalfWidth * 0.85 : 0.0);
    float2 offsetPx = dirPx * capExt + nrmPx * (qc.y * pxHalfWidth);
    clipBase.xy += (offsetPx / (Resolution * 0.5)) * clipBase.w;

    float energy = isOdd ? 0.88 : 0.06;
    float3 col = SamplePalette(energy, logMass, nu.PitchClass, normDepth, spot);
    if (cycSpineBoost > 0.01)
        col = lerp(col, float3(1.0, 0.90, 0.52), saturate(cycSpineBoost));

    // Strong stereoscopic front/back depth cue
    float3 worldMid = 0.5 * (wPos0 + wPos1);
    float camDist = length(worldMid - CamPos);
    float depthFade = clamp(1.68 - 0.34 * camDist, 0.26, 1.35);

    float cycWallFactor = isPow2Spine ? 1.0 : lerp(1.0, 0.20 + 0.34 * pow(logMass, 1.7), cycMix);
    float baseAlpha = (0.028 + 0.125 * pow(logMass, 1.95)) * CanopyGlow * depthFade * cycWallFactor;
    baseAlpha += 0.65 * saturate(spot) * lerp(1.0, 0.45, max(cycMix, PlanarRootMix * 0.65));
    baseAlpha += cycSpineBoost * 1.15;
    // Scale entire branch alpha (including spotlight chords!) by BranchDensityScale so Dyadic stays chord-free!
    baseAlpha *= BranchDensityScale * vis0;

    o.Pos = clipBase;
    o.Color = col;
    o.EdgeUV = float2(qc.x, qc.y);
    o.Alpha = baseAlpha;
    return o;
}

float4 BranchPS(BranchVSOut i) : SV_Target
{
    float capDist = (i.EdgeUV.x < 0.0) ? (-i.EdgeUV.x / 0.12) : ((i.EdgeUV.x > 1.0) ? ((i.EdgeUV.x - 1.0) / 0.12) : 0.0);
    float r2 = i.EdgeUV.y * i.EdgeUV.y + capDist * capDist;
    if (r2 > 1.05) discard;
    float profile = exp(-2.8 * r2);
    // Avoid double-counting overlap at rounded caps
    float capWeight = (capDist > 0.0) ? 0.35 : 1.0;
    float3 hdr = min(i.Color * (i.Alpha * profile * capWeight), 14.0);
    return float4(hdr, 1.0);
}

// ============================================================================
// 3. Velocity-Aligned Live Hailstone Sparks + Featured Comet Flare
// ============================================================================
struct SparkVSOut
{
    float4 Pos   : SV_Position;
    float3 Color : TEXCOORD0;
    float2 UV    : TEXCOORD1;
};

static const float2 BillQuad[6] = {
    float2(-1.0, -1.0), float2( 1.0, -1.0), float2( 1.0,  1.0),
    float2(-1.0, -1.0), float2( 1.0,  1.0), float2(-1.0,  1.0)
};

SparkVSOut SparkVS(uint vid : SV_VertexID)
{
    SparkVSOut o;
    uint pid = vid / 6u;
    uint cid = vid % 6u;

    if (pid >= ParticleCount)
    {
        o.Pos = float4(0, 0, 0, 0);
        o.Color = 0; o.UV = 0;
        return o;
    }

    HailParticle pt = Particles[pid];
    float3 tanW;
    float pVis;
    float3 pos = EvalEdgeCurve(pt.NodeIdx, pt.EdgeT, tanW, pVis);
    if (pVis <= 0.05)
    {
        o.Pos = float4(0, 0, 0, 0);
        o.Color = 0; o.UV = 0;
        return o;
    }
    GpuNode nd = Nodes[pt.NodeIdx];

    float4 clip = mul(float4(pos, 1.0), ViewProj);
    float3 stepVec = pos - pt.PrevPos;
    if (dot(stepVec, stepVec) < 1e-8)
        stepVec = normalize(tanW + 1e-6) * 0.006;

    float4 clipTail = mul(float4(pos - stepVec * 2.2, 1.0), ViewProj);
    float2 ndc0 = clip.xy / max(1e-4, clip.w);
    float2 ndc1 = clipTail.xy / max(1e-4, clipTail.w);
    float2 streakPx = (ndc0 - ndc1) * Resolution * 0.5;
    float streakLen = clamp(length(streakPx), 1.4, 9.5);
    float2 dirPx = (length(streakPx) > 1e-3) ? normalize(streakPx) : float2(0.0, 1.0);
    float2 perpPx = float2(-dirPx.y, dirPx.x);

    float2 q = BillQuad[cid];
    float spot = NodeGlow[pt.NodeIdx];
    float radiusPx = 0.80 + 0.48 * nd.LogMass + 0.55 * saturate(spot);

    float2 offsetPx = dirPx * (q.x * streakLen * 0.55) + perpPx * (q.y * radiusPx);
    clip.xy += (offsetPx / (Resolution * 0.5)) * clip.w;

    float camDist = length(pos - CamPos);
    float depthFade = clamp(1.58 - 0.32 * camDist, 0.22, 1.25);
    bool onPow2 = (nd.Flags & 16u) != 0u;
    float cycMix = lerp(FromIsCyclone, ToIsCyclone, MorphAlpha);
    float cycDim = onPow2 ? 1.35 : lerp(1.0, 0.24, cycMix);
    float genesisSparkScale = lerp(1.0, 0.06, IsGenesis);

    float3 col = SamplePalette(pt.Energy, nd.LogMass, nd.PitchClass, nd.NormDepth, spot);
    float intensity = (0.0055 + 0.012 * pt.Energy + 0.013 * pow(nd.LogMass, 1.6) + 0.055 * saturate(spot)) * depthFade * cycDim * genesisSparkScale * SparkDensityScale * pVis;

    o.Pos = clip;
    o.Color = min(col * intensity, 8.0);
    o.UV = q;
    return o;
}

float4 SparkPS(SparkVSOut i) : SV_Target
{
    float r2 = dot(i.UV, i.UV);
    if (r2 > 1.0) discard;
    float w = exp(-3.4 * r2);
    return float4(i.Color * w, 1.0);
}

// ============================================================================
// 3b. Discrete Integer Node Dots (prominent on Concentric rings, Dyadic & Genesis!)
// ============================================================================
SparkVSOut NodeDotVS(uint vid : SV_VertexID)
{
    SparkVSOut o;
    uint nid = vid / 6u;
    uint cid = vid % 6u;

    if (nid >= NodeCount || DotProminence <= 0.001)
    {
        o.Pos = float4(0, 0, 0, 0);
        o.Color = 0; o.UV = 0;
        return o;
    }

    float4 pv = EvalNodePosVis(nid);
    if (pv.w <= 0.005)
    {
        o.Pos = float4(0, 0, 0, 0);
        o.Color = 0; o.UV = 0;
        return o;
    }

    GpuNode nd = Nodes[nid];
    float spot = NodeGlow[nid];
    bool isRoot = (nid == 0u);
    bool isOdd = (nd.Flags & 1u) != 0u;

    float4 clip = mul(float4(pv.xyz, 1.0), ViewProj);
    float2 q = BillQuad[cid];

    bool isPureDotRose = (BranchDensityScale < 0.02);
    float pxRadius = isRoot
        ? 3.8
        : (0.72 + 0.78 * pow(nd.LogMass, 1.7) + 1.15 * saturate(spot)) * lerp(0.78, 1.38, max(IsGenesis, isPureDotRose ? 0.72 : 0.0));
    clip.xy += (q * pxRadius / (Resolution * 0.5)) * clip.w;

    float rad2D = length(pv.xy);
    float dotEnergy = isPureDotRose ? saturate(1.15 - 1.35 * rad2D) : (isOdd ? 0.92 : 0.08);
    float dotMass   = isPureDotRose ? max(nd.LogMass, saturate(0.82 - 0.90 * rad2D)) : nd.LogMass;

    float3 col = isRoot
        ? float3(1.0, 0.90, 0.48)
        : SamplePalette(dotEnergy, dotMass, nd.PitchClass, nd.NormDepth, spot);

    float gain = isRoot
        ? (1.15 * pv.w)
        : ((0.042 + 0.14 * pow(nd.LogMass, 1.6) + 0.72 * saturate(spot)) * DotProminence * lerp(1.0, 4.2, IsGenesis) * pv.w);

    o.Pos = clip;
    o.Color = min(col * gain, 12.0);
    o.UV = q;
    return o;
}

// ============================================================================
// 4. Root-1 Landmark, Arrival Ripple, Concentric Hop-Ring Guides & Comet Star
// ============================================================================
static const float GuideHops[6] = { 4.0, 10.0, 22.0, 45.0, 85.0, 145.0 };

struct AccentVSOut
{
    float4 Pos   : SV_Position;
    float3 Color : TEXCOORD0;
    float2 UV    : TEXCOORD1;
    nointerpolation uint Kind : TEXCOORD2;
};

AccentVSOut AccentVS(uint vid : SV_VertexID)
{
    AccentVSOut o;
    uint item = vid / 6u; // 0 = Root-1 ring, 1 = Arrival Pulse, 2 = Comet Head, 3..8 = Concentric Hop Rings
    uint cid  = vid % 6u;
    float2 q  = BillQuad[cid];

    // Blend ring plane smoothly between XZ horizontal pedestal (3D arbor) and XY vertical plane (planar forms)
    float3 ringU = float3(1, 0, 0);
    float3 ringV = normalize(lerp(float3(0, 0, 1), float3(0, 1, 0), PlanarRootMix));

    if (item == 0u)
    {
        float rad = 0.085;
        float3 wp = RootPos + (ringU * q.x + ringV * q.y) * rad;
        o.Pos = mul(float4(wp, 1.0), ViewProj);
        o.Color = float3(0.94, 0.78, 0.46) * 0.26;
        o.UV = q;
        o.Kind = 0u;
    }
    else if (item == 1u)
    {
        float rad = 0.04 + RootPulse * 0.38;
        float fade = saturate(1.0 - RootPulse) * step(0.001, RootPulse);
        float3 wp = RootPos + (ringU * q.x + ringV * q.y) * rad;
        o.Pos = mul(float4(wp, 1.0), ViewProj);
        o.Color = float3(1.0, 0.82, 0.42) * (0.75 * fade);
        o.UV = q;
        o.Kind = 0u;
    }
    else if (item == 2u)
    {
        float4 clip = mul(float4(CometPos, 1.0), ViewProj);
        float pxSize = 11.5 * CometGlow;
        clip.xy += (q * pxSize / (Resolution * 0.5)) * clip.w;
        o.Pos = clip;
        o.Color = float3(1.0, 0.88, 0.42) * (2.2 * CometGlow);
        o.UV = q;
        o.Kind = 1u;
    }
    else
    {
        uint gIdx = min(5u, item - 3u);
        float hops = GuideHops[gIdx];
        float rad = 0.80 * pow(min(1.0, hops / max(8.0, RingNormScale)), 0.48) / 0.90;
        if (ConcentricGuideWeight <= 0.002 || rad > 0.98)
        {
            o.Pos = float4(0, 0, 0, 0);
            o.Color = 0; o.UV = 0; o.Kind = 2u;
            return o;
        }
        float3 wp = float3(q.x * rad, q.y * rad, 0.0);
        o.Pos = mul(float4(wp, 1.0), ViewProj);
        o.Color = float3(0.28, 0.38, 0.56) * (0.14 * ConcentricGuideWeight);
        o.UV = q;
        o.Kind = 2u;
    }
    return o;
}

float4 AccentPS(AccentVSOut i) : SV_Target
{
    float r = length(i.UV);
    if (r >= 1.0) discard;
    float fw = max(1e-4, fwidth(r));
    float edgeFade = smoothstep(1.0, 0.90, r);

    if (i.Kind == 2u)
    {
        // Concentric hop-distance guide circle: exact 1.1-px hairline via fwidth!
        float distPx = abs(r - 0.90) / fw;
        float w = exp(-0.85 * distPx * distPx) * smoothstep(1.0, 0.94, r);
        return float4(i.Color * w, 1.0);
    }
    else if (i.Kind == 0u)
    {
        float distPx = abs(r - 0.82) / fw;
        float ring = exp(-0.85 * distPx * distPx) * edgeFade;
        float centerDot = exp(-90.0 * r * r) * 0.85;
        return float4(min(i.Color * (ring + centerDot), 16.0), 1.0);
    }
    else
    {
        float radialWindow = smoothstep(1.0, 0.25, r);
        float core = exp(-9.5 * r * r);
        float rays = (exp(-28.0 * abs(i.UV.x)) + exp(-28.0 * abs(i.UV.y))) * exp(-4.0 * r);
        return float4(min(i.Color * (core + 0.32 * rays) * radialWindow, 16.0), 1.0);
    }
}

// ============================================================================
// 5. Holomorphic Collatz Sea: f(z) = 0.25 * (2 + 7z - (2 + 5z) * cos(pi * z))
// ============================================================================
struct FSOut
{
    float4 Pos : SV_Position;
    float2 UV  : TEXCOORD0;
};

FSOut FullscreenVS(uint vid : SV_VertexID)
{
    FSOut o;
    float2 uv = float2((vid << 1) & 2, vid & 2);
    o.Pos = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    o.UV = uv;
    return o;
}

float3 EvalChamberlandSample(float2 z0, out float isLagoon)
{
    isLagoon = 0.0;
    float2 z = z0;
    float2 prev1 = float2(1e6, 1e6);
    float2 prev2 = float2(1e6, 1e6);
    const int MaxIter = 60;
    int escIter = -1;
    int trapIter = -1;
    int otherBasinIter = -1;
    float trapDist = 1.0;
    float minIntDist = 1e6;

    [loop]
    for (int k = 0; k < MaxIter; k++)
    {
        float r2 = dot(z, z);
        if (abs(z.y) > 7.2 || r2 > 1e9)
        {
            escIter = k;
            break;
        }

        // 1. Convergence into the Collatz {1, 2, 4} Fatou basin
        float d1 = length(z - float2(1.0, 0.0));
        float d2 = length(z - float2(2.0, 0.0));
        float d4 = length(z - float2(4.0, 0.0));
        float dCycle = min(d1, min(d2, d4));
        minIntDist = min(minIntDist, dCycle);
        if (dCycle < 0.09)
        {
            trapIter = k;
            trapDist = max(1e-5, dCycle);
            break;
        }

        // 2. Convergence into extraneous fixed/2-cycle Fatou basins (e.g., z = 0)
        if (k >= 2 && (length(z - prev1) < 0.025 || length(z - prev2) < 0.025))
        {
            otherBasinIter = k;
            break;
        }
        prev2 = prev1;
        prev1 = z;

        float px = PI * z.x;
        float py = clamp(PI * z.y, -22.8, 22.8);
        float cosX = cos(px);
        float sinX = sin(px);
        float expP = exp(py);
        float expM = exp(-py);
        float coshY = 0.5 * (expP + expM);
        float sinhY = 0.5 * (expP - expM);

        float2 c = float2(cosX * coshY, -sinX * sinhY);
        float2 a = float2(2.0 + 5.0 * z.x, 5.0 * z.y);
        float2 ac = float2(a.x * c.x - a.y * c.y, a.x * c.y + a.y * c.x);
        z = 0.25 * (float2(2.0 + 7.0 * z.x, 7.0 * z.y) - ac);
    }

    float3 col;
    if (trapIter >= 0)
    {
        isLagoon = 1.0;
        float smoothTrap = max(0.0, (float)trapIter + log(trapDist / 0.09) / (-0.096));
        float u = saturate(smoothTrap / 16.0);
        float3 lagoonCore = float3(0.06, 0.48, 0.96);
        float3 lagoonRim  = float3(0.14, 0.92, 0.88);
        float3 goldHeart  = float3(1.00, 0.78, 0.28);
        col = lerp(lagoonCore * 0.85, lagoonRim * 1.05, pow(u, 0.68));
        col = lerp(col, goldHeart, exp(-18.0 * minIntDist) * 0.55);
    }
    else if (otherBasinIter >= 0)
    {
        col = float3(0.0, 0.0, 0.0);
    }
    else if (escIter >= 0)
    {
        // Doubly-exponential cosine escape potential: rich feathered cathedral lobes fading into #000000 margins!
        float absY = max(7.21, abs(z.y));
        float fracStep = log(log(absY) / log(7.2)) / 2.85;
        float smoothK = max(0.0, (float)escIter + 1.0 - saturate(fracStep));
        float glow = smoothstep(0.55, 5.2, smoothK);
        float contour = 0.52 + 0.48 * sin(smoothK * 2.35);
        float3 deepCobalt = float3(0.08, 0.38, 0.96);
        float3 warmAmber  = SamplePalette(0.88, 0.62, frac(smoothK * 0.16), 0.3, 0.0);
        float3 filament   = lerp(deepCobalt, warmAmber, smoothstep(1.8, 5.6, smoothK) * contour);
        col = filament * pow(glow, 0.82) * 1.42;
    }
    else
    {
        col = float3(0.08, 0.22, 0.42);
    }

    return col;
}

// Crisp 7-segment SDF digit renderer (0..9) in screen-pixel coordinates for integer landmarks on R+
float SegDist(float2 p, float2 a, float2 b)
{
    float2 pa = p - a;
    float2 ba = b - a;
    float h = saturate(dot(pa, ba) / max(1e-5, dot(ba, ba)));
    return length(pa - ba * h);
}

// Clean, generous typographic SDF numerals for 1, 2, 3, 4 (with smooth arcs on 2 & 3!)
float CircleArcDist(float2 p, float2 center, float rad, float minY, float maxY)
{
    if (p.y < minY || p.y > maxY) return 1e5;
    return abs(length(p - center) - rad);
}

float DigitAlpha(int digit, float2 pPx) // pPx in [-7..7] x [-9..9], +y up
{
    float strokeHalf = 1.05;
    float d = 1e5;

    if (digit == 1)
    {
        d = min(d, SegDist(pPx, float2( 0.5, -7.2), float2( 0.5,  7.2)));
        d = min(d, SegDist(pPx, float2(-2.8,  4.6), float2( 0.5,  7.2)));
        d = min(d, SegDist(pPx, float2(-2.8, -7.2), float2( 3.4, -7.2)));
    }
    else if (digit == 2)
    {
        if (pPx.y >= 1.6 && !(pPx.x < -0.5 && pPx.y < 2.8))
            d = min(d, abs(length(pPx - float2(0.0, 3.6)) - 3.8));
        d = min(d, SegDist(pPx, float2( 3.4,  2.2), float2(-4.0, -7.2)));
        d = min(d, SegDist(pPx, float2(-4.0, -7.2), float2( 4.2, -7.2)));
    }
    else if (digit == 3)
    {
        if (pPx.x > -2.4 || abs(pPx.y) > 2.2)
        {
            if (pPx.y >= -0.2 && !(pPx.x < -1.2 && pPx.y < 2.2))
                d = min(d, abs(length(pPx - float2(-0.4, 3.6)) - 3.6));
            if (pPx.y <= 0.2 && !(pPx.x < -1.2 && pPx.y > -2.2))
                d = min(d, abs(length(pPx - float2(-0.4, -3.6)) - 3.8));
        }
        d = min(d, SegDist(pPx, float2(-1.8, 0.0), float2(0.6, 0.0)));
    }
    else if (digit == 4)
    {
        d = min(d, SegDist(pPx, float2( 2.2,  7.2), float2(-4.4, -2.2)));
        d = min(d, SegDist(pPx, float2(-4.4, -2.2), float2( 4.6, -2.2)));
        d = min(d, SegDist(pPx, float2( 2.2, -7.2), float2( 2.2,  7.2)));
    }

    return 1.0 - smoothstep(strokeHalf - 0.55, strokeHalf + 0.65, d);
}

float NumberLabelAlpha(int n, float2 deltaPx)
{
    return DigitAlpha(n, deltaPx);
}

float4 ComplexCollatzPS(FSOut i) : SV_Target
{
    float2 ndc = (i.UV - 0.5) * float2(2.0 * Aspect, -2.0);
    float pixelSize = HoloScale / max(1.0, Resolution.y * 0.5);

    // 9x (3x3 stratified) supersampling with subpixel coverage majority filtering:
    // keeps resolved {1, 2, 4} Fatou lagoons 100% jewel-bright while suppressing 1-sample subpixel flecks!
    float3 lagoonSum = 0;
    float3 extSum = 0;
    float lagoonHits = 0;
    [unroll]
    for (int sy = -1; sy <= 1; sy++)
    {
        [unroll]
        for (int sx = -1; sx <= 1; sx++)
        {
            float2 subOff = float2(sx, sy) * 0.3333;
            float2 z = HoloCenter + ndc * HoloScale + subOff * pixelSize;
            float isLag;
            float3 sc = EvalChamberlandSample(z, isLag);
            if (isLag > 0.5)
            {
                lagoonSum += sc;
                lagoonHits += 1.0;
            }
            else
            {
                extSum += sc;
            }
        }
    }

    float3 avgLagoon = (lagoonHits > 0.0) ? (lagoonSum / lagoonHits) : float3(0, 0, 0);
    float3 avgExt    = (lagoonHits < 9.0) ? (extSum / (9.0 - lagoonHits)) : float3(0, 0, 0);
    // Isolated 1-2 subpixel hits are sub-pixel Cantor flecks -> suppress smoothly; >= 4 hits -> full resolved lagoon!
    float lagoonCov  = smoothstep(2.2, 6.5, lagoonHits);
    float3 col       = lerp(avgExt * ((9.0 - lagoonHits) / 9.0), avgLagoon, lagoonCov);

    float2 zCenter = HoloCenter + ndc * HoloScale;

    // Fade entire complex field cleanly to #000000 near viewport borders (and for |Im(z)| > 1.15) so outer frame is pure #000000
    float2 edgeDist = min(i.UV, 1.0 - i.UV);
    float borderFade = smoothstep(0.015, 0.10, min(edgeDist.x, edgeDist.y));
    float xFade = smoothstep(0.32, 0.72, zCenter.x) * (1.0 - smoothstep(4.35, 4.95, zCenter.x));
    float yFade = 1.0 - smoothstep(0.95, 1.38, abs(zCenter.y));
    float vignette = borderFade * (0.15 + 0.85 * xFade) * yFade;
    col *= vignette;

    // Tapered hair-thin real axis Im(z) = 0 inside [0.65 .. 4.55] so it floats cleanly in #000000 space
    float axisMask = smoothstep(0.55, 0.90, zCenter.x) * (1.0 - smoothstep(4.25, 4.65, zCenter.x));
    float axisDistPx = abs(zCenter.y) / pixelSize;
    col += float3(0.24, 0.28, 0.36) * exp(-0.95 * axisDistPx * axisDistPx) * 0.28 * axisMask * borderFade;

    float nearN = round(zCenter.x);
    if (nearN >= 1.0 && nearN <= 4.0)
    {
        float2 dPxVec = (zCenter - float2(nearN, 0.0)) / pixelSize;
        float intDistPx = length(dPxVec);
        int nInt = (int)nearN;
        bool isCycle = (nInt == 1 || nInt == 2 || nInt == 4);
        bool isLandmark = true;

        float ringPx = isCycle ? 4.8 : 3.4;
        float markerRing = exp(-1.2 * (intDistPx - ringPx) * (intDistPx - ringPx));
        float markerCore = exp(-0.75 * intDistPx * intDistPx);
        float3 mCol = isCycle ? float3(1.0, 0.86, 0.44) : float3(0.84, 0.88, 0.96);
        col += mCol * (markerCore * 0.85 + markerRing * 0.45) * borderFade;

        // Wide horizontal stadium pill badge (40x22 px stadium capsule) above axis (+32 px)
        if (isLandmark && abs(dPxVec.x) < 25.0 && abs(dPxVec.y - 32.0) < 16.0)
        {
            float2 lp = float2(dPxVec.x, dPxVec.y - 32.0);
            float pillRad = 11.2;
            float spineHalfX = 8.5; // Total width = 2 * (8.5 + 11.2) = 39.4 px, height = 22.4 px -> true horizontal pill!
            float2 qBox = abs(lp) - float2(spineHalfX, 0.0);
            float boxDist = length(max(qBox, 0.0)) + min(max(qBox.x, qBox.y), 0.0) - pillRad;
            float pillFill = 1.0 - smoothstep(-0.7, 0.9, boxDist);
            float pillRing = exp(-1.1 * boxDist * boxDist);
            float3 brdCol = isCycle ? float3(0.78, 0.62, 0.28) : float3(0.36, 0.44, 0.58);
            col = lerp(col, float3(0.010, 0.014, 0.024), pillFill * 0.94);
            col += brdCol * pillRing * 0.78;

            float lbl = NumberLabelAlpha(nInt, lp);
            float3 txtCol = isCycle ? float3(1.0, 0.92, 0.56) : float3(0.92, 0.96, 1.00);
            col = lerp(col, txtCol * 1.22, lbl);
        }
    }

    // Bounded-height elliptical geodesic bridges + directional chevron & traveling comet for 1 -> 4 -> 2 -> 1!
    [loop]
    for (uint a = 0u; a < 28u; a++)
    {
        float4 arc = HoloArcs[a];
        if (arc.w <= 0.001) continue;

        float xMin = min(arc.x, arc.y);
        float xMax = max(arc.x, arc.y);
        float span = xMax - xMin;
        if (span < 1e-4 || zCenter.x < xMin - pixelSize * 8.0 || zCenter.x > xMax + pixelSize * 8.0)
            continue;

        float u = saturate((zCenter.x - xMin) / span);
        // Progress sAlong goes 0 -> 1 from arc.x (start) to arc.y (destination)!
        float sAlong = (arc.y > arc.x) ? u : (1.0 - u);
        float signY = (arc.z > 0.5) ? 1.0 : -1.0;
        float peakH = min(0.72, 0.20 * span + 0.14);
        float yCurve = signY * peakH * 4.0 * u * (1.0 - u);
        float dydx = signY * peakH * 4.0 * (1.0 - 2.0 * u) / span;

        // Perpendicular screen-pixel distance to parabolic bridge
        float dPx = (abs(zCenter.y - yCurve) / sqrt(1.0 + dydx * dydx)) / pixelSize;
        bool isLead = arc.w > 1.02;
        float3 arcCol = (arc.z > 0.5) ? float3(1.0, 0.70, 0.22) : float3(0.28, 0.78, 0.98);

        // Directional traveling pulse + crisp arrowhead chevron at sAlong = 0.56 pointing toward arc.y!
        float pulse = exp(-36.0 * (sAlong - frac(Time * 0.55)) * (sAlong - frac(Time * 0.55)));
        float xMid = lerp(arc.x, arc.y, 0.54);
        float uMid = saturate((xMid - xMin) / span);
        float yMid = signY * peakH * 4.0 * uMid * (1.0 - uMid);
        float dirSign = (arc.y > arc.x) ? 1.0 : -1.0;
        float slopeMid = signY * peakH * 4.0 * (1.0 - 2.0 * uMid) / span;
        float2 fwd = normalize(float2(dirSign, dirSign * slopeMid));
        float2 nrm = float2(-fwd.y, fwd.x);
        float2 pChev = (zCenter - float2(xMid, yMid)) / pixelSize;
        float dWing1 = SegDist(pChev, float2(0, 0), -fwd * 7.5 + nrm * 4.6);
        float dWing2 = SegDist(pChev, float2(0, 0), -fwd * 7.5 - nrm * 4.6);
        float chev = 1.0 - smoothstep(0.6, 1.8, min(dWing1, dWing2));

        if (isLead) arcCol = lerp(arcCol, float3(1.0, 0.96, 0.82), 0.45);
        float widthMul = isLead ? 0.52 : 0.95;
        float gain = (isLead ? 0.82 : (arc.w * 0.40)) * (0.75 + 0.65 * pulse);
        col += arcCol * (exp(-widthMul * dPx * dPx) * gain + chev * 0.85) * borderFade;
    }

    return float4(min(col, 16.0), 1.0);
}

// ============================================================================
// 6. Post-Processing: Bright-Pass, 9-Tap Separable Bloom & Chroma-Preserving Tonemap
// ============================================================================
float4 BrightPS(FSOut i) : SV_Target
{
    float3 c = HdrTex.Sample(LinClamp, i.UV).rgb;
    if (!all(isfinite(c))) c = 0;
    float lum = dot(c, float3(0.2126, 0.7152, 0.0722));
    float knee = smoothstep(0.68, 2.40, lum);
    return float4(min(c * knee, 12.0), 1.0);
}

static const float BlurW[5] = { 0.227027, 0.1945946, 0.1216216, 0.054054, 0.016216 };

float4 BlurHPS(FSOut i) : SV_Target
{
    float2 texel = float2(2.0 / max(1.0, Resolution.x), 0.0);
    float3 sum = HdrTex.Sample(LinClamp, i.UV).rgb * BlurW[0];
    [unroll]
    for (int k = 1; k < 5; k++)
    {
        sum += HdrTex.Sample(LinClamp, i.UV + texel * k).rgb * BlurW[k];
        sum += HdrTex.Sample(LinClamp, i.UV - texel * k).rgb * BlurW[k];
    }
    return float4(sum, 1.0);
}

float4 BlurVPS(FSOut i) : SV_Target
{
    float2 texel = float2(0.0, 2.0 / max(1.0, Resolution.y));
    float3 sum = HdrTex.Sample(LinClamp, i.UV).rgb * BlurW[0];
    [unroll]
    for (int k = 1; k < 5; k++)
    {
        sum += HdrTex.Sample(LinClamp, i.UV + texel * k).rgb * BlurW[k];
        sum += HdrTex.Sample(LinClamp, i.UV - texel * k).rgb * BlurW[k];
    }
    return float4(sum, 1.0);
}

// Luminance-driven tonemap & gamma so deep sapphire-cyan and molten amber-gold retain full jewel saturation!
float4 TonemapPS(FSOut i) : SV_Target
{
    float3 hdr = HdrTex.Sample(LinClamp, i.UV).rgb;
    float3 blm = BloomTex.Sample(LinClamp, i.UV).rgb;
    if (!all(isfinite(hdr))) hdr = 0;
    if (!all(isfinite(blm))) blm = 0;

    float3 combined = (hdr + blm * BloomStrength) * Exposure;
    float peak = max(1e-5, max(combined.r, max(combined.g, combined.b)));
    float mapped = 1.0 - exp(-peak * 0.95);
    // Apply display curve predominantly to scalar brightness so channel ratios (saturation!) stay vivid
    float displayPeak = pow(mapped, 0.62);
    float3 vivid = combined * (displayPeak / peak);

    // Subtle warm ivory core only on extreme incandescent spotlight peaks
    float hot = smoothstep(3.2, 9.5, peak);
    float3 ldr = lerp(vivid, float3(1.0, 0.95, 0.82), hot * 0.45);

    // Subtle 1-LSB dither so obsidian #000000 gradients never band
    uint2 px = (uint2)(i.UV * Resolution);
    float dither = (Hash01(px.x * 1973u + px.y * 9277u + 37u) - 0.5) / 255.0;
    ldr = saturate(ldr + dither);

    return float4(ldr, 1.0);
}
";
}
