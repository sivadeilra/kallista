namespace Kallista.Exhibits.GpuLittoral;

internal static class LittoralShaders
{
    public const string Source = @"
#pragma pack_matrix(row_major)

static const int NX = 256;
static const int NZ = 200;
static const float2 GridDim = float2(256.0, 200.0);

static const float3 BoxMin  = float3(-1.35, 0.00, -1.05);
static const float3 BoxMax  = float3( 1.35, 1.25,  1.05);
static const float3 BoxSpan = float3( 2.70, 1.25,  2.10);

static const float DX = 2.70 / 256.0; // ~0.01055 m (1.05 cm)
static const float DZ = 2.10 / 200.0; // ~0.01050 m (1.05 cm)
static const float Grav = 2.25;       // Froude-scaled coastal gravity for stately ~3.6 s ocean surf periods

struct PlacedObj
{
    float4x4 World;
    float4x4 InvWorld;
    float4 SdfMinAndScale;   // xyz = SdfMin, w = uniformScale
    float4 SdfInvSpanAndMat; // xyz = 1/(SdfMax - SdfMin), w = matKind
};

cbuffer ShoreParams : register(b0)
{
    float4x4 ViewProj;
    float4x4 InvViewProj;
    float4x4 LightViewProj;

    float2 Resolution;
    float Time;
    float Dt;

    float3 CameraPos;
    float Exposure;

    float3 KeyLightDir;
    float SubDt;

    float3 BreezeDir;
    float BreezeSpeed;

    uint PlacedCount;
    uint ActiveObj;
    uint Palette;
    uint Reading;

    float SeaLevel;
    float FoamAmount;
    float ScourStrength;
    float Seed;

    uint FrameIndex;
    uint SprayCount;
    float StarWetness;
    float SceneFade;

    float4 WaveTrain0;      // (amp, freqRad, angleRad, phase)
    float4 WaveTrain1;      // (amp, freqRad, angleRad, phase)
    float4 WashoutParams;   // .x = WashoutCutY, .y = PrevWashoutCutY, .z = EbbSweep, .w = KingTideSurge
    float4 KeyColorAndArc;  // .xyz = live KeyLightColor, .w = LightArc [0,1]

    PlacedObj Objects[6];
};

SamplerState LinearClamp : register(s0);

// -------------------- Shared Helpers --------------------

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
    return (HashU(x) & 0x00ffffffu) / 16777216.0;
}

float Hash21(float2 p)
{
    p = frac(p * float2(443.897, 441.423));
    p += dot(p, p.yx + 19.19);
    return frac((p.x + p.y) * p.x);
}

float Hash31(float3 p)
{
    p = frac(p * float3(443.897, 441.423, 437.195));
    p += dot(p, p.yzx + 19.19);
    return frac((p.x + p.y) * p.z);
}

float Noise2(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    f = f * f * (3.0 - 2.0 * f);
    float a = Hash21(i);
    float b = Hash21(i + float2(1, 0));
    float c = Hash21(i + float2(0, 1));
    float d = Hash21(i + float2(1, 1));
    return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
}

float Noise3(float3 p)
{
    float3 i = floor(p);
    float3 f = frac(p);
    f = f * f * (3.0 - 2.0 * f);
    float n000 = Hash31(i + float3(0,0,0));
    float n100 = Hash31(i + float3(1,0,0));
    float n010 = Hash31(i + float3(0,1,0));
    float n110 = Hash31(i + float3(1,1,0));
    float n001 = Hash31(i + float3(0,0,1));
    float n101 = Hash31(i + float3(1,0,1));
    float n011 = Hash31(i + float3(0,1,1));
    float n111 = Hash31(i + float3(1,1,1));
    float4 nx0 = lerp(float4(n000, n010, n001, n011), float4(n100, n110, n101, n111), f.x);
    float2 nxy = lerp(nx0.xz, nx0.yw, f.y);
    return lerp(nxy.x, nxy.y, f.z);
}

// Cellular Voronoi bubble metric for lacy receding seafoam & focused underwater caustics
float2 Voronoi2(float2 x)
{
    float2 n = floor(x);
    float2 f = frac(x);
    float d1 = 8.0;
    float d2 = 8.0;
    [unroll] for (int j = -1; j <= 1; j++)
    [unroll] for (int i = -1; i <= 1; i++)
    {
        float2 g = float2(float(i), float(j));
        float2 o = float2(Hash21(n + g), Hash21(n + g + 31.7));
        o = 0.5 + 0.42 * sin(Time * 0.65 + 6.2831 * o);
        float2 r = g + o - f;
        float d = dot(r, r);
        if (d < d1) { d2 = d1; d1 = d; }
        else if (d < d2) { d2 = d; }
    }
    return float2(sqrt(d1), sqrt(d2));
}

float2 CellToXZ(int2 c)
{
    return BoxMin.xz + (float2(c) + 0.5) * float2(DX, DZ);
}

float2 XZToUv(float2 xz)
{
    return (xz - BoxMin.xz) / BoxSpan.xz;
}

float BaselineProfile(float2 xz)
{
    float u = saturate((xz.x - BoxMin.x) / BoxSpan.x);
    float profile = 0.020 + 0.335 * pow(u, 1.18) + 0.095 * smoothstep(0.32, 0.96, u);
    float cusp = sin(xz.y * 3.2 + Seed * 0.51) * 0.011 * smoothstep(0.20, 0.78, u);
    return profile + cusp;
}

float WashoutCutHeight(float3 wp, float planeY)
{
    float w = (Noise3(wp * 8.0 + Seed) - 0.5) * 0.046
            + (Noise3(wp * 22.0 - Seed * 1.4) - 0.5) * 0.015;
    return planeY + w;
}

void GetShorePalette(
    uint pal,
    out float3 marbleCol, out float3 basaltCol, out float3 travCol,
    out float3 drySandCol, out float3 waterAbsorb, out float3 deepWaterTint)
{
    if (pal == 1u) // Aegean Marble (luminous marble + pale shell sand + clear turquoise-emerald shallows)
    {
        marbleCol     = float3(0.56, 0.57, 0.59);
        basaltCol     = float3(0.12, 0.13, 0.16);
        travCol       = float3(0.46, 0.45, 0.43);
        drySandCol    = float3(0.76, 0.69, 0.55);
        waterAbsorb   = float3(3.4,  1.15, 1.05);
        deepWaterTint = float3(0.018, 0.072, 0.084);
    }
    else if (pal == 2u) // Volcanic Shore (pale Carrara marble + black Icelandic basalt sand + deep jade-indigo surf)
    {
        marbleCol     = float3(0.72, 0.72, 0.71);
        basaltCol     = float3(0.36, 0.38, 0.42);
        travCol       = float3(0.56, 0.55, 0.53);
        drySandCol    = float3(0.16, 0.16, 0.17);
        waterAbsorb   = float3(4.2,  1.95, 1.65);
        deepWaterTint = float3(0.012, 0.036, 0.052);
    }
    else if (pal == 3u) // Pewter & Amber (weathered limestone + silver-ash sand + moody North-Sea pewter water)
    {
        marbleCol     = float3(0.46, 0.46, 0.45);
        basaltCol     = float3(0.11, 0.11, 0.13);
        travCol       = float3(0.36, 0.36, 0.35);
        drySandCol    = float3(0.64, 0.60, 0.53);
        waterAbsorb   = float3(3.5,  2.45, 2.20);
        deepWaterTint = float3(0.024, 0.036, 0.042);
    }
    else // 0: Atlantic Slate (cool museum marble + deep volcanic basalt + coastal taupe-silica sand + bottle-green Atlantic surf)
    {
        marbleCol     = float3(0.54, 0.56, 0.60);
        basaltCol     = float3(0.080, 0.086, 0.104);
        travCol       = float3(0.45, 0.46, 0.49);
        drySandCol    = float3(0.72, 0.61, 0.46);
        waterAbsorb   = float3(3.9,  1.70, 1.60);
        deepWaterTint = float3(0.016, 0.055, 0.060);
    }
}

float3 SolidAlbedoFromMatKind(float matKind, float3 marbleCol, float3 basaltCol, float3 travCol)
{
    return (matKind < 0.5) ? marbleCol : ((matKind < 1.5) ? basaltCol : travCol);
}

// -------------------- 1. Solid Column Footprint Bake (384 x 304) --------------------

Texture3D<float> ObjSdf0 : register(t0);
Texture3D<float> ObjSdf1 : register(t1);
Texture3D<float> ObjSdf2 : register(t2);
Texture3D<float> ObjSdf3 : register(t3);
Texture3D<float> ObjSdf4 : register(t4);
Texture3D<float> ObjSdf5 : register(t5);

float SampleObjectSdf(uint idx, float3 worldPos)
{
    PlacedObj o = Objects[idx];
    float3 lp = mul(float4(worldPos, 1.0), o.InvWorld).xyz;
    float3 uvw = (lp - o.SdfMinAndScale.xyz) * o.SdfInvSpanAndMat.xyz;
    if (any(uvw < 0.0) || any(uvw > 1.0))
    {
        float3 clamped = saturate(uvw);
        float3 delta = (uvw - clamped) / max(o.SdfInvSpanAndMat.xyz, 1e-4);
        return (length(delta) + 0.03) * o.SdfMinAndScale.w;
    }

    float d = 10.0;
    if (idx == 0)      d = ObjSdf0.SampleLevel(LinearClamp, uvw, 0);
    else if (idx == 1) d = ObjSdf1.SampleLevel(LinearClamp, uvw, 0);
    else if (idx == 2) d = ObjSdf2.SampleLevel(LinearClamp, uvw, 0);
    else if (idx == 3) d = ObjSdf3.SampleLevel(LinearClamp, uvw, 0);
    else if (idx == 4) d = ObjSdf4.SampleLevel(LinearClamp, uvw, 0);
    else if (idx == 5) d = ObjSdf5.SampleLevel(LinearClamp, uvw, 0);
    return d * o.SdfMinAndScale.w;
}

RWTexture2D<float4> SolidColOut : register(u0); // .x = topY, .y = botY, .z = matKind, .w = bulkSolidThickness
RWTexture2D<float4> BedOut      : register(u1); // .x = z_bed, .yzw = linear RGB sand albedo
RWTexture2D<float4> WaterOut    : register(u2); // .x = h, .yz = (hu, hv), .w = rollerEnergy
RWTexture2D<float4> SurfAuxOut  : register(u3); // .x = foam, .y = wetness, .z = stoneWetY, .w = scourAct

[numthreads(16, 16, 1)]
void BakeSolidColumnsCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)NX || id.y >= (uint)NZ) return;
    int2 c = int2(id.xy);
    float2 xz = CellToXZ(c);
    float zBase = BaselineProfile(xz);

    float topY = -1.0;
    float bestMat = 0.0;
    float bulkH = 0.0;
    float dHoriz = 10.0;

    if (PlacedCount > 0u)
    {
        // Evaluate smooth horizontal 3-D SDF right in the active swash layer (zBase + 3.5 cm) for silky immersed-boundary wave deflection!
        float3 probeSwash = float3(xz.x, zBase + 0.035, xz.y);
        [loop] for (uint i = 0; i < PlacedCount; i++)
            dHoriz = min(dHoriz, SampleObjectSdf(i, probeSwash));

        const float dy = 0.018;
        [loop] for (int sy = 0; sy < 62; sy++)
        {
            float y = 0.01 + float(sy) * dy;
            float3 wp = float3(xz.x, y, xz.y);
            float dMin = 10.0;
            float mHit = 0.0;
            [loop] for (uint k = 0; k < PlacedCount; k++)
            {
                float dk = SampleObjectSdf(k, wp);
                if (dk < dMin) { dMin = dk; mHit = Objects[k].SdfInvSpanAndMat.w; }
            }
            if (dMin <= 0.002)
            {
                if (y > topY) { topY = y; bestMat = mHit; }
                if (y >= zBase - 0.01) bulkH += dy;
            }
        }
    }

    // .x = topY, .y = smooth swash-level signed distance dHoriz, .z = matKind, .w = bulkSolidThickness
    SolidColOut[c] = float4(topY, dHoriz, bestMat, bulkH);
}

Texture2D<float4> SolidColTex : register(t6);
Texture2D<float4> BedIn       : register(t7);
Texture2D<float4> WaterIn     : register(t8);
Texture2D<float4> SurfAuxIn   : register(t9);

[numthreads(16, 16, 1)]
void InitShoreCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)NX || id.y >= (uint)NZ) return;
    int2 c = int2(id.xy);
    float2 xz = CellToXZ(c);

    float3 marbleCol, basaltCol, travCol, drySandCol, waterAbsorb, deepWaterTint;
    GetShorePalette(Palette, marbleCol, basaltCol, travCol, drySandCol, waterAbsorb, deepWaterTint);

    float zBed = BaselineProfile(xz) + (Noise2(xz * 14.0 + Seed) - 0.5) * 0.003;
    float3 sandRgb = drySandCol * (0.97 + 0.06 * Noise2(xz * 6.0 - Seed));
    BedOut[c] = float4(zBed, sandRgb);

    float h0 = max(0.0, SeaLevel - zBed);
    WaterOut[c] = float4(h0, 0.0, 0.0, 0.0);

    float initWet = smoothstep(SeaLevel + 0.145, SeaLevel + 0.010, zBed);
    SurfAuxOut[c] = float4(0.0, initWet, SeaLevel + 0.02, h0);
}

// -------------------- 2. Well-Balanced Shallow-Water & Smooth SDF Immersed-Boundary Solver --------------------

float LiveSolidSdf2D(int2 c, float zBed)
{
    float4 sc = SolidColTex[c];
    if (sc.x <= 0.0) return 10.0;
    float2 xz = CellToXZ(c);
    float cutY = WashoutCutHeight(float3(xz.x, sc.x * 0.5, xz.y), WashoutParams.x);
    // Once WashoutCutY drops below the local foreshore + 2 cm, the monument has slumped into sand and no longer deflects water!
    if (cutY <= zBed + 0.020) return 10.0;
    return sc.y;
}

void DesingularizeVel(float h, float2 hu, out float2 vel)
{
    const float eps = 0.0014;
    float h2 = h * h;
    float denom = max(h2 * h2 + eps * eps * eps * eps, 1e-16);
    float invH = (sqrt(2.0) * h) / sqrt(denom);
    vel = hu * invH;
    float spd = length(vel);
    const float maxSpd = 0.88;
    if (spd > maxSpd) vel *= (maxSpd / spd);
}

// Incoming ocean wave elevation & velocity at seaward (-X) boundary
void EvalSeawardWaveMaker(float zCoord, out float etaInc, out float uInc, out float vInc)
{
    float ph0 = WaveTrain0.w - sin(WaveTrain0.z) * zCoord * 2.8;
    float w0 = WaveTrain0.x * (sin(ph0) + 0.18 * sin(2.0 * ph0));

    float ph1 = WaveTrain1.w - sin(WaveTrain1.z) * zCoord * 2.4;
    float w1 = WaveTrain1.x * (sin(ph1) + 0.14 * sin(2.0 * ph1));

    // Gentle King-Tide swash sets during end-of-tableau washout
    float kt = WashoutParams.w;
    float ktWave = kt * 0.026 * sin(Time * 2.20);

    float dEta = w0 + w1 + ktWave;
    etaInc = SeaLevel + dEta;

    float hRef = max(0.055, SeaLevel - 0.022);
    float cPhase = sqrt(Grav * hRef);
    float uMag = (cPhase / hRef) * dEta;
    uInc = uMag * cos(WaveTrain0.z);
    vInc = (cPhase / hRef) * (w0 * sin(WaveTrain0.z) + w1 * sin(WaveTrain1.z));
}

[numthreads(16, 16, 1)]
void WaterStepCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)NX || id.y >= (uint)NZ) return;
    int2 c = int2(id.xy);
    float2 xz = CellToXZ(c);

    float4 bedC = BedIn[c];
    float4 watC = WaterIn[c];
    float zC = bedC.x;
    float hC = clamp(watC.x, 0.0, 0.30);

    // Open non-reflecting side borders (c.y == 0 and c.y == NZ - 1) so oblique swells exit cleanly with ZERO corner spikes!
    if (c.y == 0 || c.y == NZ - 1)
    {
        int2 cInner = int2(c.x, (c.y == 0) ? 1 : (NZ - 2));
        float4 wIn = WaterIn[cInner];
        WaterOut[c] = float4(clamp(wIn.x, 0.0, 0.30), wIn.y, wIn.z * 0.65, wIn.w * 0.8);
        return;
    }

    // Seaward boundary (c.x == 0): Flather radiation wave-maker!
    if (c.x == 0)
    {
        float etaInc, uInc, vInc;
        EvalSeawardWaveMaker(xz.y, etaInc, uInc, vInc);

        int2 cIn = int2(1, c.y);
        float4 watR = WaterIn[cIn];
        float zR = BedIn[cIn].x;
        float hR = clamp(watR.x, 0.0, 0.30);

        float h0 = clamp(etaInc - bedC.x, 0.020, 0.28);
        if (WashoutParams.z > 0.15)
        {
            float drainEta = lerp(etaInc, -0.02, saturate(WashoutParams.z));
            h0 = max(0.0, drainEta - bedC.x);
            uInc = -0.55 * WashoutParams.z;
        }

        float etaR = zR + hR;
        float c0 = sqrt(Grav * max(0.025, h0));
        float uOut = clamp(uInc - (c0 / max(0.04, h0)) * ((etaR - etaInc) * 0.48), -1.25, 1.25);
        WaterOut[c] = float4(h0, h0 * uOut, h0 * vInc, watR.w * 0.6);
        return;
    }

    // Landward back-wall (c.x == NX - 1): dry high berm / open overflow drain
    if (c.x == NX - 1)
    {
        WaterOut[c] = 0.0;
        return;
    }

    int2 cW = int2(c.x - 1, c.y);
    int2 cE = int2(c.x + 1, c.y);
    int2 cS = int2(c.x, c.y - 1);
    int2 cN = int2(c.x, c.y + 1);

    float4 watW = WaterIn[cW], watE = WaterIn[cE], watS = WaterIn[cS], watN = WaterIn[cN];
    float hW = clamp(watW.x, 0.0, 0.30), hE = clamp(watE.x, 0.0, 0.30);
    float hS = clamp(watS.x, 0.0, 0.30), hN = clamp(watN.x, 0.0, 0.30);

    float zW = BedIn[cW].x, zE = BedIn[cE].x, zS = BedIn[cS].x, zN = BedIn[cN].x;

    float2 vC, vW, vE, vS, vN;
    DesingularizeVel(hC, watC.yz, vC);
    DesingularizeVel(hW, watW.yz, vW);
    DesingularizeVel(hE, watE.yz, vE);
    DesingularizeVel(hS, watS.yz, vS);
    DesingularizeVel(hN, watN.yz, vN);

    // --- Pure Continuous Audusse Hydrostatic Reconstruction over Smooth Sand Bed (ZERO stair-step wall jumps!) ---
    float zCE = max(zC, zE);
    float hCE_L = max(0.0, hC + zC - zCE);
    float hCE_R = max(0.0, hE + zE - zCE);
    float aE = max(abs(vC.x) + sqrt(Grav * hCE_L), abs(vE.x) + sqrt(Grav * hCE_R));
    float fE_h  = 0.5 * (hCE_L * vC.x + hCE_R * vE.x) - 0.5 * aE * (hCE_R - hCE_L);
    float fE_hu = 0.5 * (hCE_L * vC.x * vC.x + 0.5 * Grav * hCE_L * hCE_L + hCE_R * vE.x * vE.x + 0.5 * Grav * hCE_R * hCE_R) - 0.5 * aE * (hCE_R * vE.x - hCE_L * vC.x);
    float fE_hv = 0.5 * (hCE_L * vC.x * vC.y + hCE_R * vE.x * vE.y) - 0.5 * aE * (hCE_R * vE.y - hCE_L * vC.y);

    float zWC = max(zW, zC);
    float hWC_L = max(0.0, hW + zW - zWC);
    float hWC_R = max(0.0, hC + zC - zWC);
    float aW = max(abs(vW.x) + sqrt(Grav * hWC_L), abs(vC.x) + sqrt(Grav * hWC_R));
    float fW_h  = 0.5 * (hWC_L * vW.x + hWC_R * vC.x) - 0.5 * aW * (hWC_R - hWC_L);
    float fW_hu = 0.5 * (hWC_L * vW.x * vW.x + 0.5 * Grav * hWC_L * hWC_L + hWC_R * vC.x * vC.x + 0.5 * Grav * hWC_R * hWC_R) - 0.5 * aW * (hWC_R * vC.x - hWC_L * vW.x);
    float fW_hv = 0.5 * (hWC_L * vW.x * vW.y + hWC_R * vC.x * vC.y) - 0.5 * aW * (hWC_R * vC.y - hWC_L * vW.y);

    float zCN = max(zC, zN);
    float hCN_L = max(0.0, hC + zC - zCN);
    float hCN_R = max(0.0, hN + zN - zCN);
    float aN = max(abs(vC.y) + sqrt(Grav * hCN_L), abs(vN.y) + sqrt(Grav * hCN_R));
    float gN_h  = 0.5 * (hCN_L * vC.y + hCN_R * vN.y) - 0.5 * aN * (hCN_R - hCN_L);
    float gN_hu = 0.5 * (hCN_L * vC.x * vC.y + hCN_R * vN.x * vN.y) - 0.5 * aN * (hCN_R * vN.x - hCN_L * vC.x);
    float gN_hv = 0.5 * (hCN_L * vC.y * vC.y + 0.5 * Grav * hCN_L * hCN_L + hCN_R * vN.y * vN.y + 0.5 * Grav * hCN_R * hCN_R) - 0.5 * aN * (hCN_R * vN.y - hCN_L * vC.y);

    float zSC = max(zS, zC);
    float hSC_L = max(0.0, hS + zS - zSC);
    float hSC_R = max(0.0, hC + zC - zSC);
    float aS = max(abs(vS.y) + sqrt(Grav * hSC_L), abs(vC.y) + sqrt(Grav * hSC_R));
    float gS_h  = 0.5 * (hSC_L * vS.y + hSC_R * vC.y) - 0.5 * aS * (hSC_R - hSC_L);
    float gS_hu = 0.5 * (hSC_L * vS.x * vS.y + hSC_R * vC.x * vC.y) - 0.5 * aS * (hSC_R * vC.x - hSC_L * vS.x);
    float gS_hv = 0.5 * (hSC_L * vS.y * vS.y + 0.5 * Grav * hSC_L * hSC_L + hSC_R * vC.y * vC.y + 0.5 * Grav * hSC_R * hSC_R) - 0.5 * aS * (hSC_R * vC.y - hSC_L * vS.y);

    float srcX = 0.5 * Grav * (hCE_L * hCE_L - hWC_R * hWC_R) / DX;
    float srcZ = 0.5 * Grav * (hCN_L * hCN_L - hSC_R * hSC_R) / DZ;

    float hNew = clamp(hC - SubDt * ((fE_h - fW_h) / DX + (gN_h - gS_h) / DZ), 0.0, 0.18);
    // Keep water surface realistic & flat around submerged solids (no upward wedges!)
    float maxPhysH = max(0.0, (SeaLevel + 0.052) - zC);
    hNew = min(hNew, maxPhysH);

    float2 huNew = watC.yz
                 - SubDt * float2((fE_hu - fW_hu) / DX + (gN_hu - gS_hu) / DZ - srcX,
                                  (fE_hv - fW_hv) / DX + (gN_hv - gS_hv) / DZ - srcZ);

    float2 vNext;
    DesingularizeVel(hNew, huNew, vNext);
    float cf = 0.022;
    float fric = 1.0 / (1.0 + SubDt * cf * length(vNext) / max(hNew, 0.004));
    vNext *= fric;

    // Level, wedge-free flow damping around standing solid bases!
    float4 scHere = SolidColTex[c];
    if (scHere.y < 0.032 && WashoutParams.x > zC + 0.04)
    {
        float dE = SolidColTex[cE].y, dW = SolidColTex[cW].y;
        float dN = SolidColTex[cN].y, dS = SolidColTex[cS].y;
        float2 gradD = float2(dE - dW, dN - dS);
        float gLen = length(gradD);
        if (gLen > 1e-5)
        {
            float2 nOut = gradD / gLen;
            float vInto = dot(vNext, -nOut);
            float collar = smoothstep(0.032, -0.010, scHere.y);
            if (vInto > 0.0)
                vNext += nOut * (vInto * collar * 0.55);
            hNew = lerp(hNew, 0.25 * (hW + hE + hS + hN), 0.45 * collar);
        }
    }

    huNew = vNext * hNew;

    // Breaking-wave roller detection strictly on advancing wave-crest bores (no upright foam wedges on solids!)
    float etaW = zW + hW, etaE = zE + hE;
    float boreSlope = (hNew > 0.008 && vNext.x > 0.12) ? max(0.0, (etaW - etaE) / (2.0 * DX)) : 0.0;
    float breakGen = saturate((boreSlope - 0.14) * 3.0) * saturate(vNext.x * 1.8);

    if (breakGen > 0.04 && hNew > 0.004)
    {
        float2 huAvg = 0.25 * (watW.yz + watE.yz + watS.yz + watN.yz);
        huNew = lerp(huNew, huAvg, saturate(breakGen * SubDt * 12.0));
    }

    float rollerNew = max(0.0, watC.w * exp(-SubDt * 3.6) + breakGen * SubDt * 4.8);
    if (hNew < 0.0003)
    {
        hNew = 0.0;
        huNew = 0.0;
        rollerNew = 0.0;
    }

    WaterOut[c] = float4(hNew, huNew, min(rollerNew, 1.2));
}

// -------------------- 3. Foam Advection, Capillary Wetness, Scour Moats & King-Tide Slump --------------------

[numthreads(16, 16, 1)]
void SurfAndBedCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)NX || id.y >= (uint)NZ) return;
    int2 c = int2(id.xy);
    float2 xz = CellToXZ(c);

    float3 marbleCol, basaltCol, travCol, drySandCol, waterAbsorb, deepWaterTint;
    GetShorePalette(Palette, marbleCol, basaltCol, travCol, drySandCol, waterAbsorb, deepWaterTint);

    float4 bedC = BedIn[c];
    float4 watC = WaterIn[c];
    float4 auxC = SurfAuxIn[c];
    float4 sc   = SolidColTex[c];

    float zBed = bedC.x;
    float3 bedRgb = bedC.yzw;
    float h = watC.x;
    float2 vel; DesingularizeVel(h, watC.yz, vel);
    float spd = length(vel);

    // 1. Semi-Lagrangian surface seafoam advection + breaking crest injection + cellular decay
    float2 backXZ = xz - vel * (Dt * 0.90);
    float2 backUv = saturate(XZToUv(backXZ));
    float advFoam = SurfAuxIn.SampleLevel(LinearClamp, backUv, 0).x;

    // Localized seafoam ONLY on active breaking bores and the thin advancing swash lip (zero on exposed sand!)
    bool isWet = (h > 0.0018);
    float swashRim = (h > 0.0015 && h < 0.0060 && vel.x > 0.24) ? 0.42 : 0.0;
    float foamGen = (saturate(watC.w - 0.22) * 0.95 + swashRim) * FoamAmount;
    float newFoam = isWet ? saturate(advFoam * exp(-Dt * 1.85) + foamGen * Dt * 1.10) : 0.0;

    // 2. Capillary foreshore sand wetness (instant saturation under swash + 1.5 cm capillary wick + 15s drying!)
    int2 cW = int2(max(0, c.x - 1), c.y);
    int2 cE = int2(min(NX - 1, c.x + 1), c.y);
    int2 cS = int2(c.x, max(0, c.y - 1));
    int2 cN = int2(c.x, min(NZ - 1, c.y + 1));

    float maxNbrWet = max(max(SurfAuxIn[cW].y, SurfAuxIn[cE].y), max(SurfAuxIn[cS].y, SurfAuxIn[cN].y));
    float wick = (h > 0.0008) ? 1.0 : (maxNbrWet > 0.92 ? 0.35 * Dt : 0.0);
    float newWet = isWet ? 1.0 : saturate(auxC.y * exp(-Dt / 15.5) + wick);

    // 3. Stone high-water capillary memory (diffuses into solid footprints so wet rims glisten up statue plinths!)
    float nbrStoneWet = max(max(SurfAuxIn[cW].z, SurfAuxIn[cE].z), max(SurfAuxIn[cS].z, SurfAuxIn[cN].z));
    float currEta = isWet ? (zBed + h + watC.w * 0.035) : -1.0;
    float targetStoneWet = max(currEta, (sc.x > 0.0) ? (nbrStoneWet - 0.004) : -1.0);
    float newStoneWetY = max(zBed - 0.02, max(targetStoneWet, auxC.z - Dt * 0.011));

    // 4. Coupled Foreshore Morphodynamics: horseshoe scour moats, backwash rills, repose slumping & King-Tide washout!
    float4 bW = BedIn[cW], bE = BedIn[cE], bS = BedIn[cS], bN = BedIn[cN];
    float zAvg = 0.25 * (bW.x + bE.x + bS.x + bN.x);
    float3 rgbAvg = 0.25 * (bW.yzw + bE.yzw + bS.yzw + bN.yzw);

    // Advect bed color & subtle bedload sediment along bottom flow shear when speed exceeds threshold
    float shear = (h > 0.002) ? saturate((spd - 0.24) * 1.4) * ScourStrength : 0.0;
    // Horseshoe vortex scour around solid monument bases
    bool nearSolidEdge = (sc.x <= 0.0) && (SolidColTex[cE].x > 0.0 || SolidColTex[cW].x > 0.0 || SolidColTex[cN].x > 0.0 || SolidColTex[cS].x > 0.0);
    if (nearSolidEdge && h > 0.004)
        shear += saturate(spd * 1.6) * 0.45 * ScourStrength;

    // Subtle dendritic rill carving during fast thin retreating backwash (vel.x < -0.18, thin h)
    float rillNoise = sin(xz.y * 46.0 + Noise2(xz * 12.0) * 4.5);
    float backwashRill = (vel.x < -0.18 && h > 0.0015 && h < 0.028)
        ? (rillNoise * 0.0022 * saturate(-vel.x) * Dt * ScourStrength)
        : 0.0;

    float scourDelta = -nearSolidEdge * shear * 0.0065 * Dt + backwashRill;

    // King-Tide Washout: as WashoutCutY descends across a solid column, convert that solid slice
    // into a broad, slumping mound of sand in the EXACT SAME RGB COLOR as that solid!
    bool slumpingPhase = (WashoutParams.x < 1.25 && WashoutParams.z < 0.15);
    float maxSlope = slumpingPhase ? (0.18 * DX) : (isWet ? (0.36 * DX) : (0.66 * DX));
    float diffAvg = zAvg - zBed;
    float slump = 0.0;
    if (abs(diffAvg) > maxSlope)
        slump = (diffAvg - sign(diffAvg) * maxSlope) * (slumpingPhase ? 0.68 : (isWet ? 0.42 : 0.22));

    float eqRelax = (BaselineProfile(xz) - zBed) * (0.012 * Dt);
    float newZ = zBed + scourDelta + slump + eqRelax;
    float3 newRgb = bedRgb;

    if (shear > 0.02 && h > 0.002)
    {
        float2 sedFromUv = saturate(XZToUv(xz - vel * (Dt * 0.65)));
        float3 upRgb = BedIn.SampleLevel(LinearClamp, sedFromUv, 0).yzw;
        newRgb = lerp(newRgb, upRgb, saturate(shear * Dt * 3.5));
    }
    if (abs(slump) > 1e-5)
        newRgb = lerp(newRgb, rgbAvg, saturate(abs(slump) * (slumpingPhase ? 65.0 : 35.0)));

    if (WashoutParams.x < 1.25 && sc.w > 0.002 && sc.x > 0.0)
    {
        float cutCurr = WashoutCutHeight(float3(xz.x, sc.x * 0.5, xz.y), WashoutParams.x);
        float cutPrev = WashoutCutHeight(float3(xz.x, sc.x * 0.5, xz.y), WashoutParams.y);
        float topPrev = clamp(cutPrev, zBed, sc.x);
        float topCurr = clamp(cutCurr, zBed, sc.x);
        float dSlice = max(0.0, topPrev - topCurr);
        if (dSlice > 0.0)
        {
            float addSandH = dSlice * 0.85;
            float3 exactSolidRgb = SolidAlbedoFromMatKind(sc.z, marbleCol, basaltCol, travCol);
            newZ += addSandH;
            newRgb = lerp(newRgb, exactSolidRgb, saturate(addSandH * 28.0));
        }
    }

    // Final EbbClear: wash slumped monument sand bars & color ribbons completely out to sea (-X)!
    if (WashoutParams.z > 0.05)
    {
        float ebb = WashoutParams.z;
        float2 landwardUv = saturate(XZToUv(xz + float2(0.85 * ebb * Dt, 0.0)));
        float4 upShore = BedIn.SampleLevel(LinearClamp, landwardUv, 0);
        float3 targetSand = drySandCol * (0.97 + 0.06 * Noise2(xz * 6.0 - Seed));
        newZ = lerp(newZ, BaselineProfile(xz), saturate(ebb * Dt * 1.85));
        newRgb = lerp(lerp(newRgb, upShore.yzw, saturate(ebb * Dt * 3.0)), targetSand, saturate(ebb * Dt * 1.35));
    }

    // Smooth 5-tap display water depth (.w) — continuous everywhere since WaterIn is smooth across SDF boundaries!
    float dispH = 0.44 * h + 0.14 * (WaterIn[cW].x + WaterIn[cE].x + WaterIn[cS].x + WaterIn[cN].x);

    newZ = clamp(newZ, 0.005, 0.65);
    BedOut[c] = float4(newZ, newRgb);
    SurfAuxOut[c] = float4(newFoam, newWet, newStoneWetY, max(0.0, dispH));
}

// -------------------- 4. GPU Shore & Surf Audio/Starfish Probes (16 slots) --------------------

StructuredBuffer<float4> ProbePoints : register(t10);
RWStructuredBuffer<float4> ProbeResults : register(u4);

[numthreads(16, 1, 1)]
void SampleShoreProbesCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 16u) return;

    // Slots 0..5: Starfish center + 5 arm tips -> (z_bed, waterDepth, u, v)
    if (id.x < 6u)
    {
        float2 xz = ProbePoints[id.x].xz;
        float2 uv = saturate(XZToUv(xz));
        float zB = BedIn.SampleLevel(LinearClamp, uv, 0).x;
        float4 w = WaterIn.SampleLevel(LinearClamp, uv, 0);
        float2 vel; DesingularizeVel(max(0.0, w.x), w.yz, vel);
        ProbeResults[id.x] = float4(zB, w.x, vel.x, vel.y);
        return;
    }

    // Slots 6..15: 10 shoreline transects + diagnostic probe on slot 15
    // Slots 6..15: 10 shoreline transects sampling live surf break, backwash flow, foam fizz & bore X-pan for LittoralAudio!
    float fracIdx = float(id.x - 6u) / 9.0;
    float sampleX = lerp(-1.15, 0.65, fracIdx);
    float surfAcc = 0.0, backAcc = 0.0, foamAcc = 0.0;
    [unroll] for (int k = 0; k < 5; k++)
    {
        float sampleZ = lerp(-0.80, 0.80, float(k) / 4.0);
        float2 uv = saturate(XZToUv(float2(sampleX, sampleZ)));
        float4 w = WaterIn.SampleLevel(LinearClamp, uv, 0);
        float4 ax = SurfAuxIn.SampleLevel(LinearClamp, uv, 0);
        float2 vel; DesingularizeVel(max(0.0, w.x), w.yz, vel);
        surfAcc += w.w;
        backAcc += (vel.x < -0.08 && w.x > 0.001) ? (-vel.x * saturate(w.x * 28.0)) : 0.0;
        foamAcc += ax.x;
    }
    ProbeResults[id.x] = float4(surfAcc * 0.2, backAcc * 0.2, foamAcc * 0.2, sampleX);
}

// -------------------- 5. Ballistic Sea-Spray & Spindrift Particles (65,536) --------------------

struct SprayDrop
{
    float3 Pos;
    float Life; // <= 0 inactive; > 0 remaining normalized life
    float3 Vel;
    float Seed;
};

RWStructuredBuffer<SprayDrop> SprayRW : register(u0);
StructuredBuffer<SprayDrop> SpraySRV : register(t12);

[numthreads(256, 1, 1)]
void SprayInitCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= SprayCount) return;
    SprayDrop d;
    d.Pos = float3(-2.0, -1.0, 0.0);
    d.Life = 0.0;
    d.Vel = 0.0;
    d.Seed = Hash01(id.x * 747796405u + 2891336453u);
    SprayRW[id.x] = d;
}

[numthreads(256, 1, 1)]
void SprayStepCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= SprayCount) return;
    SprayDrop d = SprayRW[id.x];
    uint rng = HashU(id.x * 1664525u + FrameIndex * 1013904223u);

    if (d.Life <= 0.0)
    {
        // Sparse, delicate spindrift mist ONLY from strong breaking wave crests (no comb-like wall dashes!)
        float2 rxz = float2(lerp(BoxMin.x + 0.12, 0.48, Hash01(rng + 3u)),
                            lerp(BoxMin.z + 0.08, BoxMax.z - 0.08, Hash01(rng + 11u)));
        float2 uv = saturate(XZToUv(rxz));
        float4 wat = WaterIn.SampleLevel(LinearClamp, uv, 0);
        if (wat.w > 0.48 && wat.x > 0.012 && Hash01(rng + 19u) < saturate((wat.w - 0.45) * 0.030) * FoamAmount)
        {
            float zB = BedIn.SampleLevel(LinearClamp, uv, 0).x;
            float2 wVel; DesingularizeVel(wat.x, wat.yz, wVel);
            float upKick = lerp(0.20, 0.46, Hash01(rng + 29u));
            float3 jitterV = (float3(Hash01(rng + 37u), 0.3, Hash01(rng + 43u)) - 0.5) * 0.38;

            d.Pos = float3(rxz.x, zB + wat.x + 0.008, rxz.y);
            d.Vel = float3(wVel.x * 0.55, upKick, wVel.y * 0.55) + BreezeDir * (BreezeSpeed * 0.18) + jitterV;
            d.Life = lerp(0.35, 0.72, Hash01(rng + 53u));
        }
        SprayRW[id.x] = d;
        return;
    }

    // Ballistic sea-spray flight with light coastal breeze drag
    float3 relAir = BreezeDir * BreezeSpeed - d.Vel;
    d.Vel += (float3(0.0, -4.4, 0.0) + relAir * 1.35) * Dt;
    d.Pos += d.Vel * Dt;
    d.Life -= Dt * 0.95;

    if (any(d.Pos < BoxMin) || any(d.Pos > BoxMax))
    {
        d.Life = 0.0;
    }
    else
    {
        float2 uv = saturate(XZToUv(d.Pos.xz));
        float surfY = BedIn.SampleLevel(LinearClamp, uv, 0).x + max(0.0, WaterIn.SampleLevel(LinearClamp, uv, 0).x);
        if (d.Pos.y <= surfY)
            d.Life = 0.0;
    }

    SprayRW[id.x] = d;
}

// -------------------- 6. Rendering: Shadow Map, Wet-Stone/Starfish Meshes & Refractive Surf Raymarcher --------------------

Texture2D<float2> ShadowMapTex : register(t11); // .x = light NDC depth, .y = caster opacity

float SampleShadowMapPCF(float3 worldPos, float3 biasDir, int tapCount)
{
    float4 lClip = mul(float4(worldPos + biasDir * 0.007, 1.0), LightViewProj);
    float3 ndc = lClip.xyz / max(1e-5, lClip.w);
    float2 uv = float2(ndc.x * 0.5 + 0.5, -ndc.y * 0.5 + 0.5);
    if (any(uv < 0.002) || any(uv > 0.998) || ndc.z <= 0.0 || ndc.z >= 1.0)
        return 1.0;

    float2 baseTexel = uv * 1024.0;
    float rot = Hash31(floor(worldPos * 512.0)) * 6.2831853;
    float zRecv = ndc.z - 0.0025;
    float occSum = 0.0;
    float invN = 1.0 / float(tapCount);

    [loop] for (int i = 0; i < tapCount; i++)
    {
        float r = sqrt((float(i) + 0.5) * invN) * 2.1;
        float theta = float(i) * 2.3999632 + rot;
        int2 px = clamp(int2(baseTexel + float2(cos(theta), sin(theta)) * r), int2(0, 0), int2(1023, 1023));
        float2 sm = ShadowMapTex.Load(int3(px, 0));
        if (zRecv > sm.x) occSum += sm.y;
    }
    return clamp(1.0 - (occSum * invN) * 0.92, 0.08, 1.0);
}

// Soft, natural refracted wave-ripple caustics (no honeycomb Voronoi net!)
float EvalWaterCaustics(float2 xz, float waterDepth)
{
    float w1 = sin(dot(xz, float2(26.0,  11.0)) - Time * 2.1 + Noise2(xz * 9.0) * 2.8);
    float w2 = sin(dot(xz, float2(18.0, -21.0)) - Time * 1.7 + Noise2(xz * 11.0 + 5.2) * 2.5);
    float focus = pow(saturate(0.5 + 0.25 * (w1 + w2)), 5.0);
    float depthMask = saturate(waterDepth * 16.0) * exp(-waterDepth * 3.5);
    return focus * depthMask * 0.42;
}

struct MeshVsIn
{
    float3 Pos    : POSITION;
    float Ao      : TEXCOORD0;
    float3 Normal : NORMAL;
    float Curv    : TEXCOORD1;
};

struct MeshPsIn
{
    float4 PosH        : SV_Position;
    float3 WorldPos    : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 AoCurv      : TEXCOORD2;
};

MeshPsIn MeshVS(MeshVsIn vin)
{
    float4 wp;
    float3 wn;
    if (ActiveObj < 6u)
    {
        PlacedObj o = Objects[ActiveObj];
        wp = mul(float4(vin.Pos, 1.0), o.World);
        // Liquefaction subsidence during King-Tide Washout: undermined monuments sink steadily into their wet sand mounds!
        if (WashoutParams.x < 0.96)
        {
            float sinkProg = saturate((0.96 - WashoutParams.x) / 0.96);
            wp.y -= sinkProg * sinkProg * 0.28;
        }
        wn = normalize(mul(float4(vin.Normal, 0.0), o.World).xyz);
    }
    else
    {
        // Dynamic world-space witnesses: Chime/Staff (6), Vexillum (7), Pennant (8), Persistent Starfish (9)
        wp = float4(vin.Pos, 1.0);
        if (ActiveObj == 9u)
        {
            // Conform every Starfish vertex directly to the exact current-frame GPU sand bed so it NEVER sinks!
            float zStarBed = BedIn.SampleLevel(LinearClamp, saturate(XZToUv(vin.Pos.xz)), 0).x;
            wp.y += zStarBed + 0.003;
        }
        wn = normalize(vin.Normal);
    }

    MeshPsIn oOut;
    oOut.PosH = mul(wp, ViewProj);
    oOut.WorldPos = wp.xyz;
    oOut.WorldNormal = wn;
    oOut.AoCurv = float2(vin.Ao, vin.Curv);
    return oOut;
}

MeshPsIn ShadowVS(MeshVsIn vin)
{
    float4 wp = (ActiveObj < 6u) ? mul(float4(vin.Pos, 1.0), Objects[ActiveObj].World) : float4(vin.Pos, 1.0);
    if (ActiveObj < 6u && WashoutParams.x < 0.96)
    {
        float sinkProg = saturate((0.96 - WashoutParams.x) / 0.96);
        wp.y -= sinkProg * sinkProg * 0.28;
    }
    if (ActiveObj == 9u)
    {
        float zStarBed = BedIn.SampleLevel(LinearClamp, saturate(XZToUv(vin.Pos.xz)), 0).x;
        wp.y += zStarBed + 0.003;
    }
    MeshPsIn oOut;
    oOut.PosH = mul(wp, LightViewProj);
    oOut.WorldPos = wp.xyz;
    oOut.WorldNormal = vin.Normal;
    oOut.AoCurv = float2(vin.Ao, vin.Curv);
    return oOut;
}

float2 ShadowPS(MeshPsIn pin) : SV_Target0
{
    if (ActiveObj < 6u)
    {
        if (pin.WorldPos.y > WashoutCutHeight(pin.WorldPos, WashoutParams.x))
            discard;
    }
    float opacity = (ActiveObj < 6u) ? 1.0 : ((ActiveObj == 6u) ? 0.92 : ((ActiveObj == 9u) ? 0.55 : 0.78));
    return float2(saturate(pin.PosH.z), opacity);
}

struct MeshPsOut
{
    float4 Color   : SV_Target0;
    float  RayDist : SV_Target1;
};

MeshPsOut MeshPS(MeshPsIn pin, bool isFrontFace : SV_IsFrontFace)
{
    // King-Tide washout applies ONLY to static monuments & polyhedra (ActiveObj < 6),
    // never to the Starfish (9), Chimes (6), or Coastal Standard (7/8)!
    float cutWash = 10.0;
    if (ActiveObj < 6u)
    {
        cutWash = WashoutCutHeight(pin.WorldPos, WashoutParams.x);
        if (pin.WorldPos.y > cutWash)
            discard;
    }

    float3 N = normalize(pin.WorldNormal);
    if (!isFrontFace && ActiveObj >= 6u && ActiveObj != 9u) N = -N;
    float3 V = normalize(CameraPos - pin.WorldPos);
    float3 L = normalize(KeyLightDir);
    float3 H = normalize(L + V);

    float3 marbleCol, basaltCol, travCol, drySandCol, waterAbsorb, deepWaterTint;
    GetShorePalette(Palette, marbleCol, basaltCol, travCol, drySandCol, waterAbsorb, deepWaterTint);

    float shadow = SampleShadowMapPCF(pin.WorldPos, N, 9);
    float ndl = saturate(dot(N, L));
    float3 keyCol = KeyColorAndArc.xyz;
    float3 fillCol = lerp(float3(0.14, 0.17, 0.21), float3(0.11, 0.15, 0.23), KeyColorAndArc.w);
    float3 rimDir = normalize(float3(-L.x, 0.35, -L.z));
    float rim = pow(1.0 - saturate(dot(N, V)), 3.2) * saturate(dot(N, rimDir) * 0.6 + 0.4);

    float2 shoreUv = saturate(XZToUv(pin.WorldPos.xz));
    float4 surfAux = SurfAuxIn.SampleLevel(LinearClamp, shoreUv, 0);
    float4 watHere = WaterIn.SampleLevel(LinearClamp, shoreUv, 0);
    float zBedHere = BedIn.SampleLevel(LinearClamp, shoreUv, 0).x;
    float waterEta = zBedHere + watHere.x;

    // 1. Persistent Intertidal Starfish (ActiveObj == 9u): textured terracotta-ochre dermal ossicles & wet sheen!
    if (ActiveObj == 9u)
    {
        float bump = Noise3(pin.WorldPos * 185.0);
        float tubercles = smoothstep(0.60, 0.92, bump) * pin.AoCurv.y;
        float3 baseSkin = (Palette == 2u)
            ? float3(0.66, 0.22, 0.11)  // vivid burnt-coral sea star against black volcanic sand!
            : float3(0.64, 0.25, 0.12); // rich warm terracotta-coral Asterias
        float3 spineDots = float3(0.86, 0.76, 0.60);
        float3 starAlbedo = lerp(baseSkin * (0.90 + 0.20 * Noise3(pin.WorldPos * 65.0)), spineDots, tubercles * 0.62);

        // Sample shadow slightly above the starfish so its own dermal ridges never self-occlude its coral skin!
        float starSh = max(0.45, SampleShadowMapPCF(pin.WorldPos + float3(0.0, 0.022, 0.0), float3(0.0, 1.0, 0.0), 5));
        float wetStar = max(StarWetness, smoothstep(waterEta + 0.015, waterEta - 0.005, pin.WorldPos.y));
        starAlbedo *= lerp(1.0, 0.78, wetStar * 0.50);

        float wrapS = saturate((dot(N, L) + 0.35) / 1.35);
        float specS = pow(saturate(dot(N, H)), lerp(18.0, 58.0, wetStar)) * lerp(0.05, 0.30, wetStar) * starSh;
        float caustS = (watHere.x > 0.002 && pin.WorldPos.y < waterEta)
            ? EvalWaterCaustics(pin.WorldPos.xz, waterEta - pin.WorldPos.y) * starSh * 0.45 : 0.0;

        float aoS = lerp(0.42, 1.0, saturate(pin.AoCurv.x));
        float3 starCol = starAlbedo * (keyCol * (ndl * 0.74 + wrapS * 0.24 + caustS) * starSh + fillCol * aoS * 1.25)
                       + float3(1.0, 0.96, 0.90) * specS
                       + starAlbedo * rim * 0.24;

        MeshPsOut sOut;
        sOut.Color = float4(starCol, 1.0);
        sOut.RayDist = length(pin.WorldPos - CameraPos);
        return sOut;
    }

    // 2. Coastal Sea-Chimes, Staff & Banner (ActiveObj == 6, 7, 8)
    if (ActiveObj >= 6u)
    {
        float aoDyn = lerp(0.30, 1.0, abs(pin.AoCurv.x));
        float3 dynCol;
        if (ActiveObj == 6u)
        {
            if (pin.AoCurv.x >= 0.0)
            {
                // Salt-patinated sea bronze (subtle verdigris hint on lower staff/tubes)
                float3 bronze = float3(0.40, 0.32, 0.21) * (0.94 + 0.12 * Noise3(pin.WorldPos * 95.0));
                float specB = pow(saturate(dot(N, H)), 36.0) * 0.44 * shadow;
                dynCol = bronze * (keyCol * (ndl * 0.82 + 0.10) * shadow + fillCol * aoDyn * 1.25)
                       + float3(0.92, 0.80, 0.56) * specB
                       + float3(0.40, 0.30, 0.15) * saturate(pin.AoCurv.y);
            }
            else
            {
                float3 wood = float3(0.16, 0.12, 0.09);
                dynCol = wood * (keyCol * ndl * 0.80 * shadow + fillCol * aoDyn * 1.2)
                       + pow(saturate(dot(N, H)), 18.0) * 0.08 * shadow;
            }
        }
        else
        {
            float weave = (Noise3(pin.WorldPos * 240.0) - 0.5) * 0.08;
            float border = smoothstep(0.052, 0.020, pin.AoCurv.y);
            float3 clothBase = (ActiveObj == 7u)
                ? lerp(float3(0.40, 0.12, 0.10), float3(0.54, 0.40, 0.22), border * 0.65) * (1.0 + weave)
                : lerp(float3(0.60, 0.57, 0.50), float3(0.42, 0.40, 0.36), border * 0.55) * (1.0 + weave);
            float backLight = saturate(dot(-N, L)) * 0.34 * shadow;
            float wrapC = saturate((dot(N, L) + 0.22) / 1.22);
            dynCol = clothBase * (keyCol * (wrapC * 0.80 + backLight) * shadow + fillCol * aoDyn * 1.15);
        }

        MeshPsOut dOut;
        dOut.Color = float4(dynCol, 1.0);
        dOut.RayDist = length(pin.WorldPos - CameraPos);
        return dOut;
    }

    // 3. Static Sculptures & Dark-Basalt Platonic Solids with Crystalline Stone Grain & Capillary Wet-Line!
    float matKind = Objects[ActiveObj].SdfInvSpanAndMat.w;
    float3 baseAlbedo = SolidAlbedoFromMatKind(matKind, marbleCol, basaltCol, travCol);
    float coarseVein = (Noise3(pin.WorldPos * 19.0) - 0.5) * ((matKind > 0.5 && matKind < 1.5) ? 0.14 : 0.07);
    float fineSpark  = (Noise3(pin.WorldPos * 165.0) - 0.5) * ((matKind > 0.5 && matKind < 1.5) ? 0.11 : 0.04);
    baseAlbedo *= (0.96 + coarseVein + fineSpark);

    // Capillary wet-line up the stone where recent wave sets surged (no vertical foam wedges climbing walls!)
    float wetCapEdge = surfAux.z + (Noise3(pin.WorldPos * 28.0) - 0.5) * 0.018;
    float stoneWet = smoothstep(wetCapEdge + 0.022, wetCapEdge - 0.012, pin.WorldPos.y);
    float darkFactor = (matKind < 0.5) ? 0.68 : 0.50;
    float3 albedo = lerp(baseAlbedo, baseAlbedo * darkFactor, stoneWet);

    float ao = lerp(0.25, 1.0, pin.AoCurv.x);
    float wrap = saturate((dot(N, L) + 0.25) / 1.25);
    float specPow = lerp((matKind > 0.5 && matKind < 1.5) ? 40.0 : 22.0, 76.0, stoneWet);
    float specAmt = lerp((matKind > 0.5 && matKind < 1.5) ? 0.14 : 0.06, 0.38, stoneWet);
    float spec = pow(saturate(dot(N, H)), specPow) * specAmt * shadow;

    float subCaust = (watHere.x > 0.002 && pin.WorldPos.y < waterEta)
        ? EvalWaterCaustics(pin.WorldPos.xz, waterEta - pin.WorldPos.y) * shadow * 0.55 : 0.0;

    float3 col = albedo * (keyCol * (ndl * 0.78 + wrap * 0.16 + subCaust) * shadow + fillCol * ao)
               + float3(0.22, 0.25, 0.30) * rim * ao * (0.36 + 0.22 * stoneWet)
               + spec;

    // Solid, cohesive wet-sand slumping during King-Tide Washout (matched cap & flank shading so solids NEVER look like open hollow shells!)
    bool slumpingNow = (WashoutParams.x < 0.95);
    float washProg = slumpingNow ? saturate((0.95 - WashoutParams.x) / 0.95) : 0.0;
    float rimBand = slumpingNow ? smoothstep(cutWash - 0.14, cutWash - 0.002, pin.WorldPos.y) : 0.0;
    if (slumpingNow)
    {
        float3 capPos = !isFrontFace ? float3(pin.WorldPos.x, cutWash, pin.WorldPos.z) : pin.WorldPos;

        float3 granN = normalize(float3(0.0, 1.0, 0.0)
                     + (float3(Noise3(capPos * 190.0), 0.0, Noise3(capPos * 190.0 + 31.1)) - 0.5) * 0.30);
        float capShadow = SampleShadowMapPCF(capPos + float3(0.0, 0.02, 0.0), float3(0.0, 1.0, 0.0), 5);
        float gNdl = saturate(dot(granN, L));
        float gWrap = saturate((dot(granN, L) + 0.25) / 1.25);

        float3 stoneSandAlbedo = lerp(baseAlbedo, drySandCol * 0.55, washProg * 0.35) * lerp(1.0, darkFactor, 0.55);
        float3 capCol = stoneSandAlbedo * (keyCol * (gNdl * 0.76 + gWrap * 0.18) * capShadow + fillCol * 0.68);
        // Also soften outer side walls toward wet stone-sand so cap & flanks form one seamless solid mound!
        col = !isFrontFace ? capCol : lerp(lerp(col, capCol, washProg * 0.45), capCol, rimBand * 0.95);
    }

    MeshPsOut pout;
    pout.Color = float4(col, 1.0);
    pout.RayDist = length(pin.WorldPos - CameraPos);
    return pout;
}

// ---------- 7. Fullscreen Foreshore & Refractive/Reflective Surf Raymarcher ----------

struct FsOut
{
    float4 PosH : SV_Position;
    float2 Uv   : TEXCOORD0;
};

FsOut FullscreenVS(uint vid : SV_VertexID)
{
    float2 uv = float2((vid << 1) & 2, vid & 2);
    FsOut o;
    o.Uv = uv;
    o.PosH = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
    return o;
}

Texture2D<float>  MeshDistTex  : register(t13);
Texture2D<float4> MeshColorTex : register(t14); // opaque pass copy so water refracts & wet sand reflects statues/starfish!

bool RayBoxIntersect(float3 ro, float3 rd, float3 bmin, float3 bmax, out float tEnter, out float tExit)
{
    float3 invD = 1.0 / rd;
    float3 t0 = (bmin - ro) * invD;
    float3 t1 = (bmax - ro) * invD;
    float3 tsmaller = min(t0, t1);
    float3 tbigger = max(t0, t1);
    tEnter = max(0.0, max(tsmaller.x, max(tsmaller.y, tsmaller.z)));
    tExit = min(tbigger.x, min(tbigger.y, tbigger.z));
    return tExit > tEnter;
}

void SampleShoreState(float2 xz, out float zBed, out float3 bedRgb, out float hWater, out float2 vel, out float roller, out float4 aux)
{
    float2 uv = saturate(XZToUv(xz));
    float4 b = BedIn.SampleLevel(LinearClamp, uv, 0);
    float4 w = WaterIn.SampleLevel(LinearClamp, uv, 0);
    aux = SurfAuxIn.SampleLevel(LinearClamp, uv, 0);
    zBed = b.x;
    bedRgb = b.yzw;
    // Use solid-extrapolated smooth display depth aux.w so water meets meshes with zero jagged fringes!
    hWater = max(0.0, aux.w);
    DesingularizeVel(max(0.0, w.x), w.yz, vel);
    roller = w.w;
}

float TopSurfaceHeight(float2 xz)
{
    float2 uv = saturate(XZToUv(xz));
    float zB = BedIn.SampleLevel(LinearClamp, uv, 0).x;
    float hW = max(0.0, SurfAuxIn.SampleLevel(LinearClamp, uv, 0).w);
    return zB + hW;
}

float3 CalcBedNormal(float2 xz)
{
    float e = DX * 1.35;
    float hL = BedIn.SampleLevel(LinearClamp, saturate(XZToUv(xz - float2(e, 0))), 0).x;
    float hR = BedIn.SampleLevel(LinearClamp, saturate(XZToUv(xz + float2(e, 0))), 0).x;
    float hD = BedIn.SampleLevel(LinearClamp, saturate(XZToUv(xz - float2(0, e))), 0).x;
    float hU = BedIn.SampleLevel(LinearClamp, saturate(XZToUv(xz + float2(0, e))), 0).x;
    return normalize(float3(hL - hR, 2.0 * e, hD - hU));
}

float3 CalcWaterNormal(float2 xz, float hWater, float2 vel, float roller)
{
    float e = DX * 1.45;
    float etaL = TopSurfaceHeight(xz - float2(e, 0));
    float etaR = TopSurfaceHeight(xz + float2(e, 0));
    float etaD = TopSurfaceHeight(xz - float2(0, e));
    float etaU = TopSurfaceHeight(xz + float2(0, e));
    float3 nMacro = normalize(float3(etaL - etaR, 2.0 * e, etaD - etaU));

    // Delicate wind-driven & shear capillary surface ripples
    float ripAmp = (0.010 + 0.018 * saturate(BreezeSpeed * 0.45) + 0.025 * saturate(roller)) * saturate(hWater * 65.0);
    float2 ripP1 = xz * 42.0 - vel * (Time * 1.6) - BreezeDir.xz * (Time * 2.1);
    float2 ripP2 = xz * 88.0 + float2(Time * 1.9, -Time * 1.4);
    float rx = (Noise2(ripP1 + float2(0.3, 0)) - Noise2(ripP1 - float2(0.3, 0))) + 0.5 * (Noise2(ripP2 + float2(0.3, 0)) - Noise2(ripP2 - float2(0.3, 0)));
    float rz = (Noise2(ripP1 + float2(0, 0.3)) - Noise2(ripP1 - float2(0, 0.3))) + 0.5 * (Noise2(ripP2 + float2(0, 0.3)) - Noise2(ripP2 - float2(0, 0.3)));
    return normalize(nMacro + float3(rx, 0.0, rz) * ripAmp);
}

// Crisp white crest & swash-lip surf foam
float EvalCellularFoam(float2 xz, float2 vel, float foamAmt, float roller)
{
    if (foamAmt <= 0.06 && roller <= 0.14) return 0.0;

    float n1 = Noise2(xz * 13.0 - vel * 0.25);
    float n2 = Noise2(xz * 36.0 + float2(3.1, -1.9));
    float fbm = n1 * 0.60 + n2 * 0.40;

    float strength = saturate((foamAmt - 0.05) * 1.25 + max(0.0, roller - 0.12) * 1.15);
    return smoothstep(0.62 - strength * 0.40, 0.84 - strength * 0.25, fbm) * saturate(strength * 1.35);
}

// Physically grounded Fresnel reflection of dark gallery horizon & raking coastal sun (no fake pedestal projection!)
float3 SampleShoreReflection(float3 hitPos, float3 R, float3 L, float3 keyCol, float roughness)
{
    float3 skyRefl = lerp(float3(0.008, 0.013, 0.018), float3(0.026, 0.036, 0.048), saturate(R.y * 1.6));
    float sunPow = lerp(240.0, 32.0, roughness);
    float sunSpec = pow(saturate(dot(R, L)), sunPow) * lerp(1.85, 0.28, roughness);
    return skyRefl + keyCol * sunSpec;
}

float3 ShadeSandBed(float3 bedPos, float3 bedRgb, float wetness, float shadow, float caustics, float3 V, float3 L)
{
    float3 N = CalcBedNormal(bedPos.xz);
    // Fine beach sand micro-grain + swash ripple micro-relief (smoother when saturated with water film)
    float3 grainBump = float3(Noise3(bedPos * 240.0) - 0.5, 0.0, Noise3(bedPos * 240.0 + 19.3) - 0.5);
    N = normalize(N + grainBump * lerp(0.11, 0.035, wetness));

    // Bold, unmistakable Lekner-Dorfman wet-sand darkening with crisp damp-to-dry swash transition!
    float3 dryAlbedo = bedRgb * (0.95 + 0.11 * Noise3(bedPos * 165.0) + 0.05 * Noise2(bedPos.xz * 28.0));
    float3 wetAlbedo = dryAlbedo * float3(0.31, 0.29, 0.28);
    float dampTransition = smoothstep(0.15, 0.58, wetness);
    float3 albedo = lerp(dryAlbedo, wetAlbedo, dampTransition);

    if (Reading == 1u) // Wet & Dry capillary contour reading
    {
        float contour = smoothstep(0.03, 0.0, abs(frac(wetness * 6.0) - 0.5));
        albedo = lerp(albedo, float3(0.75, 0.84, 0.94), contour * 0.22 * step(0.05, wetness));
    }
    else if (Reading == 3u) // Bathymetry & Scour contour reading
    {
        float hLine = smoothstep(0.035, 0.0, abs(frac(bedPos.y * 28.0) - 0.5));
        albedo = lerp(albedo, albedo * 1.45 + 0.06, hLine * 0.35);
    }

    float3 keyCol = KeyColorAndArc.xyz;
    float3 fillCol = lerp(float3(0.14, 0.16, 0.20), float3(0.11, 0.14, 0.22), KeyColorAndArc.w);
    float ndl = saturate(dot(N, L));
    float wrap = saturate((dot(N, L) + 0.24) / 1.24);

    // Ambient occlusion in horseshoe moats ONLY around currently standing solid monuments (never after washout!)
    float4 scNear = SolidColTex.SampleLevel(LinearClamp, saturate(XZToUv(bedPos.xz)), 0);
    float liveSolidTop = min(scNear.x, WashoutCutHeight(bedPos, WashoutParams.x));
    float contactAo = (liveSolidTop > bedPos.y + 0.015) ? 0.82 : 1.0;

    float3 col = albedo * (keyCol * ((ndl * 0.78 + wrap * 0.16) * shadow + caustics) + fillCol * contactAo);
    return col;
}

struct ShoreRayOut
{
    float4 Color : SV_Target0;
    float  Depth : SV_Depth;
};

ShoreRayOut ShoreWaterRayPS(FsOut pin)
{
    float2 ndc = float2(pin.Uv.x * 2.0 - 1.0, 1.0 - pin.Uv.y * 2.0);
    float4 pNear = mul(float4(ndc, 0.0, 1.0), InvViewProj);
    float4 pFar  = mul(float4(ndc, 1.0, 1.0), InvViewProj);
    float3 ro = pNear.xyz / pNear.w;
    float3 rd = normalize(pFar.xyz / pFar.w - ro);

    float tEnter, tExit;
    if (!RayBoxIntersect(ro, rd, BoxMin, BoxMax, tEnter, tExit))
        discard;

    // Exact pixel Load on MeshDistTex (NEVER LinearClamp bilinear, which blends 1e6 sky distance onto object edges!)
    int2 pxCoord = clamp(int2(pin.PosH.xy), int2(0, 0), int2(Resolution) - 1);
    float tMesh = MeshDistTex.Load(int3(pxCoord, 0));
    float tMax = min(tExit, tMesh);
    if (tMax <= tEnter)
        discard;

    // March from tEnter to tMax against top surface y = z_bed(x,z) + h_water(x,z)
    // CRITICAL: Always evaluate t = tMax on the final step so rays hitting sand/water right in front of
    // cubes & statue plinths NEVER overshoot tMesh and leave comb-tooth gaps!
    const int MaxSteps = 180;
    float dtStep = (tExit - tEnter) / float(MaxSteps);
    float t = max(tEnter, 0.001);
    float prevT = t;
    bool hit = false;

    [loop] for (int s = 0; s < MaxSteps; s++)
    {
        bool atEnd = (t >= tMax);
        float tEval = min(t, tMax);
        float3 p = ro + rd * tEval;
        float surfY = TopSurfaceHeight(p.xz);
        if (p.y <= surfY)
        {
            float lo = prevT, hi = tEval;
            [unroll] for (int b = 0; b < 7; b++)
            {
                float mid = 0.5 * (lo + hi);
                float3 pm = ro + rd * mid;
                if (pm.y <= TopSurfaceHeight(pm.xz)) hi = mid;
                else lo = mid;
            }
            t = hi;
            hit = true;
            break;
        }
        if (atEnd) break;
        prevT = tEval;
        float gap = p.y - surfY;
        t = tEval + max(dtStep * 0.40, min(gap * 0.48, 0.022));
    }

    if (!hit || t > tMesh + 0.001)
        discard;

    float3 hitPos = ro + rd * t;
    float zBed, hWater, roller;
    float3 bedRgb;
    float2 vel;
    float4 aux;
    SampleShoreState(hitPos.xz, zBed, bedRgb, hWater, vel, roller, aux);

    // Cutaway side-wall cross-section right on the seaward (-X) and side (+/-Z) wireframe glass walls!
    bool onSideWall = (t <= tEnter + 0.0025) && (hitPos.y < zBed + hWater - 0.002);

    float3 V = -rd;
    float3 L = normalize(KeyLightDir);
    float3 keyCol = KeyColorAndArc.xyz;
    float3 marbleCol, basaltCol, travCol, drySandCol, waterAbsorb, deepWaterTint;
    GetShorePalette(Palette, marbleCol, basaltCol, travCol, drySandCol, waterAbsorb, deepWaterTint);

    float surfShadow = SampleShadowMapPCF(hitPos, float3(0, 1, 0), 9);
    float dSolidBase = SolidColTex.SampleLevel(LinearClamp, saturate(XZToUv(hitPos.xz)), 0).y;
    float awayFromSolid = smoothstep(0.008, 0.055, dSolidBase);
    float foamMask = EvalCellularFoam(hitPos.xz, vel, aux.x, roller) * awayFromSolid;

    float3 finalCol;

    if (onSideWall)
    {
        // Crisp architectural cross-section along the vitrine border!
        if (hitPos.y <= zBed)
        {
            float3 wallN = normalize(float3(-sign(rd.x + 1e-5), 0.25, -sign(rd.z + 1e-5)));
            float wNdl = saturate(dot(wallN, L)) * 0.65 + 0.25;
            finalCol = bedRgb * 0.42 * keyCol * wNdl;
        }
        else
        {
            float subDepth = (zBed + hWater) - hitPos.y;
            float3 trans = exp(-waterAbsorb * (0.22 + subDepth * 1.8));
            finalCol = lerp(deepWaterTint, bedRgb * 0.36 * keyCol, trans * 0.65);
        }
    }
    else if (hWater < 0.00065)
    {
        // --- Exposed Foreshore Sand (Dry upper berm + Mirror-Wet retreating swash zone + Stranded Foam Lace!) ---
        float wetness = aux.y;
        float3 sandCol = ShadeSandBed(hitPos, bedRgb, wetness, surfShadow, 0.0, V, L);

        // Thin-film water mirror sheen on freshly wetted sand (wetness > 0.35)!
        float filmMask = smoothstep(0.35, 0.98, wetness);
        if (filmMask > 0.01)
        {
            float3 N_film = normalize(lerp(CalcBedNormal(hitPos.xz), float3(0, 1, 0), 0.55 * filmMask));
            float3 R_film = reflect(-V, N_film);
            float fresnelFilm = 0.02 + 0.36 * pow(1.0 - saturate(dot(N_film, V)), 5.0);
            float3 reflCol = SampleShoreReflection(hitPos, R_film, L, keyCol, lerp(0.45, 0.08, filmMask));
            sandCol = sandCol * (1.0 - fresnelFilm * filmMask * 0.45) + reflCol * (fresnelFilm * filmMask * 0.65);
        }

        //Exposed sand stays completely free of cellular foam webs (only water carries foam!)
        finalCol = sandCol;
    }
    else
    {
        // Feather thin 1.5 mm shoreline water edge smoothly into wet sand so shoreline never looks gelatinous!
        float shoreFeather = smoothstep(0.00065, 0.0045, hWater);
        float3 wetShoreSand = ShadeSandBed(hitPos, bedRgb, 1.0, surfShadow, 0.0, V, L);
        // --- Free Refractive Water Surface + Beer-Lambert Depth Absorption + Caustics + Breaking Foam! ---
        float3 N_w = CalcWaterNormal(hitPos.xz, hWater, vel, roller);
        float3 R_w = reflect(-V, N_w);
        float3 T_w = refract(-V, N_w, 1.0 / 1.333);
        if ( dot(T_w, T_w) < 1e-4 ) T_w = -V;

        // Bound optical path by physical local depth so grazing waves around bases stay crystal-translucent (never opaque dark skirts!)
        float approxSubPath = min(hWater / max(0.32, -T_w.y), hWater * 1.65);
        float3 bedHitPos = hitPos + T_w * approxSubPath;
        float2 refractUv = saturate(XZToUv(bedHitPos.xz));
        float4 subBedSample = BedIn.SampleLevel(LinearClamp, refractUv, 0);
        float4 subAuxSample = SurfAuxIn.SampleLevel(LinearClamp, refractUv, 0);
        bedHitPos.y = subBedSample.x;
        float waterPath = clamp(length(bedHitPos - hitPos), 0.0, hWater * 1.65);

        // Check if a submerged sculpture, basalt face, or creeping starfish sits between water surface and sand bed!
        float2 screenRefractOff = (N_w.xz) * clamp(hWater * 0.18, 0.0, 0.018);
        float2 uvSubScreen = clamp(pin.Uv + screenRefractOff, 0.002, 0.998);
        int2 refrPx = clamp(int2(uvSubScreen * Resolution), int2(0, 0), int2(Resolution) - 1);
        float mDistRefr = MeshDistTex.Load(int3(refrPx, 0));

        float3 underCol;
        if (mDistRefr > t && mDistRefr < t + waterPath + 0.03)
        {
            waterPath = max(0.0, mDistRefr - t);
            underCol = MeshColorTex.Load(int3(refrPx, 0)).rgb;
        }
        else
        {
            float bedShadow = SampleShadowMapPCF(bedHitPos, float3(0, 1, 0), 5);
            // Surface foam attenuates direct sunlight & caustics reaching the sand bed beneath it!
            float foamShade = 1.0 - foamMask * 0.62;
            float caust = EvalWaterCaustics(bedHitPos.xz, hWater) * bedShadow * foamShade * 0.85;
            underCol = ShadeSandBed(bedHitPos, subBedSample.yzw, 1.0, bedShadow * foamShade, caust, V, L);
        }

        float turbidity = saturate(roller * 0.45);
        float3 turbidCol = subBedSample.yzw * (keyCol * (0.42 * surfShadow + 0.14));
        float3 trans = exp(-waterAbsorb * waterPath);
        float3 bodyCol = lerp(deepWaterTint * (0.55 + 0.45 * surfShadow), underCol, trans);
        bodyCol = lerp(bodyCol, turbidCol, turbidity * saturate(waterPath * 9.0) * 0.40);

        // Optional Reading == 2: Surface Current Streamlines
        if (Reading == 2u)
        {
            float spd = length(vel);
            float2 flowDir = (spd > 1e-3) ? (vel / spd) : float2(1, 0);
            float2 flowPerp = float2(-flowDir.y, flowDir.x);
            float streak = Noise2(float2(dot(hitPos.xz, flowDir) * 9.0 - Time * 2.2, dot(hitPos.xz, flowPerp) * 52.0));
            float lineMask = smoothstep(0.76, 0.94, streak) * saturate(spd * 1.4);
            float3 curTint = (vel.x >= 0.0) ? float3(0.72, 0.90, 1.00) : float3(0.96, 0.76, 0.52);
            bodyCol = lerp(bodyCol, curTint * 0.75, lineMask * 0.55);
        }

        // Schlick Fresnel reflection of raking sky, sun glints & sculptures
        float fresnel = 0.022 + 0.978 * pow(1.0 - saturate(dot(N_w, V)), 5.0);
        float roughW = saturate(0.06 + roller * 0.28);
        float3 reflCol = SampleShoreReflection(hitPos, R_w, L, keyCol, roughW);
        // Shadow attenuates direct sun specular glint on water inside statue shadows
        float3 reflShaded = lerp(reflCol * 0.28, reflCol, surfShadow);

        float3 waterCol = lerp(bodyCol, reflShaded, saturate(fresnel * 0.92));

        // Breaking whitewater crest & lacy receding seafoam
        if (foamMask > 0.005)
        {
            float3 fN = normalize(N_w + float3(Noise2(hitPos.xz * 120.0) - 0.5, 0.6, Noise2(hitPos.xz * 120.0 + 7.1) - 0.5) * 0.25);
            float fNdl = saturate(dot(fN, L));
            float3 foamLit = float3(0.93, 0.95, 0.96) * (keyCol * (fNdl * 0.74 + 0.22) * surfShadow + float3(0.16, 0.19, 0.24));
            waterCol = lerp(waterCol, foamLit, foamMask * shoreFeather);
        }

        // Thin 3 mm swash lip feathers seamlessly into wet sand + delicate foam-driven swash line (never forming wedges on solids!)
        float swashEdgeLine = smoothstep(0.0050, 0.0012, hWater) * shoreFeather * saturate(aux.x * 1.6) * awayFromSolid * 0.38;
        finalCol = lerp(wetShoreSand, waterCol, shoreFeather) + keyCol * swashEdgeLine * surfShadow;
    }

    float4 clipPos = mul(float4(hitPos, 1.0), ViewProj);
    ShoreRayOut sout;
    sout.Color = float4(finalCol, 1.0);
    sout.Depth = saturate(clipPos.z / clipPos.w);
    return sout;
}

// ---------- 8. Sea-Spray Spindrift Billboards & Vitrine Wireframe ----------

struct SprayPsIn
{
    float4 PosH   : SV_Position;
    float3 Cap    : TEXCOORD0;
    float4 Color  : TEXCOORD1;
};

SprayPsIn SprayVS(uint vid : SV_VertexID)
{
    uint pid = vid / 6u;
    uint corner = vid % 6u;

    SprayPsIn o;
    SprayDrop d = SpraySRV[pid];
    if (d.Life <= 0.0)
    {
        o.PosH = float4(-10.0, -10.0, 0.0, 1.0);
        o.Cap = 0.0;
        o.Color = 0.0;
        return o;
    }

    static const float2 quad[6] = {
        float2(-1, -1), float2( 1, -1), float2( 1,  1),
        float2(-1, -1), float2( 1,  1), float2(-1,  1)
    };
    float2 q = quad[corner];

    float shutterDt = 0.0075;
    float4 cClip    = mul(float4(d.Pos, 1.0), ViewProj);
    float4 tailClip = mul(float4(d.Pos - d.Vel * (0.5 * shutterDt), 1.0), ViewProj);
    float4 headClip = mul(float4(d.Pos + d.Vel * (0.5 * shutterDt), 1.0), ViewProj);

    float2 pxSize = 2.0 / Resolution;
    float2 deltaPx = (headClip.xy / max(1e-4, headClip.w) - tailClip.xy / max(1e-4, tailClip.w)) / pxSize;
    float streakPx = min(length(deltaPx), 5.0);
    float2 dirPx = (streakPx > 0.15) ? normalize(deltaPx) : float2(1.0, 0.0);
    float2 perpPx = float2(-dirPx.y, dirPx.x);

    float radiusPx = lerp(0.85, 1.35, d.Seed);
    float halfStreak = 0.5 * streakPx;
    float2 localPx = float2(q.x * (halfStreak + radiusPx), q.y * radiusPx);
    float2 offsetNdc = (dirPx * localPx.x + perpPx * localPx.y) * pxSize;

        float sh = SampleShadowMapPCF(d.Pos, normalize(KeyLightDir), 4);
        float3 dropCol = float3(0.92, 0.95, 0.98) * (KeyColorAndArc.xyz * 0.95 * sh + float3(0.14, 0.17, 0.22));
        float alpha = saturate(d.Life * 1.4) * lerp(0.04, 0.11, d.Seed) * ((2.0 * radiusPx) / (2.0 * radiusPx + 0.35 * streakPx));

    o.PosH = float4(cClip.xy + offsetNdc * cClip.w, cClip.z, cClip.w);
    o.Cap = float3(localPx / radiusPx, halfStreak / radiusPx);
    o.Color = float4(dropCol, alpha);
    return o;
}

float4 SprayPS(SprayPsIn pin) : SV_Target0
{
    float dx = max(abs(pin.Cap.x) - pin.Cap.z, 0.0);
    float r2 = dx * dx + pin.Cap.y * pin.Cap.y;
    if (r2 > 1.0) discard;
    float falloff = exp(-r2 * 2.6);
    return float4(pin.Color.rgb, pin.Color.a * falloff);
}

struct BoxEdge { float3 A; float3 B; };
static const BoxEdge VitrineEdges[12] = {
    { float3(-1.35, 0.00, -1.05), float3( 1.35, 0.00, -1.05) },
    { float3( 1.35, 0.00, -1.05), float3( 1.35, 0.00,  1.05) },
    { float3( 1.35, 0.00,  1.05), float3(-1.35, 0.00,  1.05) },
    { float3(-1.35, 0.00,  1.05), float3(-1.35, 0.00, -1.05) },
    { float3(-1.35, 1.25, -1.05), float3( 1.35, 1.25, -1.05) },
    { float3( 1.35, 1.25, -1.05), float3( 1.35, 1.25,  1.05) },
    { float3( 1.35, 1.25,  1.05), float3(-1.35, 1.25,  1.05) },
    { float3(-1.35, 1.25,  1.05), float3(-1.35, 1.25, -1.05) },
    { float3(-1.35, 0.00, -1.05), float3(-1.35, 1.25, -1.05) },
    { float3( 1.35, 0.00, -1.05), float3( 1.35, 1.25, -1.05) },
    { float3( 1.35, 0.00,  1.05), float3( 1.35, 1.25,  1.05) },
    { float3(-1.35, 0.00,  1.05), float3(-1.35, 1.25,  1.05) }
};

struct BoxPsIn { float4 PosH : SV_Position; float EdgeCross : TEXCOORD0; };

BoxPsIn BoxVS(uint vid : SV_VertexID)
{
    uint edgeId = vid / 6u, corner = vid % 6u;
    BoxEdge e = VitrineEdges[edgeId];
    static const float2 q[6] = { float2(0,-1), float2(1,-1), float2(1,1), float2(0,-1), float2(1,1), float2(0,1) };
    float2 uv = q[corner];
    float4 c0 = mul(float4(e.A, 1.0), ViewProj), c1 = mul(float4(e.B, 1.0), ViewProj);
    float2 p0 = c0.xy / max(1e-4, c0.w), p1 = c1.xy / max(1e-4, c1.w);
    float2 pxSize = 2.0 / Resolution;
    float2 dPx = (p1 - p0) / pxSize;
    float dLen = length(dPx);
    float2 tang = (dLen > 1e-3) ? (dPx / dLen) : float2(1, 0);
    float2 perp = float2(-tang.y, tang.x);
    float4 cClip = lerp(c0, c1, uv.x);
    cClip.xy += (perp * uv.y * 1.10 * pxSize) * cClip.w;
    BoxPsIn o; o.PosH = cClip; o.EdgeCross = uv.y;
    return o;
}

float4 BoxPS(BoxPsIn pin) : SV_Target0
{
    float alpha = smoothstep(0.0, 0.95, 1.0 - abs(pin.EdgeCross)) * 0.58;
    return float4(0.18, 0.185, 0.195, alpha);
}

// ---------- 9. Bloom & ACES Filmic Tonemap ----------

Texture2D<float4> SceneTex : register(t0);
Texture2D<float4> BloomTex : register(t1);

float4 BrightPS(FsOut pin) : SV_Target0
{
    float3 c = SceneTex.Sample(LinearClamp, pin.Uv).rgb;
    float lum = dot(c, float3(0.2126, 0.7152, 0.0722));
    float k = max(0.0, lum - 1.02) / max(1e-4, lum);
    return float4(c * k, 1.0);
}

float4 BlurHPS(FsOut pin) : SV_Target0
{
    float2 texel = float2(2.0 / Resolution.x, 0.0);
    float3 sum = SceneTex.Sample(LinearClamp, pin.Uv).rgb * 0.227027;
    sum += SceneTex.Sample(LinearClamp, pin.Uv + texel * 1.384615).rgb * 0.316216;
    sum += SceneTex.Sample(LinearClamp, pin.Uv - texel * 1.384615).rgb * 0.316216;
    sum += SceneTex.Sample(LinearClamp, pin.Uv + texel * 3.230769).rgb * 0.070270;
    sum += SceneTex.Sample(LinearClamp, pin.Uv - texel * 3.230769).rgb * 0.070270;
    return float4(sum, 1.0);
}

float4 BlurVPS(FsOut pin) : SV_Target0
{
    float2 texel = float2(0.0, 2.0 / Resolution.y);
    float3 sum = SceneTex.Sample(LinearClamp, pin.Uv).rgb * 0.227027;
    sum += SceneTex.Sample(LinearClamp, pin.Uv + texel * 1.384615).rgb * 0.316216;
    sum += SceneTex.Sample(LinearClamp, pin.Uv - texel * 1.384615).rgb * 0.316216;
    sum += SceneTex.Sample(LinearClamp, pin.Uv + texel * 3.230769).rgb * 0.070270;
    sum += SceneTex.Sample(LinearClamp, pin.Uv - texel * 3.230769).rgb * 0.070270;
    return float4(sum, 1.0);
}

float3 AcesFilm(float3 x)
{
    const float a = 2.51, b = 0.03, c = 2.43, d = 0.59, e = 0.14;
    return saturate((x * (a * x + b)) / (x * (c * x + d) + e));
}

float4 TonemapPS(FsOut pin) : SV_Target0
{
    float fade = saturate(SceneFade);
    float3 hdr = SceneTex.Sample(LinearClamp, pin.Uv).rgb * fade;
    float3 bloom = BloomTex.Sample(LinearClamp, pin.Uv).rgb * fade;
    float3 col = (hdr + bloom * 0.18) * Exposure;
    float3 ldr = pow(AcesFilm(col), 1.0 / 2.2) * fade;
    float dither = ((Hash31(float3(pin.PosH.xy, float(FrameIndex & 255u))) - 0.5) / 255.0) * fade;
    return float4(saturate(ldr + dither), 1.0);
}
";
}
