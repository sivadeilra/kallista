namespace Kallista.Exhibits.GpuLeeward;

internal static class LeewardShaders
{
    public const string Source = @"
#pragma pack_matrix(row_major)

static const int GX = 160;
static const int GY = 80;
static const int GZ = 128;
static const float3 GridDim = float3(160.0, 80.0, 128.0);
static const float VoxelSize = 1.0 / 64.0; // 0.015625 -> exact cubic voxels across 2.50 x 1.25 x 2.00
static const float3 BoxMin = float3(-1.25, 0.00, -1.00);
static const float3 BoxMax = float3( 1.25, 1.25,  1.00);
static const float3 BoxSpan = float3( 2.50, 1.25,  2.00);

struct PlacedObj
{
    float4x4 World;
    float4x4 InvWorld;
    float4 SdfMinAndScale;     // xyz = SdfMin, w = uniformScale
    float4 SdfInvSpanAndMat;   // xyz = 1/(SdfMax - SdfMin), w = matKind
};

cbuffer SimParams : register(b0)
{
    float4x4 ViewProj;
    float4x4 InvViewProj;
    float4x4 LightViewProj;

    float2 Resolution;
    float Time;
    float Dt;

    float3 CameraPos;
    float Exposure;

    float3 WindDir;
    float WindSpeed;

    float3 KeyLightDir;
    float Turbulence;

    uint PlacedCount;
    uint ActiveObj;
    uint Palette;
    uint Reading;

    float SandRate;
    float ContourAmount;
    float ReposeStaticTan;
    float ReposeDynamicTan;

    float VorticityConf;
    float BloomStrength;
    float BloomThreshold;
    float Seed;

    uint FrameIndex;
    uint GrainCount;
    uint ContourCount;
    uint ContourLen;

    float4 GustJet0;      // (centerY, centerZ, radius, boost)
    float4 GustJet1;      // (centerY, centerZ, radius, boost)
    float4 SandPlume0;    // (centerY, centerZ, invRadiusY, invRadiusZ)
    float4 SandPlume1;    // (centerY, centerZ, invRadiusY, invRadiusZ)
    float4 WeatherExtra;     // .x = ScourIntensity, .y = BaseWindRef, .zw = prevailing ripple XZ
    float4 RenderExtra;      // .x = MotionBlur, .y = IsSnow, .z = StormMineral, .w = WindwardExposure
    float4 TransitionParams; // .x = DissolveY, .y = PrevDissolveY, .z = SceneFade, .w = SweepStrength
    float4 KeyColorAndArc;   // .xyz = live KeyLightColor, .w = LightArc [0,1]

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

float Hash31(float3 p)
{
    p = frac(p * float3(443.897, 441.423, 437.195));
    p += dot(p, p.yzx + 19.19);
    return frac((p.x + p.y) * p.z);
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

    float nx00 = lerp(n000, n100, f.x);
    float nx10 = lerp(n010, n110, f.x);
    float nx01 = lerp(n001, n101, f.x);
    float nx11 = lerp(n011, n111, f.x);

    float nxy0 = lerp(nx00, nx10, f.y);
    float nxy1 = lerp(nx01, nx11, f.y);
    return lerp(nxy0, nxy1, f.z);
}

float3 WorldFromCell(int3 c)
{
    return BoxMin + (float3(c) + 0.5) * VoxelSize;
}

float3 UvFromWorld(float3 w)
{
    return (w - BoxMin) / BoxSpan;
}

bool InGrid(int3 c)
{
    return all(c >= 0) && c.x < GX && c.y < GY && c.z < GZ;
}

// Organic 3-D undulating weathering front used for top-down sand-ification & bottom-up emergence
float DissolveCutHeight(float3 wp, float planeY)
{
    float w = (Noise3(wp * 8.5 + Seed) - 0.5) * 0.048
            + (Noise3(wp * 24.0 - Seed * 1.7) - 0.5) * 0.016;
    return planeY + w;
}

void GetPaletteColors(uint pal, out float3 marbleCol, out float3 basaltCol, out float3 travCol, out float3 sandBright, out float3 sandShadow)
{
    if (pal == 1) // Ochre & Slate
    {
        marbleCol  = float3(0.46, 0.48, 0.52);
        basaltCol  = float3(0.10, 0.11, 0.14);
        travCol    = float3(0.38, 0.39, 0.42);
        sandBright = float3(0.78, 0.48, 0.24);
        sandShadow = float3(0.24, 0.13, 0.06);
    }
    else if (pal == 2) // Volcanic Basalt (black volcanic sand against pale Carrara marble!)
    {
        marbleCol  = float3(0.74, 0.74, 0.73);
        basaltCol  = float3(0.44, 0.46, 0.50);
        travCol    = float3(0.60, 0.59, 0.57);
        sandBright = float3(0.15, 0.145, 0.14);
        sandShadow = float3(0.03, 0.03, 0.035);
    }
    else if (pal == 3) // Bone & Ash
    {
        marbleCol  = float3(0.38, 0.38, 0.37);
        basaltCol  = float3(0.10, 0.10, 0.11);
        travCol    = float3(0.30, 0.30, 0.29);
        sandBright = float3(0.74, 0.70, 0.63);
        sandShadow = float3(0.20, 0.19, 0.17);
    }
    else // 0: Silica & Marble (cool museum marble + dark basalt solids + warm golden desert quartz)
    {
        marbleCol  = float3(0.52, 0.54, 0.58);
        basaltCol  = float3(0.12, 0.13, 0.16);
        travCol    = float3(0.44, 0.45, 0.48);
        sandBright = float3(0.80, 0.61, 0.36);
        sandShadow = float3(0.26, 0.17, 0.09);
    }

    if (RenderExtra.y > 0.5)
    {
        sandBright = float3(0.88, 0.92, 0.98);
        sandShadow = float3(0.25, 0.33, 0.45);
    }
}

float3 SolidAlbedoFromMatKind(float matKind, float3 marbleCol, float3 basaltCol, float3 travCol)
{
    return (matKind < 0.5) ? marbleCol : ((matKind < 1.5) ? basaltCol : travCol);
}

// Compute exact base RGB albedo for incoming windblown sand/snow given storm mineral provenance [0,1]
float3 WindblownMediumAlbedo(uint pal, float mineral, bool isSnow)
{
    float3 marbleCol, basaltCol, travCol, sandBase, sandShadow;
    GetPaletteColors(pal, marbleCol, basaltCol, travCol, sandBase, sandShadow);
    if (isSnow)
        return lerp(sandBase, float3(0.74, 0.84, 0.96), saturate(mineral * 0.28));

    float3 paleMult = float3(1.12, 1.12, 1.18);
    float3 goldMult = float3(1.00, 1.00, 1.00);
    float3 ironMult = float3(1.04, 0.72, 0.52);
    float3 darkMult = float3(0.48, 0.45, 0.45);

    float3 m;
    if (mineral < 0.40) m = lerp(paleMult, goldMult, saturate(mineral / 0.40));
    else if (mineral < 0.78) m = lerp(goldMult, ironMult, saturate((mineral - 0.40) / 0.38));
    else m = lerp(ironMult, darkMult, saturate((mineral - 0.78) / 0.22));
    return sandBase * m;
}

// -------------------- 1. Bake Scene Solid SDF & Top-Down Dissolution --------------------

Texture3D<float> ObjSdf0 : register(t0);
Texture3D<float> ObjSdf1 : register(t1);
Texture3D<float> ObjSdf2 : register(t2);
Texture3D<float> ObjSdf3 : register(t3);
Texture3D<float> ObjSdf4 : register(t4);
Texture3D<float> ObjSdf5 : register(t5);
RWTexture3D<float> SolidSdfOut : register(u0);
RWTexture3D<float2> BaseSolidOut : register(u1); // .x = immutable base SDF, .y = stone mineral provenance

float SampleObjectSdf(uint idx, float3 worldPos)
{
    PlacedObj o = Objects[idx];
    float3 localPos = mul(float4(worldPos, 1.0), o.InvWorld).xyz;
    float3 smin = o.SdfMinAndScale.xyz;
    float scale = o.SdfMinAndScale.w;
    float3 invSpan = o.SdfInvSpanAndMat.xyz;
    float3 smax = smin + 1.0 / invSpan;

    float3 uv = saturate((localPos - smin) * invSpan);
    float dLocal = 10.0;
    [branch] if (idx == 0) dLocal = ObjSdf0.SampleLevel(LinearClamp, uv, 0);
    else if (idx == 1) dLocal = ObjSdf1.SampleLevel(LinearClamp, uv, 0);
    else if (idx == 2) dLocal = ObjSdf2.SampleLevel(LinearClamp, uv, 0);
    else if (idx == 3) dLocal = ObjSdf3.SampleLevel(LinearClamp, uv, 0);
    else if (idx == 4) dLocal = ObjSdf4.SampleLevel(LinearClamp, uv, 0);
    else if (idx == 5) dLocal = ObjSdf5.SampleLevel(LinearClamp, uv, 0);

    // Exact exterior metric extension outside the local 64^3 box
    float3 outLo = max(smin - localPos, 0.0);
    float3 outHi = max(localPos - smax, 0.0);
    float ext = length(outLo + outHi);

    return (dLocal + ext) * scale;
}

[numthreads(8, 8, 8)]
void BakeSolidSdfCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)GX || id.y >= (uint)GY || id.z >= (uint)GZ) return;
    float3 wp = WorldFromCell(int3(id));
    float bestD = 10.0;
    float bestMatKind = 0.0;
    [loop] for (uint i = 0; i < PlacedCount; i++)
    {
        float di = SampleObjectSdf(i, wp);
        if (di < bestD)
        {
            bestD = di;
            bestMatKind = Objects[i].SdfInvSpanAndMat.w;
        }
    }
    SolidSdfOut[id] = bestD;
    BaseSolidOut[id] = float2(bestD, bestMatKind);
}

Texture3D<float2> BaseSolidIn : register(t14);
Texture3D<float> SlideVolRead : register(t15);

// Shrinks live SolidSdf below the descending DissolveY front (SandColumnPackCS converts the crossed solid voxels into exact solid-colored sand!)
[numthreads(8, 8, 8)]
void DissolveStepCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)GX || id.y >= (uint)GY || id.z >= (uint)GZ) return;
    int3 c = int3(id);
    float3 wp = WorldFromCell(c);

    float baseD = BaseSolidIn[c].x;
    float dissolveY = TransitionParams.x;
    float cutCurr = DissolveCutHeight(wp, dissolveY);

    if (dissolveY <= -0.06)
        SolidSdfOut[c] = 10.0;
    else
        SolidSdfOut[c] = (baseD > 1.5) ? baseD : max(baseD, wp.y - cutCurr);
}

// -------------------- 2. 3D Navier-Stokes Wind Solver --------------------

Texture3D<float> SolidSdf : register(t0);
Texture3D<float4> SandVolRead : register(t1);   // .x = fill [0,1], .y = slideActivity, .z = mineralTone [0,1], .w = age [0,1]
Texture3D<float4> VelIn : register(t2);         // .xyz = u, .w = |omega|
Texture3D<float> DivIn : register(t3);
Texture3D<float> PresIn : register(t4);
Texture3D<float> SandSdfRead : register(t5);

RWTexture3D<float4> VelOut : register(u0);
RWTexture3D<float> DivOut : register(u1);
RWTexture3D<float> PresOut : register(u2);

bool IsSolidCell(int3 c)
{
    c = clamp(c, int3(0, 0, 0), int3(GX - 1, GY - 1, GZ - 1));
    if (SolidSdf[c] <= 0.0) return true;
    if (SandVolRead[c].x >= 0.62) return true;
    return false;
}

float3 InflowVelocity(float3 wp)
{
    // Smooth boundary-layer profile: during LaminarCalm (Turbulence ~ 0.03), flow becomes clean & parallel!
    float hNorm = saturate(wp.y / 1.25);
    float blProfile = pow(saturate(wp.y / 0.10 + 0.38), 0.22);

    // Project transverse cross-wind coordinate so angled gusts carry coherent 3D jet tubes into the vitrine
    float zCross = wp.z * WindDir.x - (wp.x - BoxMin.x) * WindDir.z;

    float d0Sq = ((wp.y - GustJet0.x) * (wp.y - GustJet0.x) + (zCross - GustJet0.y) * (zCross - GustJet0.y))
               / max(0.03, GustJet0.z * GustJet0.z);
    float d1Sq = ((wp.y - GustJet1.x) * (wp.y - GustJet1.x) + (zCross - GustJet1.y) * (zCross - GustJet1.y))
               / max(0.03, GustJet1.z * GustJet1.z);

    float jetBoost = exp(-d0Sq) * GustJet0.w + exp(-d1Sq) * GustJet1.w;

    // Traveling multi-scale atmospheric eddy structure (vanishes smoothly in LaminarCalm)
    float3 nPos = wp * 2.1 - WindDir * (Time * 1.15) + float3(0.0, Time * 0.14, Seed * 3.1);
    float eddyWave = Noise3(nPos * 0.85) * 0.65 + Noise3(nPos * 2.3) * 0.35;
    float spatialMod = 1.0 + Turbulence * ((eddyWave - 0.48) * 1.15) + jetBoost;

    // Cross-stream turbulent swirl (nearly zero in LaminarCalm -> parallel laminar streamlines!)
    float cy = (Noise3(nPos + 7.3) - 0.5) * 0.34 * Turbulence * smoothstep(0.02, 0.22, wp.y);
    float cz = (Noise3(nPos + 19.1) - 0.5) * 0.52 * Turbulence;

    float3 u = WindDir * (WindSpeed * blProfile * clamp(spatialMod, 0.25, 2.45));
    u.y += cy * WindSpeed;
    u.z += cz * WindSpeed * (0.35 + 0.65 * hNorm);
    return u;
}

bool IsUpwindInflowCell(int3 c)
{
    if (WindDir.x > 0.05 && c.x <= 1) return true;
    if (WindDir.z > 0.06 && c.z <= 1) return true;
    if (WindDir.z < -0.06 && c.z >= GZ - 2) return true;
    if (WindDir.y < -0.04 && c.y >= GY - 2) return true;
    return false;
}

bool IsOpenOutflowCell(int3 c)
{
    if (c.x >= GX - 2) return true;
    if (WindDir.y >= -0.03 && c.y >= GY - 1) return true;
    if (WindDir.z <= 0.04 && c.z == 0) return true;
    if (WindDir.z >= -0.04 && c.z == GZ - 1) return true;
    return false;
}

[numthreads(8, 8, 8)]
void FluidInitCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)GX || id.y >= (uint)GY || id.z >= (uint)GZ) return;
    int3 c = int3(id);
    float3 u = IsSolidCell(c) ? 0.0 : InflowVelocity(WorldFromCell(c));
    VelOut[id] = float4(u, 0.0);
    PresOut[id] = 0.0;
}

[numthreads(8, 8, 8)]
void FluidAdvectVortCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)GX || id.y >= (uint)GY || id.z >= (uint)GZ) return;
    int3 c = int3(id);

    if (IsSolidCell(c))
    {
        VelOut[id] = float4(0, 0, 0, 0);
        return;
    }

    float3 wp = WorldFromCell(c);

    // Upwind window from the external atmosphere (follows angled crosswinds & diving downdrafts)
    if (IsUpwindInflowCell(c))
    {
        VelOut[id] = float4(InflowVelocity(wp), 0.0);
        return;
    }

    // Semi-Lagrangian RK2 backtrace
    float3 u0 = VelIn[c].xyz;
    float3 midW = wp - 0.5 * Dt * u0;
    float3 uMid = VelIn.SampleLevel(LinearClamp, saturate(UvFromWorld(midW)), 0).xyz;
    float3 backW = wp - Dt * uMid;
    float3 advU = VelIn.SampleLevel(LinearClamp, saturate(UvFromWorld(backW)), 0).xyz;

    // Keep vitrine floor frictionless unless sand or solid occupies it, so free-stream wind
    // stays brisk across empty floor and ONLY decelerates in genuine obstacle wakes & stagnation zones!
    if (c.y == 0)
    {
        advU.y = max(0.0, advU.y);
        if (SandVolRead[c].x > 0.05)
            advU.xz *= 0.94;
    }

    // Compute local curl omega = nabla x u, and vorticity confinement N x omega
    int3 xp = min(c + int3(1,0,0), int3(GX-1, GY-1, GZ-1));
    int3 xm = max(c - int3(1,0,0), int3(0,0,0));
    int3 yp = min(c + int3(0,1,0), int3(GX-1, GY-1, GZ-1));
    int3 ym = max(c - int3(0,1,0), int3(0,0,0));
    int3 zp = min(c + int3(0,0,1), int3(GX-1, GY-1, GZ-1));
    int3 zm = max(c - int3(0,0,1), int3(0,0,0));

    float3 ux = (VelIn[xp].xyz - VelIn[xm].xyz) * 0.5;
    float3 uy = (VelIn[yp].xyz - VelIn[ym].xyz) * 0.5;
    float3 uz = (VelIn[zp].xyz - VelIn[zm].xyz) * 0.5;

    float3 omega = float3(uy.z - uz.y, uz.x - ux.z, ux.y - uy.x) / VoxelSize;
    float omegaMag = length(omega);

    // Gradient of |omega| stored in VelIn.w from previous step!
    float3 gradMag = float3(
        VelIn[xp].w - VelIn[xm].w,
        VelIn[yp].w - VelIn[ym].w,
        VelIn[zp].w - VelIn[zm].w);
    float gLen = length(gradMag);
    if (gLen > 1e-4 && c.x > 3 && c.x < GX - 3 && c.y > 1 && c.y < GY - 2 && c.z > 2 && c.z < GZ - 2)
    {
        // Suppress right inside solid boundary cells to prevent artificial wall energy injection
        bool nearSolid = IsSolidCell(xp) || IsSolidCell(xm) || IsSolidCell(yp) || IsSolidCell(ym) || IsSolidCell(zp) || IsSolidCell(zm);
        if (!nearSolid)
        {
            float3 N = gradMag / gLen;
            float3 fVort = VorticityConf * VoxelSize * cross(N, omega);
            advU += Dt * fVort;
        }
    }

    // Clamp max velocity for Courant safety
    float spd = length(advU);
    if (spd > 6.5) advU *= (6.5 / spd);

    VelOut[id] = float4(advU, omegaMag);
}

[numthreads(8, 8, 8)]
void FluidDivCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)GX || id.y >= (uint)GY || id.z >= (uint)GZ) return;
    int3 c = int3(id);
    if (IsSolidCell(c))
    {
        DivOut[id] = 0.0;
        PresOut[id] = 0.0;
        return;
    }

    int3 xp = min(c + int3(1,0,0), int3(GX-1, GY-1, GZ-1));
    int3 xm = max(c - int3(1,0,0), int3(0,0,0));
    int3 yp = min(c + int3(0,1,0), int3(GX-1, GY-1, GZ-1));
    int3 ym = max(c - int3(0,1,0), int3(0,0,0));
    int3 zp = min(c + int3(0,0,1), int3(GX-1, GY-1, GZ-1));
    int3 zm = max(c - int3(0,0,1), int3(0,0,0));

    float uxR = IsSolidCell(xp) ? 0.0 : VelIn[xp].x;
    float uxL = IsSolidCell(xm) ? 0.0 : VelIn[xm].x;
    float uyU = IsSolidCell(yp) ? 0.0 : VelIn[yp].y;
    float uyD = (c.y == 0 || IsSolidCell(ym)) ? 0.0 : VelIn[ym].y;
    float uzF = IsSolidCell(zp) ? 0.0 : VelIn[zp].z;
    float uzB = IsSolidCell(zm) ? 0.0 : VelIn[zm].z;

    DivOut[id] = 0.5 * ((uxR - uxL) + (uyU - uyD) + (uzF - uzB));
    // Warm-start pressure from previous frame (damped slightly for open-boundary stability)
    PresOut[id] = PresIn[c] * 0.88;
}

[numthreads(8, 8, 8)]
void FluidJacobiCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)GX || id.y >= (uint)GY || id.z >= (uint)GZ) return;
    int3 c = int3(id);

    // Open pressure=0 on downwind/exit faces; Neumann dp/dn=0 on active upwind inflow faces
    if (IsOpenOutflowCell(c))
    {
        PresOut[id] = 0.0;
        return;
    }
    if (IsSolidCell(c))
    {
        PresOut[id] = 0.0;
        return;
    }

    float pCenter = PresIn[c];
    int3 xp = c + int3(1,0,0);
    int3 xm = max(c - int3(1,0,0), int3(0,0,0));
    int3 yp = min(c + int3(0,1,0), int3(GX-1, GY-1, GZ-1));
    int3 ym = max(c - int3(0,1,0), int3(0,0,0));
    int3 zp = min(c + int3(0,0,1), int3(GX-1, GY-1, GZ-1));
    int3 zm = max(c - int3(0,0,1), int3(0,0,0));

    // Pure Neumann dp/dn = 0 against solid surfaces, floor y=0, and active upwind inflow faces
    float pR = IsSolidCell(xp) ? pCenter : PresIn[xp];
    float pL = (c.x == 0 || IsSolidCell(xm)) ? pCenter : PresIn[xm];
    float pU = (c.y == GY - 1 || IsSolidCell(yp)) ? pCenter : PresIn[yp];
    float pD = (c.y == 0 || IsSolidCell(ym)) ? pCenter : PresIn[ym];
    float pF = (c.z == GZ - 1 || IsSolidCell(zp)) ? pCenter : PresIn[zp];
    float pB = (c.z == 0 || IsSolidCell(zm)) ? pCenter : PresIn[zm];

    PresOut[id] = (pR + pL + pU + pD + pF + pB - DivIn[c]) / 6.0;
}

[numthreads(8, 8, 8)]
void FluidProjectCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)GX || id.y >= (uint)GY || id.z >= (uint)GZ) return;
    int3 c = int3(id);

    if (IsSolidCell(c))
    {
        VelOut[id] = float4(0, 0, 0, 0);
        return;
    }
    if (IsUpwindInflowCell(c))
    {
        VelOut[id] = VelIn[c];
        return;
    }

    float pCenter = PresIn[c];
    int3 xp = min(c + int3(1,0,0), int3(GX-1, GY-1, GZ-1));
    int3 xm = max(c - int3(1,0,0), int3(0,0,0));
    int3 yp = min(c + int3(0,1,0), int3(GX-1, GY-1, GZ-1));
    int3 ym = max(c - int3(0,1,0), int3(0,0,0));
    int3 zp = min(c + int3(0,0,1), int3(GX-1, GY-1, GZ-1));
    int3 zm = max(c - int3(0,0,1), int3(0,0,0));

    float pR = IsSolidCell(xp) ? pCenter : PresIn[xp];
    float pL = (c.x == 0 || IsSolidCell(xm)) ? pCenter : PresIn[xm];
    float pU = IsSolidCell(yp) ? pCenter : PresIn[yp];
    float pD = (c.y == 0 || IsSolidCell(ym)) ? pCenter : PresIn[ym];
    float pF = IsSolidCell(zp) ? pCenter : PresIn[zp];
    float pB = IsSolidCell(zm) ? pCenter : PresIn[zm];

    float4 v = VelIn[c];
    v.xyz -= 0.5 * float3(pR - pL, pU - pD, pF - pB);

    // Zero normal component right next to floor
    if (c.y == 0 && v.y < 0.0) v.y = 0.0;

    VelOut[id] = v;
}

// Sample 16 world-space 3D fluid velocity + live SandSdf probes (2 for wind-chime + 12 for cloth banner + 2 spare)
StructuredBuffer<float4> ProbePoints : register(t13);
RWStructuredBuffer<float4> ProbeVelocities : register(u6);

[numthreads(16, 1, 1)]
void SampleWindProbesCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 16u) return;
    if (id.x == 14u)
    {
        // Aggregate live GPU avalanche/slide activity across a 4x4 interior grid for sympathetic granular slip audio!
        float slideSum = 0.0;
        [unroll] for (int gz = 0; gz < 4; gz++)
        [unroll] for (int gx = 0; gx < 4; gx++)
        {
            float3 sp = float3(lerp(-0.85, 0.75, float(gx) / 3.0), 0.08, lerp(-0.65, 0.65, float(gz) / 3.0));
            slideSum += SlideVolRead.SampleLevel(LinearClamp, saturate(UvFromWorld(sp)), 0);
        }
        ProbeVelocities[14] = float4(0.0, 0.0, 0.0, slideSum / 16.0);
        return;
    }

    float3 wp = ProbePoints[id.x].xyz;
    float3 uv = saturate(UvFromWorld(wp));
    float3 u = VelIn.SampleLevel(LinearClamp, uv, 0).xyz;
    float dSand = SandSdfRead.SampleLevel(LinearClamp, uv, 0);
    ProbeVelocities[id.x] = float4(u, dSand);
}

// -------------------- 3. Wind Contour Filaments --------------------

struct ContourNode
{
    float3 Pos;
    float SpeedAndAlpha; // >=0: speed*alphapacked; <0: inactive break
};

RWStructuredBuffer<ContourNode> Contours : register(u0);

float3 SampleTotalSdfGrad(float3 wp, Texture3D<float> solidTex, Texture3D<float> sandSdfTex, out float dTotal)
{
    float3 uv = saturate(UvFromWorld(wp));
    float ds = solidTex.SampleLevel(LinearClamp, uv, 0);
    float dnd = sandSdfTex.SampleLevel(LinearClamp, uv, 0);
    float dfl = wp.y; // floor at y = 0
    dTotal = min(dfl, min(ds, dnd));

    float e = VoxelSize * 0.85;
    float dx = min(wp.y, min(
        solidTex.SampleLevel(LinearClamp, saturate(UvFromWorld(wp + float3(e,0,0))), 0),
        sandSdfTex.SampleLevel(LinearClamp, saturate(UvFromWorld(wp + float3(e,0,0))), 0))) - dTotal;
    float dy = min(wp.y + e, min(
        solidTex.SampleLevel(LinearClamp, saturate(UvFromWorld(wp + float3(0,e,0))), 0),
        sandSdfTex.SampleLevel(LinearClamp, saturate(UvFromWorld(wp + float3(0,e,0))), 0))) - dTotal;
    float dz = min(wp.y, min(
        solidTex.SampleLevel(LinearClamp, saturate(UvFromWorld(wp + float3(0,0,e))), 0),
        sandSdfTex.SampleLevel(LinearClamp, saturate(UvFromWorld(wp + float3(0,0,e))), 0))) - dTotal;

    float3 g = float3(dx, dy, dz);
    float gl = length(g);
    return gl > 1e-6 ? g / gl : float3(0, 1, 0);
}

[numthreads(64, 1, 1)]
void ContourInitCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= ContourCount) return;
    uint baseIdx = id.x * ContourLen;
    uint rng = HashU(id.x * 9781u + (uint)(Seed * 1000.0) + 13u);
    float x0 = lerp(-1.24, 1.10, Hash01(rng + 1u));
    float y0 = lerp(0.06, 1.02, pow(Hash01(rng + 2u), 1.15));
    float z0 = lerp(-0.82, 0.82, Hash01(rng + 3u));
    float3 p = float3(x0, y0, z0);

    for (uint k = 0; k < ContourLen; k++)
    {
        ContourNode nd;
        nd.Pos = p;
        nd.SpeedAndAlpha = 0.0;
        Contours[baseIdx + k] = nd;
    }
}

// Sample an upwind entry point across whichever vitrine faces look into the external wind
float3 SampleUpwindEntryPoint(uint rng, float y0, float marginZ)
{
    float wx = max(0.05, WindDir.x * BoxSpan.z);
    float wz = abs(WindDir.z) * BoxSpan.x;
    float chooseZFace = wz / (wx + wz);

    float rFace = Hash01(rng + 3u);
    float rSpan = Hash01(rng + 19u);
    float rJit  = Hash01(rng + 29u) * 0.035;

    if (rFace < chooseZFace && abs(WindDir.z) > 0.06)
    {
        float x = lerp(BoxMin.x + 0.03, BoxMax.x - 0.12, rSpan);
        float z = (WindDir.z > 0.0) ? (BoxMin.z + 0.02 + rJit) : (BoxMax.z - 0.02 - rJit);
        return float3(x, y0, z);
    }
    else
    {
        float z = lerp(-marginZ, marginZ, rSpan);
        return float3(BoxMin.x + 0.02 + rJit, y0, z);
    }
}

[numthreads(64, 1, 1)]
void ContourStepCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= ContourCount) return;
    uint baseIdx = id.x * ContourLen;

    ContourNode head = Contours[baseIdx];
    float3 p = head.Pos;

    // Shift history down the ribbon so spacing directly encodes local wind speed!
    for (int k = (int)ContourLen - 1; k >= 1; k--)
    {
        Contours[baseIdx + (uint)k] = Contours[baseIdx + (uint)(k - 1)];
    }

    uint rng = HashU(id.x * 2654435761u + FrameIndex * 19349663u + 71u);
    float3 uProbe = VelIn.SampleLevel(LinearClamp, saturate(UvFromWorld(p)), 0).xyz;
    bool stalled = (length(uProbe) < 0.06) && (Hash01(rng + 7u) < 0.05);
    bool outOfBox = (p.x > BoxMax.x - 0.015 || p.x < BoxMin.x - 0.05 ||
                     p.y > BoxMax.y - 0.015 || abs(p.z) > BoxMax.z - 0.015 || stalled);

    // Staggered respawn on active upwind faces: uniform sheet in LaminarCalm, clustered into gust jets during squalls/gales!
    if (outOfBox)
    {
        if (Hash01(rng) < 0.18)
        {
            float ySpawn = lerp(0.06, 0.96, Hash01(rng + 11u));
            float3 startP = SampleUpwindEntryPoint(rng + 37u, ySpawn, 0.86);

            // In gusty regimes, pull ~60% of contour filaments toward the active 3-D gust jet cores
            if (Turbulence > 0.25 && Hash01(rng + 43u) < 0.60)
            {
                float4 jet = (Hash01(rng + 47u) < 0.6) ? GustJet0 : GustJet1;
                startP.y = clamp(jet.x + (Hash01(rng + 53u) - 0.5) * jet.z * 1.3, 0.06, 1.05);
                if (abs(startP.x - BoxMin.x) < 0.08)
                    startP.z = clamp(jet.y + (Hash01(rng + 59u) - 0.5) * jet.z * 1.3, -0.86, 0.86);
            }

            for (uint c = 0; c < ContourLen; c++)
            {
                ContourNode resetNd;
                resetNd.Pos = startP;
                resetNd.SpeedAndAlpha = 0.0;
                Contours[baseIdx + c] = resetNd;
            }
        }
        else
        {
            head.SpeedAndAlpha = 0.0;
            Contours[baseIdx] = head;
        }
        return;
    }

    // RK2 advection through 3D wind field
    float3 u1 = uProbe;
    float3 pMid = p + 0.5 * Dt * u1;
    float3 u2 = VelIn.SampleLevel(LinearClamp, saturate(UvFromWorld(pMid)), 0).xyz;
    float3 pNext = p + Dt * u2;
    pNext.y = max(pNext.y, 0.025);

    // Keep contour filaments softly outside solid/sand surfaces
    float dSurf;
    float3 nSurf = SampleTotalSdfGrad(pNext, SolidSdf, SandSdfRead, dSurf);
    if (dSurf < 0.026)
    {
        pNext += nSurf * (0.026 - dSurf);
    }

    float spd = max(0.05, length(u2));
    // Fade gracefully near ALL four horizontal borders of the vitrine
    float edgeFade = smoothstep(BoxMin.x + 0.008, BoxMin.x + 0.12, pNext.x)
                   * smoothstep(BoxMax.x - 0.008, BoxMax.x - 0.16, pNext.x)
                   * smoothstep(BoxMax.z - 0.008, BoxMax.z - 0.12, abs(pNext.z));

    // Only activate visible subset proportional to ContourAmount
    float activeMask = (float(id.x) < ContourAmount * float(ContourCount)) ? 1.0 : 0.0;

    ContourNode nextHead;
    nextHead.Pos = pNext;
    nextHead.SpeedAndAlpha = spd * edgeFade * activeMask;
    Contours[baseIdx] = nextHead;
}

// -------------------- 4. Airborne Sand Grains (Suspension, Saltation & Deposition) --------------------

struct Grain
{
    float3 Pos;
    float Active; // <=0 inactive; 1.0 windblown; 2.0 scoured
    float3 Vel;
    float Seed;
    float3 Albedo; // exact linear RGB color of this grain!
    float Pad;
};

RWStructuredBuffer<Grain> Grains : register(u0);
RWTexture3D<uint> DepositGrid : register(u1);   // (count << 16) | sumR_8bit
RWTexture3D<uint> ErodeGridRW : register(u5);
RWTexture3D<uint> DepositGbRW : register(u7);   // (sumG_8bit << 16) | sumB_8bit

//Quantum of voxel volume per grain (shared between deposition & wind scouring for exact mass conservation!)
static const float GrainQuantum = 0.050;

[numthreads(256, 1, 1)]
void GrainInitCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= GrainCount) return;
    uint h = HashU(id.x * 747796405u + 2891336453u);
    Grain g;
    g.Pos = float3(-1.3, 0.2, 0.0);
    g.Active = 0.0;
    g.Vel = float3(0, 0, 0);
    g.Seed = Hash01(h);
    g.Albedo = float3(0.80, 0.61, 0.36);
    g.Pad = 0.0;
    Grains[id.x] = g;
}

[numthreads(256, 1, 1)]
void GrainStepCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= GrainCount) return;

    Grain g = Grains[id.x];
    uint rng = HashU(id.x * 1664525u + FrameIndex * 1013904223u + (uint)(Seed * 4096.0));
    bool isSnow = (RenderExtra.y > 0.5);

    if (g.Active <= 0.0)
    {
        // First 20,480 threads (bijectively mapped 1-to-1 onto GX*GZ = 160*128 columns!) handle
        // physical wind scouring / re-entrainment of EXISTING resting sand (preserving exact voxel RGB!)
        if (id.x < 20480u)
        {
            uint col = (id.x * 16777619u + FrameIndex * 49979693u) % 20480u;
            int rx = (int)(col % 160u);
            int rz = (int)(col / 160u);

            if (rx > 1 && rx < GX - 2 && rz > 1 && rz < GZ - 2)
            {
                int topY = -1;
                float topFill = 0.0;
                float3 topRgb = float3(0.8, 0.6, 0.4);
                [loop] for (int ry = GY - 2; ry >= 0; ry--)
                {
                    int3 cTest = int3(rx, ry, rz);
                    if (SolidSdf[cTest] > 0.0)
                    {
                        float4 svTest = SandVolRead[cTest];
                        if (svTest.x >= GrainQuantum * 0.95)
                        {
                            topY = ry;
                            topFill = svTest.x;
                            topRgb = svTest.yzw / svTest.x;
                            break;
                        }
                    }
                }

                if (topY >= 0)
                {
                    float3 u1 = VelIn[int3(rx, min(GY - 1, topY + 1), rz)].xyz;
                    float3 u2 = VelIn[int3(rx, min(GY - 1, topY + 2), rz)].xyz;
                    float3 uLocal = (length(u2) > length(u1)) ? u2 : u1;
                    float spdLocal = length(uLocal);

                    float scourBoost = WeatherExtra.x;
                    float sweep = TransitionParams.w;
                    float elevBias = (topY >= 3) ? 0.28 : 0.0;
                    float thresh = lerp(1.90, 1.05, saturate(scourBoost * 0.72)) - elevBias - sweep * 0.85;

                    float scourProb = saturate((spdLocal - thresh) * 0.68) * saturate(0.22 + scourBoost * 0.85 + sweep * 0.90);
                    if (Hash01(rng + 53u) < scourProb)
                    {
                        uint pluckCount = (sweep > 0.65) ? 3u : 1u;
                        InterlockedAdd(ErodeGridRW[int3(rx, topY, rz)], pluckCount);

                        float3 cellBase = BoxMin + float3(float(rx) + 0.5, float(topY) + topFill + 0.22, float(rz) + 0.5) * VoxelSize;
                        float3 jitter = float3(Hash01(rng + 61u) - 0.5, 0.0, Hash01(rng + 67u) - 0.5) * VoxelSize;
                        float lift = lerp(0.38, 1.35, Hash01(rng + 73u)) * saturate(spdLocal * 0.42);
                        float3 scatter = (float3(Hash01(rng + 79u), 0.5, Hash01(rng + 83u)) - 0.5) * (0.48 * saturate(Turbulence));

                        g.Pos = cellBase + jitter;
                        g.Vel = uLocal * lerp(0.55, 1.05, Hash01(rng + 89u)) + float3(0.0, lift, 0.0) + scatter;
                        g.Albedo = topRgb;
                        g.Active = 2.0;
                        Grains[id.x] = g;
                        return;
                    }
                }
            }
            Grains[id.x] = g;
            return;
        }

        // During Dissolving / Sweeping (SweepStrength > 0.1), idle external-plume threads ALSO emit visual
        // windborne spray in the exact RGB color of the dissolving solid / sweeping dune!
        if (TransitionParams.w > 0.10)
        {
            int sx = (int)(Hash01(rng + 17u) * float(GX - 4)) + 2;
            int sz = (int)(Hash01(rng + 29u) * float(GZ - 4)) + 2;
            int sTopY = -1;
            float3 sRgb = float3(0.5, 0.5, 0.5);
            [loop] for (int sy = GY - 2; sy >= 0; sy--)
            {
                float4 svS = SandVolRead[int3(sx, sy, sz)];
                if (svS.x > 0.08 && SolidSdf[int3(sx, sy, sz)] > 0.0)
                {
                    sTopY = sy;
                    sRgb = svS.yzw / svS.x;
                    break;
                }
            }
            if (sTopY >= 0 && Hash01(rng + 37u) < 0.055 * TransitionParams.w)
            {
                float3 spPos = WorldFromCell(int3(sx, sTopY, sz))
                             + float3(Hash01(rng + 41u) - 0.5, 0.4, Hash01(rng + 43u) - 0.5) * VoxelSize;
                float3 uSp = VelIn[int3(sx, min(GY - 1, sTopY + 1), sz)].xyz;
                g.Pos = spPos;
                g.Vel = uSp * lerp(0.65, 1.15, Hash01(rng + 47u)) + float3(0.0, lerp(0.25, 1.10, Hash01(rng + 59u)), 0.0);
                g.Albedo = sRgb;
                g.Active = 2.0;
            }
            Grains[id.x] = g;
            return;
        }

        // Remaining 110,592 threads spawn EXTERNAL windborne sand/snow in heterogeneous billowing plumes
        float rH = Hash01(rng + 5u);
        float y0 = (rH < 0.55)
            ? lerp(0.015, 0.52, pow(rH / 0.55, 1.25))
            : lerp(0.48, 1.18, (rH - 0.55) / 0.45);
        float3 p0 = SampleUpwindEntryPoint(rng + 13u, y0, 0.90);

        float zCross = p0.z * WindDir.x - (p0.x - BoxMin.x) * WindDir.z;
        float dy0 = (p0.y - SandPlume0.x) * SandPlume0.z;
        float dz0 = (zCross - SandPlume0.y) * SandPlume0.w;
        float dy1 = (p0.y - SandPlume1.x) * SandPlume1.z;
        float dz1 = (zCross - SandPlume1.y) * SandPlume1.w;

        float billow = Noise3(p0 * 3.4 - WindDir * (Time * 1.9) + Seed);
        float plumeMask = max(exp(-(dy0 * dy0 + dz0 * dz0)), exp(-(dy1 * dy1 + dz1 * dz1)) * 0.85);
        float spatialSand = (0.16 + 1.85 * plumeMask) * (0.42 + 1.18 * billow);

        float spawnProb = SandRate * spatialSand * saturate(WindSpeed / 1.5) * 0.030;
        if (Hash01(rng) < spawnProb)
        {
            float3 u0 = InflowVelocity(p0);
            g.Pos = p0;
            g.Vel = u0 * lerp(0.84, 1.05, Hash01(rng + 41u));
            float grainMineral = clamp(RenderExtra.z + (g.Seed - 0.5) * 0.08, 0.01, 0.98);
            g.Albedo = WindblownMediumAlbedo(Palette, grainMineral, isSnow);
            g.Active = 1.0;
        }
        Grains[id.x] = g;
        return;
    }

    // Substepped aerodynamic integration (gravity + linear/quadratic drag; buoyant helical drift in Snow mode)
    float subDt = Dt * 0.5;
    [unroll] for (int sub = 0; sub < 2; sub++)
    {
        float3 uv = saturate(UvFromWorld(g.Pos));
        float3 uWind = VelIn.SampleLevel(LinearClamp, uv, 0).xyz;

        float dragCoeff = isSnow ? lerp(4.6, 8.2, g.Seed) : lerp(2.8, 5.6, g.Seed);
        float grav      = isSnow ? lerp(1.02, 0.44, g.Seed) : lerp(2.25, 1.05, g.Seed);

        float3 rel = uWind - g.Vel;
        float relSpd = length(rel);
        float3 drag = dragCoeff * (1.0 + 0.36 * relSpd) * rel;

        // Subtle turbulent micro-flutter + gentle helical flake drift in Snow mode
        float3 flutter = (float3(
            Hash01(rng + (uint)sub * 31u + 3u),
            Hash01(rng + (uint)sub * 31u + 7u),
            Hash01(rng + (uint)sub * 31u + 13u)) - 0.5) * (0.45 * saturate(length(uWind) * 0.4));
        if (isSnow)
        {
            float swP = Time * 3.6 + g.Seed * 37.0 + g.Pos.y * 5.0;
            flutter += float3(cos(swP) * 0.32, sin(swP * 1.6) * 0.14, sin(swP) * 0.32);
        }

        g.Vel += subDt * (float3(0.0, -grav, 0.0) + drag + flutter);
        g.Pos += subDt * g.Vel;

        // Exit open downwind / side / ceiling boundaries cleanly into void
        if (g.Pos.x > BoxMax.x || g.Pos.x < BoxMin.x - 0.08 ||
            abs(g.Pos.z) > BoxMax.z || g.Pos.y > BoxMax.y + 0.08)
        {
            g.Active = 0.0;
            break;
        }

        // Collide with floor, sculptures, Platonic solids, and growing drifts
        float dSurf;
        float3 nSurf = SampleTotalSdfGrad(g.Pos, SolidSdf, SandSdfRead, dSurf);

        if (dSurf <= 0.0028)
        {
            g.Pos += nSurf * (0.0032 - dSurf);

            float vn = dot(g.Vel, nSurf);
            float3 vTang = g.Vel - vn * nSurf;
            float impactSpd = length(g.Vel);

            float3 uShear = VelIn.SampleLevel(LinearClamp, saturate(UvFromWorld(g.Pos + nSurf * (VoxelSize * 1.6))), 0).xyz;
            float shearSpd = length(uShear);
            float solidNear = SolidSdf.SampleLevel(LinearClamp, saturate(UvFromWorld(g.Pos)), 0);
            float sandNear  = SandSdfRead.SampleLevel(LinearClamp, saturate(UvFromWorld(g.Pos)), 0);

            bool onSculpture = (solidNear <= 0.032);
            bool onExistingDrift = (sandNear <= 0.012);

            float trapChance = 0.0;
            if (onSculpture)
            {
                // Cohesive snow clings to slightly steeper brows & curls (~51 deg) than dry sand (~41 deg)
                float minNy = isSnow ? 0.62 : 0.75;
                if (nSurf.y > minNy)
                {
                    trapChance = saturate((2.00 - shearSpd) * 0.68) * saturate((nSurf.y - (minNy - 0.03)) * 3.8);
                }
            }
            else
            {
                float maxShearWake = isSnow ? 1.52 : 1.34;
                bool nearObstacleApron = (solidNear < 0.14) && (shearSpd < 1.62);
                bool inLeewardWake = (shearSpd < maxShearWake) && (solidNear < 0.92 || onExistingDrift);
                bool onDuneSlipFace = onExistingDrift && (shearSpd < (isSnow ? 1.58 : 1.44));

                if ((nearObstacleApron || inLeewardWake || onDuneSlipFace) && nSurf.y > (isSnow ? 0.44 : 0.52))
                {
                    trapChance = saturate((1.65 - shearSpd) * 1.15) * saturate(1.65 - impactSpd * 0.35);
                }
            }

            // During the final Sweep gale, suppress floor re-trapping so saltating grains race cleanly out of the box!
            trapChance *= saturate(1.0 - TransitionParams.w * 1.35);

            if (trapChance > 0.0 && Hash01(rng + 99u + (uint)sub) < trapChance)
            {
                int3 cell = int3(floor((g.Pos - BoxMin) / VoxelSize));
                if (SolidSdf[clamp(cell, int3(0,0,0), int3(GX-1, GY-1, GZ-1))] <= 0.0)
                {
                    cell = int3(floor((g.Pos + nSurf * (VoxelSize * 0.85) - BoxMin) / VoxelSize));
                }
                if (InGrid(cell) && SolidSdf[cell] > -VoxelSize * 0.20)
                {
                    uint qR = clamp((uint)round(saturate(g.Albedo.r) * 255.0), 0u, 255u);
                    uint qG = clamp((uint)round(saturate(g.Albedo.g) * 255.0), 0u, 255u);
                    uint qB = clamp((uint)round(saturate(g.Albedo.b) * 255.0), 0u, 255u);
                    InterlockedAdd(DepositGrid[cell], (1u << 16) | qR);
                    InterlockedAdd(DepositGbRW[cell], (qG << 16) | qB);
                    g.Active = 0.0;
                    break;
                }
            }

            // Otherwise bounce/saltate (snow damps nearly dead on contact; dry sand saltates briskly!)
            if (vn < 0.0)
            {
                float3 randDir = normalize(float3(
                    Hash01(rng + 101u) - 0.5,
                    Hash01(rng + 103u) * 0.85 + 0.15,
                    Hash01(rng + 107u) - 0.5));
                if (dot(randDir, nSurf) < 0.0) randDir = -randDir;

                float restitution = isSnow ? 0.05 : (onSculpture ? 0.14 : 0.34);
                float friction    = isSnow ? 0.28 : (onSculpture ? 0.38 : 0.78);
                g.Vel = vTang * friction - vn * restitution * lerp(nSurf, randDir, 0.30);
            }
        }
    }

    Grains[id.x] = g;
}

// -------------------- 5. Volumetric Resting Sand, Overhang Packing & Hysteretic Avalanches --------------------

RWTexture3D<float4> SandVolWrite : register(u0); // .x = fill [0,1], .yzw = exact linear RGB albedo!
RWTexture3D<uint> DepositGridRW : register(u1);
RWTexture3D<float4> FluxCard : register(u2);     // +X, -X, +Z, -Z outgoing mass from cell
RWTexture3D<float4> FluxDiag : register(u3);     // +X+Z, -X+Z, +X-Z, -X-Z outgoing mass
RWTexture3D<float> SandSdfWrite : register(u4);
RWTexture3D<float> SlideVolWrite : register(u6);

[numthreads(8, 8, 8)]
void SandClearCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)GX || id.y >= (uint)GY || id.z >= (uint)GZ) return;
    SandVolWrite[id] = 0.0;
    SlideVolWrite[id] = 0.0;
    DepositGridRW[id] = 0u;
    DepositGbRW[id] = 0u;
    ErodeGridRW[id] = 0u;
    SandSdfWrite[id] = 10.0;
}

// Column pass 1: integrate RGB particle deposits, newly sandified solid voxels (in exact solid color!), & gravity packing
[numthreads(16, 1, 16)]
void SandColumnPackCS(uint3 id : SV_DispatchThreadID)
{
    int x = (int)id.x;
    int z = (int)id.z;
    if (x >= GX || z >= GZ) return;

    if (x >= GX - 1 || z == 0 || z >= GZ - 1)
    {
        for (int y = 0; y < GY; y++)
        {
            int3 c = int3(x, y, z);
            DepositGridRW[c] = 0u;
            DepositGbRW[c] = 0u;
            ErodeGridRW[c] = 0u;
            SandVolWrite[c] = 0.0;
            SlideVolWrite[c] = 0.0;
        }
        return;
    }

    float3 marbleCol, basaltCol, travCol, sandBase, sandShadow;
    GetPaletteColors(Palette, marbleCol, basaltCol, travCol, sandBase, sandShadow);
    bool dissolvingActive = (TransitionParams.x < 1.35);

    float colFill[GY];
    float colSlide[GY];
    float3 colRgb[GY];
    bool colSolid[GY];

    [loop] for (int y = 0; y < GY; y++)
    {
        int3 c = int3(x, y, z);
        uint rawDepR = 0u;
        uint rawDepGB = 0u;
        uint ero = 0u;
        InterlockedExchange(DepositGridRW[c], 0u, rawDepR);
        InterlockedExchange(DepositGbRW[c], 0u, rawDepGB);
        InterlockedExchange(ErodeGridRW[c], 0u, ero);

        uint depCount = rawDepR >> 16;
        float3 depRgb = sandBase;
        if (depCount > 0u)
        {
            float invC = 1.0 / (float(depCount) * 255.0);
            depRgb = float3(
                float(rawDepR & 0xFFFFu) * invC,
                float(rawDepGB >> 16) * invC,
                float(rawDepGB & 0xFFFFu) * invC);
        }

        float4 prev = SandVolRead[c];
        float3 prevRgb = (prev.x > 1e-5) ? (prev.yzw / prev.x) : sandBase;
        float prevSlide = SlideVolRead[c];
        bool solid = (SolidSdf[c] <= 0.0);
        colSolid[y] = solid;

        if (solid)
        {
            colFill[y] = 0.0;
            colSlide[y] = 0.0;
            colRgb[y] = 0.0;
        }
        else
        {
            float remAfterEro = max(0.0, prev.x - float(ero) * GrainQuantum);
            float addMass = float(depCount) * GrainQuantum;
            float3 rgbAcc = remAfterEro * prevRgb + addMass * depRgb;
            float totMass = remAfterEro + addMass;

            // If the descending top-down dissolution front just crossed this solid voxel, convert it
            // into sand of the EXACT same RGB color as that solid!
            if (dissolvingActive)
            {
                float3 wp = WorldFromCell(c);
                float2 bs = BaseSolidIn[c];
                if (bs.x <= 0.0)
                {
                    float cutCurr = DissolveCutHeight(wp, TransitionParams.x);
                    float cutPrev = DissolveCutHeight(wp, TransitionParams.y);
                    if (wp.y >= cutCurr && wp.y < cutPrev)
                    {
                        float solidSandMass = 9.0 * GrainQuantum; // 0.45 loose bulk
                        float3 exactSolidRgb = SolidAlbedoFromMatKind(bs.y, marbleCol, basaltCol, travCol);
                        rgbAcc += solidSandMass * exactSolidRgb;
                        totMass += solidSandMass;
                    }
                }
            }

            colFill[y] = totMass;
            colRgb[y] = (totMass > 1e-5) ? (rgbAcc / totMass) : prevRgb;

            float eroAct = (ero > 0u) ? 0.55 : 0.0;
            colSlide[y] = max(eroAct, prevSlide * 0.90);
        }
    }

    // Settle unsupported sand downward within each air interval between solid overhangs, preserving packed RGB strata!
    int ys = 0;
    while (ys < GY)
    {
        if (colSolid[ys]) { ys++; continue; }

        int segStart = ys;
        while (ys < GY && !colSolid[ys]) ys++;
        int segEnd = ys - 1;

        for (int pIter = 0; pIter < 3; pIter++)
        {
            for (int k = segStart; k < segEnd; k++)
            {
                if (colFill[k] < 1.0 && colFill[k + 1] > 0.0)
                {
                    float room = 1.0 - colFill[k];
                    float move = min(room, colFill[k + 1]);
                    float prevBelow = colFill[k];
                    float newBelow = prevBelow + move;

                    colRgb[k] = (newBelow > 1e-5) ? ((prevBelow * colRgb[k] + move * colRgb[k + 1]) / newBelow) : colRgb[k + 1];

                    colFill[k] = newBelow;
                    colFill[k + 1] -= move;
                    if (move > 0.01)
                        colSlide[k] = max(colSlide[k], max(colSlide[k + 1], 0.45));
                }
            }
        }

        for (int k = segStart; k <= segEnd; k++)
        {
            if (colFill[k] > 1.0 && k + 1 <= segEnd)
            {
                float spill = colFill[k] - 1.0;
                float newUp = colFill[k + 1] + spill;
                colRgb[k + 1] = (newUp > 1e-5) ? ((colFill[k + 1] * colRgb[k + 1] + spill * colRgb[k]) / newUp) : colRgb[k];
                colFill[k + 1] = newUp;
                colFill[k] = 1.0;
            }
            else
            {
                colFill[k] = saturate(colFill[k]);
            }
        }
    }

    if (TransitionParams.w > 0.68)
    {
        float sweepProg = saturate((TransitionParams.w - 0.68) / 0.32);
        float upwindBias = lerp(1.45, 0.75, float(x) / float(GX));
        float sweepDeflate = (1.6 + 2.8 * sweepProg) * upwindBias * Dt;
        for (int yd = GY - 1; yd >= 0; yd--)
        {
            if (!colSolid[yd] && colFill[yd] > 0.0)
            {
                float take = min(colFill[yd], sweepDeflate);
                colFill[yd] -= take;
                colSlide[yd] = 1.0;
                sweepDeflate -= take;
                if (sweepDeflate <= 1e-4) break;
            }
        }
    }

    [loop] for (int yw = 0; yw < GY; yw++)
    {
        int3 cw = int3(x, yw, z);
        // Premultiplied mass-RGB: empty cells store (0,0,0,0) so trilinear filtering never bleeds across boundaries!
        SandVolWrite[cw] = float4(colFill[yw], colFill[yw] * colRgb[yw]);
        SlideVolWrite[cw] = colSlide[yw];
    }
}

// Compute local continuous surface height (in voxel units) in column (nx, nz) near reference yRef
float MeasureNeighborSurface(int nx, int nz, int yRef, out bool blocked)
{
    blocked = false;
    if (nx < 0 || nx >= GX || nz < 0 || nz >= GZ)
    {
        // Open vitrine border acts as a low sink at y = 0 so edge piles drain naturally to repose
        return 0.0;
    }

    int3 cRef = int3(nx, yRef, nz);
    if (SolidSdf[cRef] <= 0.0)
    {
        // Check if solid slopes upward slightly by 1 cell or is a true wall
        if (yRef + 1 < GY && SolidSdf[int3(nx, yRef + 1, nz)] <= 0.0)
        {
            blocked = true;
            return 1e5;
        }
        // 1-voxel step up on stone: find top of sand on that 1-voxel step
        int yt = yRef + 1;
        while (yt < GY && SandVolRead[int3(nx, yt, nz)].x > 0.999 && SolidSdf[int3(nx, yt, nz)] > 0.0) yt++;
        if (yt < GY && SolidSdf[int3(nx, yt, nz)] <= 0.0) { blocked = true; return 1e5; }
        float frac = (yt < GY) ? SandVolRead[int3(nx, yt, nz)].x : 0.0;
        return float(yt) + frac;
    }

    // Neighbor at yRef is non-solid: if it contains sand, scan UP to top of this continuous pile
    float fAtRef = SandVolRead[cRef].x;
    if (fAtRef > 0.001)
    {
        int yt = yRef;
        while (yt + 1 < GY && SolidSdf[int3(nx, yt + 1, nz)] > 0.0 && SandVolRead[int3(nx, yt + 1, nz)].x > 0.001)
        {
            yt++;
        }
        return float(yt) + SandVolRead[int3(nx, yt, nz)].x - (SandVolRead[int3(nx, yt, nz)].x < 0.999 ? 0.0 : 0.0);
        // Wait: if yt has fill f in (0,1], continuous top of cell yt (spanning [yt, yt+1]) is yt + f!
    }
    else
    {
        // Neighbor at yRef is empty air! Scan DOWN to find the ledge/pile it would fall onto
        int yb = yRef - 1;
        while (yb >= 0 && SolidSdf[int3(nx, yb, nz)] > 0.0 && SandVolRead[int3(nx, yb, nz)].x < 0.001)
        {
            yb--;
        }
        if (yb < 0) return 0.0; // vitrine floor at y = 0
        if (SolidSdf[int3(nx, yb, nz)] <= 0.0) return float(yb + 1); // top of solid voxel yb is yb + 1
        return float(yb) + SandVolRead[int3(nx, yb, nz)].x;
    }
}

// Pass 2: Isotropic 8-neighbor angle-of-repose failure & hysteretic avalanche flux
[numthreads(8, 8, 8)]
void SandSlumpFluxCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)GX || id.y >= (uint)GY || id.z >= (uint)GZ) return;
    int3 c = int3(id);
    FluxCard[c] = 0.0;
    FluxDiag[c] = 0.0;

    if (SolidSdf[c] <= 0.0) return;
    float4 sv = SandVolRead[c];
    if (sv.x <= 0.002) return;

    // Only top surface cells of a sand pile (air or empty above, or solid ceiling opening laterally) slump outward!
    if (c.y + 1 < GY && SolidSdf[c + int3(0,1,0)] > 0.0 && SandVolRead[c + int3(0,1,0)].x > 0.02)
        return;

    float hSelf = float(c.y) + sv.x;
    bool isSliding = (SlideVolRead[c] > 0.10);
    float tanCritSelf = isSliding ? ReposeDynamicTan : ReposeStaticTan;

    // Find solid stone floor supporting this sand stack. Only true upward ledges (stone normal.y > 0.74,
    // gentler than ~42 deg) act as horizontal brinks; steep voxelized walls shed sand all the way down!
    int ySupport = c.y;
    while (ySupport > 0 && SolidSdf[int3(c.x, ySupport - 1, c.z)] > 0.0 && SandVolRead[int3(c.x, ySupport - 1, c.z)].x > 0.02)
    {
        ySupport--;
    }
    float brinkFloor = 0.0;
    if (ySupport > 0 && SolidSdf[int3(c.x, ySupport - 1, c.z)] <= 0.0)
    {
        float3 wpSup = WorldFromCell(int3(c.x, ySupport, c.z));
        float e = VoxelSize;
        float gx = SolidSdf.SampleLevel(LinearClamp, saturate(UvFromWorld(wpSup + float3(e,0,0))), 0)
                 - SolidSdf.SampleLevel(LinearClamp, saturate(UvFromWorld(wpSup - float3(e,0,0))), 0);
        float gy = SolidSdf.SampleLevel(LinearClamp, saturate(UvFromWorld(wpSup + float3(0,e,0))), 0)
                 - SolidSdf.SampleLevel(LinearClamp, saturate(UvFromWorld(wpSup - float3(0,e,0))), 0);
        float gz = SolidSdf.SampleLevel(LinearClamp, saturate(UvFromWorld(wpSup + float3(0,0,e))), 0)
                 - SolidSdf.SampleLevel(LinearClamp, saturate(UvFromWorld(wpSup - float3(0,0,e))), 0);
        float3 nStone = normalize(float3(gx, gy, gz) + float3(0, 1e-6, 0));
        if (nStone.y > (RenderExtra.y > 0.5 ? 0.62 : 0.74))
            brinkFloor = float(ySupport) - 0.08;
    }

    static const int2 dirs[8] = {
        int2( 1, 0), int2(-1, 0), int2( 0, 1), int2( 0,-1),
        int2( 1, 1), int2(-1, 1), int2( 1,-1), int2(-1,-1)
    };
    static const float dists[8] = {
        1.0, 1.0, 1.0, 1.0,
        1.41421356, 1.41421356, 1.41421356, 1.41421356
    };

    float excess[8];
    float sumExcess = 0.0;
    float maxExcess = 0.0;

    [unroll] for (int k = 0; k < 8; k++)
    {
        int nx = c.x + dirs[k].x;
        int nz = c.z + dirs[k].y;
        bool blocked;
        float hNbr = MeasureNeighborSurface(nx, nz, c.y, blocked);
        if (blocked)
        {
            excess[k] = 0.0;
        }
        else
        {
            // Clamp neighbor elevation to at least this stone ledge's brink lip so stone cliffs hold a 34-deg sand cap!
            hNbr = max(hNbr, brinkFloor);

            // Neighbor avalanche state lowers local critical angle (contagious avalanche propagation!)
            float nbrSlide = (nx >= 0 && nx < GX && nz >= 0 && nz < GZ)
                ? SlideVolRead[int3(nx, max(0, min(GY - 1, (int)floor(hNbr))), nz)] : 0.0;
            float tanCrit = (isSliding || nbrSlide > 0.12) ? ReposeDynamicTan : tanCritSelf;

            float ex = (hSelf - hNbr) - dists[k] * tanCrit;
            // Weight diagonals by 1/sqrt(2) so circular cones stay perfectly round rather than octagonal
            float w = (k < 4) ? 1.0 : 0.70710678;
            excess[k] = max(0.0, ex) * w;
            sumExcess += excess[k];
            maxExcess = max(maxExcess, ex);
        }
    }

    if (sumExcess <= 1e-4) return;

    // Relaxation rate: faster when actively avalanching so slip-faces cascade crisply
    float rate = isSliding ? 0.42 : 0.28;
    float moveMass = min(sv.x, rate * maxExcess);

    FluxCard[c] = float4(
        moveMass * (excess[0] / sumExcess),
        moveMass * (excess[1] / sumExcess),
        moveMass * (excess[2] / sumExcess),
        moveMass * (excess[3] / sumExcess));

    FluxDiag[c] = float4(
        moveMass * (excess[4] / sumExcess),
        moveMass * (excess[5] / sumExcess),
        moveMass * (excess[6] / sumExcess),
        moveMass * (excess[7] / sumExcess));
}

Texture3D<float4> FluxCardIn : register(t6);
Texture3D<float4> FluxDiagIn : register(t7);

float3 UnpremulCellRgb(int3 nc)
{
    float4 n = SandVolRead[nc];
    return (n.x > 1e-5) ? (n.yzw / n.x) : 0.0;
}

// Pass 3: Strictly mass-conserving gather of lateral avalanche fluxes (carrying premultiplied exact RGB albedo!)
[numthreads(8, 8, 8)]
void SandApplyFluxCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)GX || id.y >= (uint)GY || id.z >= (uint)GZ) return;
    int3 c = int3(id);
    if (SolidSdf[c] <= 0.0)
    {
        SandVolWrite[c] = 0.0;
        SlideVolWrite[c] = 0.0;
        return;
    }

    float4 sv = SandVolRead[c];
    float3 selfRgb = (sv.x > 1e-5) ? (sv.yzw / sv.x) : 0.0;
    float prevSlide = SlideVolRead[c];
    float4 outC = FluxCardIn[c];
    float4 outD = FluxDiagIn[c];
    float totalOut = dot(outC, 1.0) + dot(outD, 1.0);
    float remMass = max(0.0, sv.x - totalOut);

    float totalIn = 0.0;
    float3 inRgbWeighted = 0.0;

    if (c.x > 0)
    {
        float f = FluxCardIn[c + int3(-1, 0, 0)].x;
        totalIn += f; inRgbWeighted += f * UnpremulCellRgb(c + int3(-1, 0, 0));
    }
    if (c.x + 1 < GX)
    {
        float f = FluxCardIn[c + int3(1, 0, 0)].y;
        totalIn += f; inRgbWeighted += f * UnpremulCellRgb(c + int3(1, 0, 0));
    }
    if (c.z > 0)
    {
        float f = FluxCardIn[c + int3(0, 0, -1)].z;
        totalIn += f; inRgbWeighted += f * UnpremulCellRgb(c + int3(0, 0, -1));
    }
    if (c.z + 1 < GZ)
    {
        float f = FluxCardIn[c + int3(0, 0, 1)].w;
        totalIn += f; inRgbWeighted += f * UnpremulCellRgb(c + int3(0, 0, 1));
    }

    if (c.x > 0 && c.z > 0)
    {
        float f = FluxDiagIn[c + int3(-1, 0, -1)].x;
        totalIn += f; inRgbWeighted += f * UnpremulCellRgb(c + int3(-1, 0, -1));
    }
    if (c.x + 1 < GX && c.z > 0)
    {
        float f = FluxDiagIn[c + int3(1, 0, -1)].y;
        totalIn += f; inRgbWeighted += f * UnpremulCellRgb(c + int3(1, 0, -1));
    }
    if (c.x > 0 && c.z + 1 < GZ)
    {
        float f = FluxDiagIn[c + int3(-1, 0, 1)].z;
        totalIn += f; inRgbWeighted += f * UnpremulCellRgb(c + int3(-1, 0, 1));
    }
    if (c.x + 1 < GX && c.z + 1 < GZ)
    {
        float f = FluxDiagIn[c + int3(1, 0, 1)].w;
        totalIn += f; inRgbWeighted += f * UnpremulCellRgb(c + int3(1, 0, 1));
    }

    float newFill = remMass + totalIn;
    float3 newPremulRgb = remMass * selfRgb + inRgbWeighted;
    float fluxMag = totalOut + totalIn;
    float newSlide = (fluxMag > 0.004) ? saturate(prevSlide + fluxMag * 8.0 + 0.35) : (prevSlide * 0.85);

    SandVolWrite[c] = float4(newFill, newPremulRgb);
    SlideVolWrite[c] = newSlide;
}

// Pass 4: Build continuous sub-voxel 3D Sand SDF (feather-smooth through zero at floor margins & flush against stone!)
float ReadEffectiveFill(int x, int y, int z)
{
    int3 c = clamp(int3(x, y, z), int3(0,0,0), int3(GX-1, GY-1, GZ-1));
    float f = SandVolRead[c].x;
    if (SolidSdf[c] <= 0.0)
    {
        float m = 0.0;
        if (x > 0)      m = max(m, SandVolRead[int3(x-1, y, z)].x);
        if (x + 1 < GX) m = max(m, SandVolRead[int3(x+1, y, z)].x);
        if (z > 0)      m = max(m, SandVolRead[int3(x, y, z-1)].x);
        if (z + 1 < GZ) m = max(m, SandVolRead[int3(x, y, z+1)].x);
        if (y > 0)      m = max(m, SandVolRead[int3(x, y-1, z)].x);
        f = m;
    }
    return f;
}

float FloorPileHeight(int x, int z)
{
    x = clamp(x, 0, GX - 1);
    z = clamp(z, 0, GZ - 1);
    int y = 0;
    float sum = 0.0;
    while (y < GY)
    {
        float f = ReadEffectiveFill(x, y, z);
        if (f <= 0.001) break;
        sum += f;
        if (f < 0.90) break;
        y++;
    }
    return sum;
}

[numthreads(16, 1, 16)]
void SandBuildSdfCS(uint3 id : SV_DispatchThreadID)
{
    int x = (int)id.x;
    int z = (int)id.z;
    if (x >= GX || z >= GZ) return;

    float effFill[GY];
    [loop] for (int y = 0; y < GY; y++)
        effFill[y] = ReadEffectiveFill(x, y, z);

    // Smooth continuous floor-dune top height across 3x3 columns so thin margins feather to 0 with zero voxel step!
    float hC = FloorPileHeight(x, z);
    float hAvg = hC * 0.44
               + (FloorPileHeight(x+1, z) + FloorPileHeight(x-1, z) + FloorPileHeight(x, z+1) + FloorPileHeight(x, z-1)) * 0.10
               + (FloorPileHeight(x+1, z+1) + FloorPileHeight(x-1, z+1) + FloorPileHeight(x+1, z-1) + FloorPileHeight(x-1, z-1)) * 0.04;
    // Continuous linear ramp with -0.09 offset: safely below y = 0 when bare (hAvg == 0), zero step jump at margin!
    float floorTop = hAvg * 1.04 - 0.09;

    // Also find elevated overhang sand segments (on statue shoulders, knees, crowns, wings!)
    int startElevated = max(1, (int)ceil(hC) + 1);
    int nSegs = 0;
    float segBot[5];
    float segTop[5];

    int yi = startElevated;
    while (yi < GY && nSegs < 5)
    {
        if (effFill[yi] <= 0.03) { yi++; continue; }
        int b = yi;
        float hSeg = 0.0;
        while (yi < GY && effFill[yi] > 0.03)
        {
            hSeg += effFill[yi];
            if (effFill[yi] < 0.85) { yi++; break; }
            yi++;
        }
        // Smooth elevated cap thickness across 4 horizontal neighbors so caps on thighs, backs & roofs are silky smooth
        float hNbrSum = 0.0;
        [unroll] for (int d = 0; d < 4; d++)
        {
            int2 off = (d == 0) ? int2(1,0) : ((d == 1) ? int2(-1,0) : ((d == 2) ? int2(0,1) : int2(0,-1)));
            float hn = 0.0;
            for (int yn = max(1, b - 1); yn <= min(GY - 1, b + 3); yn++)
                hn += ReadEffectiveFill(x + off.x, yn, z + off.y);
            hNbrSum += hn;
        }
        float hSmooth = lerp(hSeg, hNbrSum * 0.25, 0.45);

        bool restsOnSolid = (b > 0) && (SolidSdf[int3(x, b - 1, z)] <= VoxelSize * 0.5);
        segBot[nSegs] = restsOnSolid ? (float(b) - 2.2) : (float(b) - 0.35);
        segTop[nSegs] = float(b) + hSmooth + 0.04;
        nSegs++;
    }

    [loop] for (int yq = 0; yq < GY; yq++)
    {
        float py = float(yq) + 0.5;
        // Continuous signed distance to floor dune (defined everywhere -> no lateral cliff!)
        float bestD = max(-1.5 - py, py - floorTop) * VoxelSize;

        for (int s = 0; s < nSegs; s++)
        {
            float dSeg = max(segBot[s] - py, py - segTop[s]) * VoxelSize;
            bestD = min(bestD, dSeg);
        }
        SandSdfWrite[int3(x, yq, z)] = clamp(bestD, -0.35, 0.35);
    }
}

Texture3D<float> SandSdfRaw : register(t0);

// Separable/isotropic 3x3x3 smooth pass on SandSdf so 3D normals and dune crests are silky smooth
[numthreads(8, 8, 8)]
void SandSmoothSdfCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)GX || id.y >= (uint)GY || id.z >= (uint)GZ) return;
    int3 c = int3(id);

    float acc = 0.0;
    float wSum = 0.0;
    [unroll] for (int dz = -1; dz <= 1; dz++)
    [unroll] for (int dy = -1; dy <= 1; dy++)
    [unroll] for (int dx = -1; dx <= 1; dx++)
    {
        int3 n = clamp(c + int3(dx, dy, dz), int3(0,0,0), int3(GX-1, GY-1, GZ-1));
        float w = 1.0 / (1.0 + float(dx*dx + dy*dy + dz*dz));
        acc += SandSdfRaw[n] * w;
        wSum += w;
    }
    SandSdfWrite[c] = acc / wSum;
}

// -------------------- 5b. 3-D Volumetric Airborne Sand Plume Shadow & Tyndall Scatter Grid (80x40x64) --------------------

static const int3 AirDimI = int3(80, 40, 64);
static const float3 AirDimF = float3(80.0, 40.0, 64.0);

StructuredBuffer<Grain> GrainsSRV : register(t9);
Texture2D<float2> ShadowMapTex : register(t11); // .x = light NDC depth [0,1], .y = caster opacity
Texture3D<float2> AirTransVol : register(t12);  // .x = Beer-Lambert transmittance, .y = sunlit dust scatter

RWTexture3D<uint> AirCountRW : register(u0);
Texture3D<uint> AirCountIn : register(t0);
RWTexture3D<float2> AirTransOut : register(u0);

// Rotated Vogel-disk PCF lookup against 1024x1024 light-space shadow map (sculptures, polyhedra, chime & cloth flag!)
float SampleMeshShadowPCF(float3 worldPos, float3 biasDir, int tapCount)
{
    float4 lClip = mul(float4(worldPos + biasDir * 0.008, 1.0), LightViewProj);
    float3 ndc = lClip.xyz / max(1e-5, lClip.w);
    float2 uv = float2(ndc.x * 0.5 + 0.5, -ndc.y * 0.5 + 0.5);
    if (any(uv < 0.002) || any(uv > 0.998) || ndc.z <= 0.0 || ndc.z >= 1.0)
        return 1.0;

    float2 baseTexel = uv * 1024.0;
    float rot = Hash31(floor(worldPos * 512.0)) * 6.2831853;
    float zRecv = ndc.z - 0.0026;
    float occSum = 0.0;
    float invN = 1.0 / float(tapCount);

    [loop] for (int i = 0; i < tapCount; i++)
    {
        float r = sqrt((float(i) + 0.5) * invN) * 2.15;
        float theta = float(i) * 2.3999632 + rot;
        float2 off = float2(cos(theta), sin(theta)) * r;
        int2 px = clamp(int2(baseTexel + off), int2(0, 0), int2(1023, 1023));
        float2 sm = ShadowMapTex.Load(int3(px, 0));
        if (zRecv > sm.x)
            occSum += sm.y;
    }

    return clamp(1.0 - (occSum * invN) * 0.92, 0.08, 1.0);
}

// Conservative heightfield-SDF march for dune-on-dune slip-face & overhang self-shadows
float SampleDuneShadow(float3 worldPos, float3 lightDir, Texture3D<float> sandTex, int steps, float tStart)
{
    float res = 1.0;
    float t = tStart;
    [loop] for (int i = 0; i < steps; i++)
    {
        float3 p = worldPos + lightDir * t;
        if (any(p < BoxMin - 0.03) || any(p > BoxMax + 0.03)) break;
        float d = sandTex.SampleLevel(LinearClamp, saturate(UvFromWorld(p)), 0);
        if (d < -0.0025) return 0.08;
        res = min(res, 10.5 * max(0.0, d + 0.0015) / t);
        t += clamp(max(d, 0.0) * 0.55, 0.015, 0.062);
    }
    return clamp(res, 0.08, 1.0);
}

[numthreads(8, 8, 8)]
void AirClearCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 80u || id.y >= 40u || id.z >= 64u) return;
    AirCountRW[id] = 0u;
}

[numthreads(256, 1, 1)]
void GrainSplatAirCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= GrainCount) return;
    Grain g = GrainsSRV[id.x];
    if (g.Active <= 0.0) return;

    float3 uv = UvFromWorld(g.Pos);
    if (any(uv < 0.0) || any(uv >= 1.0)) return;
    int3 ac = clamp(int3(uv * AirDimF), int3(0, 0, 0), AirDimI - 1);
    InterlockedAdd(AirCountRW[ac], 1u);
}

float SampleAirDensitySmooth(float3 wp)
{
    float3 fc = saturate(UvFromWorld(wp)) * AirDimF - 0.5;
    int3 baseC = int3(floor(fc));
    float3 fracC = frac(fc);

    float c000 = float(AirCountIn[clamp(baseC + int3(0, 0, 0), int3(0,0,0), AirDimI - 1)]);
    float c100 = float(AirCountIn[clamp(baseC + int3(1, 0, 0), int3(0,0,0), AirDimI - 1)]);
    float c010 = float(AirCountIn[clamp(baseC + int3(0, 1, 0), int3(0,0,0), AirDimI - 1)]);
    float c110 = float(AirCountIn[clamp(baseC + int3(1, 1, 0), int3(0,0,0), AirDimI - 1)]);
    float c001 = float(AirCountIn[clamp(baseC + int3(0, 0, 1), int3(0,0,0), AirDimI - 1)]);
    float c101 = float(AirCountIn[clamp(baseC + int3(1, 0, 1), int3(0,0,0), AirDimI - 1)]);
    float c011 = float(AirCountIn[clamp(baseC + int3(0, 1, 1), int3(0,0,0), AirDimI - 1)]);
    float c111 = float(AirCountIn[clamp(baseC + int3(1, 1, 1), int3(0,0,0), AirDimI - 1)]);

    float c00 = lerp(c000, c100, fracC.x);
    float c10 = lerp(c010, c110, fracC.x);
    float c01 = lerp(c001, c101, fracC.x);
    float c11 = lerp(c011, c111, fracC.x);
    return lerp(lerp(c00, c10, fracC.y), lerp(c01, c11, fracC.y), fracC.z);
}

// Beer-Lambert optical depth (.x) + shadow-masked Tyndall sunlit dust density (.y)!
[numthreads(8, 8, 8)]
void AirShadowCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 80u || id.y >= 40u || id.z >= 64u) return;
    float3 wp = BoxMin + ((float3(id) + 0.5) / AirDimF) * BoxSpan;
    float3 L = normalize(KeyLightDir);
    bool isSnow = (RenderExtra.y > 0.5);
    float sigma = isSnow ? 0.0110 : 0.0145;

    float tau = 0.0;
    [unroll] for (int s = 1; s <= 22; s++)
    {
        float3 p = wp + L * (0.044 * float(s));
        if (any(p < BoxMin) || any(p > BoxMax)) break;
        tau += SampleAirDensitySmooth(p) * sigma;
    }
    float trans = clamp(exp(-tau), 0.46, 1.0);

    float localDust = SampleAirDensitySmooth(wp);
    float litScatter = 0.0;
    if (localDust > 0.015)
    {
        float shM = SampleMeshShadowPCF(wp, L, 3);
        float shD = SampleDuneShadow(wp, L, SandSdfRead, 6, 0.030);
        float sh = saturate((min(shM, shD) - 0.08) / 0.92);
        litScatter = saturate(localDust * 0.16) * trans * sh;
    }

    AirTransOut[id] = float2(trans, litScatter);
}

// -------------------- 6. 3D Rendering: Sculptures, Sand Raymarcher, Particles, Contours & Vitrine --------------------

float SampleAirPlumeTransmittance(float3 worldPos)
{
    return AirTransVol.SampleLevel(LinearClamp, saturate(UvFromWorld(worldPos)), 0).x;
}

float EvalSceneShadow(float3 worldPos, float3 N, float3 lightDir, Texture3D<float> sandTex)
{
    float mapSh  = SampleMeshShadowPCF(worldPos, N, 9);
    float nBias  = lerp(0.026, 0.015, saturate(dot(N, lightDir) * 2.2));
    float duneSh = SampleDuneShadow(worldPos + N * nBias, lightDir, sandTex, 22, 0.028);
    float airSh  = SampleAirPlumeTransmittance(worldPos + N * 0.020);
    return min(mapSh, duneSh) * airSh;
}

struct MeshVsIn
{
    float3 Pos : POSITION;
    float Ao : TEXCOORD0;
    float3 Normal : NORMAL;
    float Curv : TEXCOORD1;
};

struct MeshPsIn
{
    float4 PosH : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 AoCurv : TEXCOORD2;
};

MeshPsIn MeshVS(MeshVsIn vin)
{
    float4 wp;
    float3 wn;
    if (ActiveObj < 6u)
    {
        PlacedObj o = Objects[ActiveObj];
        wp = mul(float4(vin.Pos, 1.0), o.World);
        wn = normalize(mul(float4(vin.Normal, 0.0), o.World).xyz);
    }
    else
    {
        // Dynamic world-space meshes: Wind-Chime (6), Roman Vexillum cloth (7), Linen Pennant cloth (8)
        wp = float4(vin.Pos, 1.0);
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
        float cutDissolve = DissolveCutHeight(pin.WorldPos, TransitionParams.x);
        if (pin.WorldPos.y > cutDissolve)
            discard;
    }
    // Stone/basalt = 1.0 opaque; bronze chime/staff = 0.92; woven wool/linen banner = 0.78 (warm fabric translucency!)
    float opacity = (ActiveObj < 6u) ? 1.0 : ((ActiveObj == 6u) ? 0.92 : 0.78);
    return float2(saturate(pin.PosH.z), opacity);
}

struct MeshPsOut
{
    float4 Color : SV_Target0;
    float RayDist : SV_Target1;
};

MeshPsOut MeshPS(MeshPsIn pin, bool isFrontFace : SV_IsFrontFace)
{
    // Top-down sand-ification applies ONLY to static solid models (ActiveObj < 6),
    // never to the kinetic witnesses (Wind-Chime, Staff & Cloth Banner, ActiveObj >= 6)!
    float cutDissolve = 10.0;
    if (ActiveObj < 6u)
    {
        cutDissolve = DissolveCutHeight(pin.WorldPos, TransitionParams.x);
        if (pin.WorldPos.y > cutDissolve)
            discard;
    }

    float3 N = normalize(pin.WorldNormal);
    if (!isFrontFace && ActiveObj >= 6u) N = -N;
    float3 V = normalize(CameraPos - pin.WorldPos);
    float3 L = normalize(KeyLightDir);

    float3 marbleCol, basaltCol, travCol, sandBright, sandShadow;
    GetPaletteColors(Palette, marbleCol, basaltCol, travCol, sandBright, sandShadow);

    float shadow = EvalSceneShadow(pin.WorldPos, N, L, SandSdfRead);
    float ndl = saturate(dot(N, L));
    float3 H = normalize(L + V);
    float3 rimDir = normalize(float3(-L.x, 0.35, -L.z));
    float rim = pow(1.0 - saturate(dot(N, V)), 3.2) * saturate(dot(N, rimDir) * 0.6 + 0.4);
    float3 keyCol = KeyColorAndArc.xyz;
    float3 fillCol = lerp(float3(0.14, 0.16, 0.20), float3(0.11, 0.14, 0.22), KeyColorAndArc.w);

    // Dynamic Wind-Chime, Staff & Cloth Banner materials (ActiveObj >= 6)
    if (ActiveObj >= 6u)
    {
        float aoDyn = lerp(0.30, 1.0, abs(pin.AoCurv.x));
        float3 dynCol;

        if (ActiveObj == 6u)
        {
            if (pin.AoCurv.x >= 0.0)
            {
                // Brushed patinated bronze (chime tubes, canopy, wind-sail, banner staff & crossbar)
                float3 bronzeBase = float3(0.44, 0.32, 0.19) * (0.94 + 0.12 * Noise3(pin.WorldPos * 95.0));
                float specB = pow(saturate(dot(N, H)), 36.0) * 0.46 * shadow;
                float strikeGlow = saturate(pin.AoCurv.y);
                dynCol = bronzeBase * (keyCol * (ndl * 0.82 + 0.10) * shadow + fillCol * aoDyn * 1.25)
                       + float3(0.95, 0.78, 0.50) * specB
                       + float3(0.28, 0.24, 0.20) * rim * 0.35
                       + float3(0.42, 0.30, 0.14) * strikeGlow;
            }
            else
            {
                // Oiled dark walnut striker & fine suspension cord
                float3 woodBase = float3(0.15, 0.11, 0.085);
                float specW = pow(saturate(dot(N, H)), 18.0) * 0.08 * shadow;
                dynCol = woodBase * (keyCol * ndl * 0.80 * shadow + fillCol * aoDyn * 1.2) + specW;
            }
        }
        else
        {
            // Woven cloth banner: ActiveObj == 7 -> Roman Vexillum (deep oxide-crimson + antique border)
            //                     ActiveObj == 8 -> Minimalist Pennant (raw unbleached museum linen)
            float weave = (Noise3(pin.WorldPos * 240.0) - 0.5) * 0.08;
            float borderMask = smoothstep(0.052, 0.020, pin.AoCurv.y);

            float3 clothBase;
            if (ActiveObj == 7u)
            {
                float3 crimson = (Palette >= 2u) ? float3(0.30, 0.14, 0.13) : float3(0.44, 0.115, 0.095);
                float3 trim    = (Palette >= 2u) ? float3(0.46, 0.42, 0.36) : float3(0.56, 0.41, 0.22);
                clothBase = lerp(crimson, trim, borderMask * 0.65) * (1.0 + weave);
            }
            else
            {
                float3 linen = (Palette == 2u) ? float3(0.62, 0.61, 0.58) : float3(0.64, 0.58, 0.49);
                float3 hem   = linen * 0.76;
                clothBase = lerp(linen, hem, borderMask * 0.55) * (1.0 + weave);
            }

            // Soft diffuse + warm translucent backlit scattering through the woven fabric!
            float backLight = saturate(dot(-N, L)) * 0.34 * shadow;
            float wrapC = saturate((dot(N, L) + 0.22) / 1.22);
            float sheen = pow(1.0 - saturate(abs(dot(N, V))), 2.6) * 0.08;

            dynCol = clothBase * (keyCol * (wrapC * 0.80 + backLight) * shadow + fillCol * aoDyn * 1.15)
                   + clothBase * sheen;
        }

        MeshPsOut dynOut;
        dynOut.Color = float4(dynCol, 1.0);
        dynOut.RayDist = length(pin.WorldPos - CameraPos);
        return dynOut;
    }

    float matKind = Objects[ActiveObj].SdfInvSpanAndMat.w;
    float3 baseAlbedo = (matKind < 0.5) ? marbleCol : ((matKind < 1.5) ? basaltCol : travCol);

    // Subtle procedural stone micro-vein / chisel texture
    float stoneGrain = Noise3(pin.WorldPos * 38.0) * 0.05 + Noise3(pin.WorldPos * 140.0) * 0.025;
    baseAlbedo *= (0.96 + stoneGrain);

    // Check nearby sand SDF & upward concavity for delicate micro-dusting in crevices (using exact local voxel RGB!)
    float3 uv = saturate(UvFromWorld(pin.WorldPos + N * 0.008));
    float dSand = SandSdfRead.SampleLevel(LinearClamp, uv, 0);
    float4 sandCell = SandVolRead.SampleLevel(LinearClamp, uv, 0);
    float4 sandBelow = SandVolRead.SampleLevel(LinearClamp, saturate(UvFromWorld(pin.WorldPos)), 0);
    float hasRealSand = saturate(max(sandCell.x, sandBelow.x) * 8.0);
    bool isSnowMesh = (RenderExtra.y > 0.5);

    float4 dustPremul = sandCell + sandBelow;
    float3 dustAlbedo = (dustPremul.x > 1e-4) ? (dustPremul.yzw / dustPremul.x) : sandBright;

    float upward = saturate((N.y - 0.18) * 1.6);
    float cavity = saturate((pin.AoCurv.y - 0.46) * 2.4 + (1.0 - pin.AoCurv.x) * 0.45);
    float nearDrift = smoothstep(0.022, -0.004, dSand) * hasRealSand;
    float creviceDust = saturate(nearDrift * 0.82 + upward * cavity * saturate(sandCell.x * 4.5) * 0.72);

    // Windward Rime Frost (Snow mode) & Aeolian Sandblast Burnish (Sand mode) on exposed upwind ridges & brows!
    float windExposure = RenderExtra.w;
    float intoWind = saturate(dot(-N, WindDir) * 1.15 - 0.08);
    float uNearMag = length(VelIn.SampleLevel(LinearClamp, saturate(UvFromWorld(pin.WorldPos + N * (VoxelSize * 2.0))), 0).xyz);
    float windReached = smoothstep(0.25, 1.35, uNearMag);
    float salientRidge = saturate(1.22 - pin.AoCurv.y * 1.25) * saturate(pin.AoCurv.x * 1.15);

    float rimeFrost = isSnowMesh
        ? saturate(intoWind * windReached * (0.42 + 0.58 * salientRidge) * windExposure * 1.35 * (0.65 + 0.35 * Noise3(pin.WorldPos * 55.0)))
        : 0.0;
    float burnish = (!isSnowMesh)
        ? saturate(intoWind * windReached * salientRidge * windExposure * 1.20)
        : 0.0;

    float3 albedo = lerp(baseAlbedo, dustAlbedo, creviceDust);
    albedo = lerp(albedo, float3(0.89, 0.94, 1.00), rimeFrost * 0.76);
    albedo *= (1.0 + burnish * 0.07);
    float ao = lerp(0.25, 1.0, pin.AoCurv.x);

    float wrap = saturate((dot(N, L) + 0.25) / 1.25);
    float specPow = ((matKind > 0.5 && matKind < 1.5) ? 42.0 : 22.0) * (1.0 + burnish * 0.75);
    float specAmt = ((matKind > 0.5 && matKind < 1.5) ? 0.14 : 0.06) + burnish * 0.13;
    float frostSparkle = rimeFrost * smoothstep(0.975, 0.998, Hash31(floor(pin.WorldPos * 340.0))) * pow(saturate(dot(N, H)), 14.0) * 0.75;
    float spec = (pow(saturate(dot(N, H)), specPow) * specAmt * (1.0 - creviceDust) + frostSparkle) * shadow;

    float3 col = albedo * (keyCol * (ndl * 0.78 + wrap * 0.16) * shadow + fillCol * ao)
               + float3(0.22, 0.25, 0.30) * rim * ao * 0.38
               + spec;

    // Granular crumbling cross-section & rim right along the descending sand-ification plane:
    // uses the EXACT SAME baseAlbedo as the solid itself, differing only by rough granular sand normals!
    bool dissolvingNow = (TransitionParams.x < 1.28);
    float rimBand = dissolvingNow ? smoothstep(cutDissolve - 0.028, cutDissolve - 0.002, pin.WorldPos.y) : 0.0;
    if (dissolvingNow && (!isFrontFace || rimBand > 0.01))
    {
        float3 granN = normalize((!isFrontFace ? float3(0.0, 1.0, 0.0) : N)
                     + (float3(Noise3(pin.WorldPos * 240.0), Noise3(pin.WorldPos * 240.0 + 13.7), Noise3(pin.WorldPos * 240.0 + 31.1)) - 0.5) * 0.30);
        float gNdl = saturate(dot(granN, L));
        float gWrap = saturate((dot(granN, L) + 0.25) / 1.25);
        float3 crumbleCol = baseAlbedo * (0.95 + 0.10 * Noise3(pin.WorldPos * 210.0))
                          * (keyCol * (gNdl * 0.78 + gWrap * 0.16) * shadow + fillCol * 0.85);
        col = !isFrontFace ? crumbleCol : lerp(col, crumbleCol, rimBand * 0.92);
    }

    // Optional Reading == 2: Aerodynamic Surface Shear diagnostic tint
    if (Reading == 2u)
    {
        float3 uNear = VelIn.SampleLevel(LinearClamp, saturate(UvFromWorld(pin.WorldPos + N * (VoxelSize * 1.8))), 0).xyz;
        float s = saturate(length(uNear) / max(0.5, WindSpeed * 1.35));
        float3 shelterTint = lerp(float3(0.18, 0.48, 0.85), float3(0.95, 0.42, 0.18), s);
        col = lerp(col, col * 0.45 + shelterTint * 0.55 * ao, 0.65);
    }

    MeshPsOut pout;
    pout.Color = float4(col, 1.0);
    pout.RayDist = length(pin.WorldPos - CameraPos);
    return pout;
}

// ---------- Fullscreen Quad & Volumetric Sand Raymarcher ----------

struct FsOut
{
    float4 PosH : SV_Position;
    float2 Uv : TEXCOORD0;
};

FsOut FullscreenVS(uint vid : SV_VertexID)
{
    float2 uv = float2((vid << 1) & 2, vid & 2);
    FsOut o;
    o.Uv = uv;
    o.PosH = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
    return o;
}

Texture2D<float> MeshDistTex : register(t8);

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

float SampleSandSurface(float3 wp)
{
    // Clip sand cleanly to the interior of the vitrine [BoxMin..BoxMax] with floor at y = 0
    float boxClip = max(
        max(BoxMin.x - wp.x, wp.x - BoxMax.x),
        max(-wp.y, max(wp.y - BoxMax.y, max(BoxMin.z - wp.z, wp.z - BoxMax.z))));
    float dSand = SandSdfRead.SampleLevel(LinearClamp, saturate(UvFromWorld(wp)), 0);
    return max(dSand, boxClip);
}

float3 CalcSandNormal(float3 wp)
{
    float e = VoxelSize * 0.65;
    // Tetrahedral gradient (4 samples!)
    float2 k = float2(1.0, -1.0);
    float3 g = k.xyy * SampleSandSurface(wp + k.xyy * e)
             + k.yyx * SampleSandSurface(wp + k.yyx * e)
             + k.yxy * SampleSandSurface(wp + k.yxy * e)
             + k.xxx * SampleSandSurface(wp + k.xxx * e);
    float l = length(g);
    return l > 1e-6 ? g / l : float3(0, 1, 0);
}

struct SandRayOut
{
    float4 Color : SV_Target0;
    float Depth : SV_Depth;
};

SandRayOut SandRayPS(FsOut pin)
{
    int2 pix = int2(pin.PosH.xy);
    float tMesh = MeshDistTex.Load(int3(pix, 0));

    // Reconstruct world ray from NDC
    float2 ndc = float2(pin.Uv.x * 2.0 - 1.0, 1.0 - pin.Uv.y * 2.0);
    float4 nearW = mul(float4(ndc, 0.0, 1.0), InvViewProj);
    float4 farW  = mul(float4(ndc, 1.0, 1.0), InvViewProj);
    float3 pNear = nearW.xyz / nearW.w;
    float3 pFar  = farW.xyz / farW.w;
    float3 ro = CameraPos;
    float3 rd = normalize(pFar - pNear);

    float tEnter, tExit;
    if (!RayBoxIntersect(ro, rd, BoxMin, BoxMax, tEnter, tExit))
        discard;

    float tMax = min(tExit, tMesh + 0.004);
    if (tEnter >= tMax)
        discard;

    float t = tEnter;
    bool hit = false;
    float prevT = t;

    [loop] for (int step = 0; step < 128; step++)
    {
        if (t > tMax) break;
        float3 p = ro + rd * t;
        float d = SampleSandSurface(p);
        if (d <= 0.0006)
        {
            // 6-step bisection refinement for velvety, zero-banding sand surface
            float lo = prevT;
            float hi = t;
            [unroll] for (int b = 0; b < 6; b++)
            {
                float mid = 0.5 * (lo + hi);
                if (SampleSandSurface(ro + rd * mid) <= 0.0006) hi = mid;
                else lo = mid;
            }
            t = hi;
            hit = true;
            break;
        }
        prevT = t;
        t += max(d * 0.72, VoxelSize * 0.42);
    }

    if (!hit || t > tMesh + 0.0015)
        discard;

    float3 hitPos = ro + rd * t;
    float3 N = CalcSandNormal(hitPos);

    // Sample premultiplied mass-RGB albedo & slide activity!
    // Because SandVol stores (fill, fill * RGB) and (0,0,0,0) in empty/solid cells, summing trilinear taps
    // gives the exact mass-weighted RGB with zero color bleed from empty air or solid boundaries!
    float3 uvIn = saturate(UvFromWorld(hitPos - N * (VoxelSize * 0.55)));
    float4 sv = SandVolRead.SampleLevel(LinearClamp, uvIn, 0);
    if (sv.x < 0.025)
    {
        float3 dUv = (VoxelSize * 1.25) / (BoxMax - BoxMin);
        sv += SandVolRead.SampleLevel(LinearClamp, saturate(uvIn + float3( dUv.x, 0, 0)), 0);
        sv += SandVolRead.SampleLevel(LinearClamp, saturate(uvIn + float3(-dUv.x, 0, 0)), 0);
        sv += SandVolRead.SampleLevel(LinearClamp, saturate(uvIn + float3(0,  dUv.y, 0)), 0);
        sv += SandVolRead.SampleLevel(LinearClamp, saturate(uvIn + float3(0, -dUv.y, 0)), 0);
        sv += SandVolRead.SampleLevel(LinearClamp, saturate(uvIn + float3(0, 0,  dUv.z)), 0);
        sv += SandVolRead.SampleLevel(LinearClamp, saturate(uvIn + float3(0, 0, -dUv.z)), 0);
    }

    float slideGlow = saturate(SlideVolRead.SampleLevel(LinearClamp, uvIn, 0));
    float blurOn = RenderExtra.x;
    float slideBlur = slideGlow * blurOn;

    // Aeolian wind-ripple micro-relief (suppressed in Snow mode so snowdrifts stay velvety smooth!)
    bool isSnow = (RenderExtra.y > 0.5);
    float3 rippleAxis = normalize(float3(WeatherExtra.z, 0.0, WeatherExtra.w) + float3(1e-5, 0.0, 0.0));
    float rippleCoord = dot(hitPos, rippleAxis) * 62.0 + Noise3(hitPos * 9.0) * 2.4;
    float rippleSlope = cos(rippleCoord) * (isSnow ? 0.008 : 0.055) * saturate(N.y * 1.2);

    // Downslope fall-line direction for active avalanche motion-streak smoothing
    float3 downSlope = normalize(float3(0.0, -1.0, 0.0) - N * (-N.y) + float3(1e-5, 0.0, 0.0));
    float3 grainSamplePos = hitPos * 260.0;
    float3 grainBump = float3(
        Noise3(grainSamplePos) - 0.5,
        Noise3(grainSamplePos + 17.3) - 0.5,
        Noise3(grainSamplePos + 41.7) - 0.5);
    if (slideBlur > 0.02)
    {
        // 3-tap shutter average along the avalanche fall line softens sliding grains into silky flow
        float3 stepFlow = downSlope * (2.6 * slideBlur);
        float3 bF = float3(Noise3(grainSamplePos + stepFlow) - 0.5, Noise3(grainSamplePos + stepFlow + 17.3) - 0.5, Noise3(grainSamplePos + stepFlow + 41.7) - 0.5);
        float3 bB = float3(Noise3(grainSamplePos - stepFlow) - 0.5, Noise3(grainSamplePos - stepFlow + 17.3) - 0.5, Noise3(grainSamplePos - stepFlow + 41.7) - 0.5);
        grainBump = lerp(grainBump, (bB + grainBump + bF) / 3.0, slideBlur * 0.85);
    }
    N = normalize(N + rippleAxis * rippleSlope + grainBump * 0.11);

    float3 V = -rd;
    float3 L = normalize(KeyLightDir);

    float3 marbleCol, basaltCol, travCol, sandBright, sandShadow;
    GetPaletteColors(Palette, marbleCol, basaltCol, travCol, sandBright, sandShadow);

    // Unpremultiply exact voxel RGB albedo (sandified marble == marbleCol, sandified basalt == basaltCol!)
    float3 albedo = (sv.x > 1e-4) ? (sv.yzw / sv.x) : sandBright;
    if (Reading == 1u) // Strata reading heightens subtle color differences & sedimentary laminae
    {
        float3 meanRef = sandBright;
        albedo = saturate(meanRef + (albedo - meanRef) * 1.55);
        albedo *= (1.0 + sin(hitPos.y * 68.0 + dot(albedo, 9.0)) * 0.07 * (1.0 - saturate(N.y * 0.85)));
    }
    albedo *= (0.95 + (isSnow ? 0.05 : 0.09) * Noise3(hitPos * 190.0));
    albedo *= (1.0 + slideGlow * 0.06);

    float shadow = EvalSceneShadow(hitPos, N, L, SandSdfRead);
    float ndl = saturate(dot(N, L));

    // Unified physical illumination matching MeshPS so sandified solids match their parent solid color identically!
    float wrap = isSnow ? saturate((dot(N, L) + 0.32) / 1.32) : saturate((dot(N, L) + 0.25) / 1.25);
    float3 keyCol = KeyColorAndArc.xyz;
    float3 baseFill = lerp(float3(0.14, 0.16, 0.20), float3(0.11, 0.14, 0.22), KeyColorAndArc.w);
    float3 fillCol = isSnow ? float3(0.18, 0.24, 0.34) : baseFill;

    float glintHash = Hash31(floor(hitPos * 380.0));
    float3 H = normalize(L + V);
    float glint = smoothstep(isSnow ? 0.980 : 0.987, 0.999, glintHash) * pow(saturate(dot(N, H)), 16.0) * shadow * (isSnow ? 0.75 : 0.45) * (1.0 - 0.72 * slideBlur);

    float dSolidNear = SolidSdf.SampleLevel(LinearClamp, saturate(UvFromWorld(hitPos + N * 0.02)), 0);
    float contactAo = lerp(0.42, 1.0, saturate(dSolidNear / 0.10));

    // Subtle sand-trough / concave slip-face self-occlusion where two dunes or slip-faces meet
    float dSky1 = SandSdfRead.SampleLevel(LinearClamp, saturate(UvFromWorld(hitPos + float3(0.0, 0.036, 0.0))), 0);
    float dSky2 = SandSdfRead.SampleLevel(LinearClamp, saturate(UvFromWorld(hitPos + N * 0.024 + float3(0.0, 0.022, 0.0))), 0);
    float troughAo = lerp(0.68, 1.0, saturate((dSky1 + dSky2) * 15.0));
    float totalAo = contactAo * troughAo;

    float3 glintTint = isSnow ? float3(0.92, 0.97, 1.05) : lerp(albedo * 1.35, float3(1.0, 0.96, 0.88), 0.5);
    float3 col = albedo * (keyCol * (ndl * 0.78 + wrap * 0.16) * shadow + fillCol * totalAo)
               + glint * glintTint;

    if (Reading == 3u) // Avalanche & Repose reading: highlight active slip-faces
    {
        float slopeSin = sqrt(saturate(1.0 - N.y * N.y));
        col = lerp(col * 0.65, float3(0.98, 0.52, 0.16), slideGlow * 0.75 + smoothstep(0.50, 0.66, slopeSin) * 0.25);
    }

    float4 clipPos = mul(float4(hitPos, 1.0), ViewProj);

    SandRayOut sout;
    sout.Color = float4(col, 1.0);
    sout.Depth = saturate(clipPos.z / clipPos.w);
    return sout;
}

// ---------- Airborne Sand Particle Billboards / Motion Streaks ----------

struct GrainPsIn
{
    float4 PosH : SV_Position;
    float3 CapsuleCoord : TEXCOORD0; // .xy = local px coords (along, perp), .z = halfStreakPx
    float4 Color : TEXCOORD1;
};

GrainPsIn GrainVS(uint vid : SV_VertexID)
{
    uint gid = vid / 6u;
    uint corner = vid % 6u;

    GrainPsIn o;
    Grain g = GrainsSRV[gid];
    if (g.Active <= 0.0)
    {
        o.PosH = float4(-10.0, -10.0, 0.0, 1.0);
        o.CapsuleCoord = 0.0;
        o.Color = 0.0;
        return o;
    }

    static const float2 quad[6] = {
        float2(-1, -1), float2( 1, -1), float2( 1,  1),
        float2(-1, -1), float2( 1,  1), float2(-1,  1)
    };
    float2 q = quad[corner];

    float blurOn = RenderExtra.x;
    bool isSnow = (RenderExtra.y > 0.5);
    // Subtle ~1/165s photographic shutter interval when Motion Blur is On; 0 (pinpoint) when Off
    float shutterDt = (isSnow ? 0.0065 : 0.0056) * blurOn;

    float4 cClip    = mul(float4(g.Pos, 1.0), ViewProj);
    float4 tailClip = mul(float4(g.Pos - g.Vel * (0.5 * shutterDt), 1.0), ViewProj);
    float4 headClip = mul(float4(g.Pos + g.Vel * (0.5 * shutterDt), 1.0), ViewProj);

    float2 tailNdc = tailClip.xy / max(1e-4, tailClip.w);
    float2 headNdc = headClip.xy / max(1e-4, headClip.w);
    float2 pxSize = 2.0 / Resolution;

    float2 deltaPx = (headNdc - tailNdc) / pxSize;
    float streakPx = min(length(deltaPx), isSnow ? 5.2 : 4.5);
    float2 dirPx = (streakPx > 0.15) ? normalize(deltaPx) : float2(1.0, 0.0);
    float2 perpPx = float2(-dirPx.y, dirPx.x);

    // Snow preserves the fluffy 1.02..1.48 px flake scale; Sand is tighter & crisper (0.76..1.02 px)!
    float radiusPx = isSnow
        ? (lerp(1.02, 1.48, g.Seed) + 0.18 * blurOn)
        : (lerp(0.76, 1.02, g.Seed) + 0.10 * blurOn);
    float halfStreakPx = 0.5 * streakPx;
    float halfSpanAlong = halfStreakPx + radiusPx;

    float2 localPx = float2(q.x * halfSpanAlong, q.y * radiusPx);
    float2 offsetNdc = (dirPx * localPx.x + perpPx * localPx.y) * pxSize;

    // Full 3-part shadow on every airborne grain:
    // 1) 1024x1024 light-space PCF shadow from statues, polyhedra, chime & cloth flag
    // 2) SandSdf leeward dune shadow
    // 3) 3-D Beer-Lambert volumetric plume shadow from upwind sand clouds
    float3 L = normalize(KeyLightDir);
    float mapSh   = SampleMeshShadowPCF(g.Pos, L, 4);
    float duneSh  = SampleDuneShadow(g.Pos, L, SandSdfRead, 8, 0.030);
    float plumeSh = lerp(1.0, SampleAirPlumeTransmittance(g.Pos + L * 0.045), 0.85);
    float shadow  = min(mapSh, duneSh) * plumeSh;

    float3 grainFill = lerp(float3(0.14, 0.16, 0.20), float3(0.11, 0.14, 0.22), KeyColorAndArc.w);
    float3 grainCol = g.Albedo * (KeyColorAndArc.xyz * 1.10 * shadow + grainFill) * lerp(0.90, 1.12, g.Seed);
    bool isScoured = (g.Active >= 1.5);
    float baseAlpha = isSnow
        ? (isScoured ? lerp(0.18, 0.36, g.Seed) : lerp(0.12, 0.26, g.Seed))
        : (isScoured ? lerp(0.15, 0.31, g.Seed) : lerp(0.09, 0.20, g.Seed));

    float exposureConserve = (2.0 * radiusPx) / (2.0 * radiusPx + 0.34 * streakPx);
    float alpha = baseAlpha * exposureConserve;

    o.PosH = float4(cClip.xy + offsetNdc * cClip.w, cClip.z, cClip.w);
    o.CapsuleCoord = float3(localPx / radiusPx, halfStreakPx / radiusPx);
    o.Color = float4(grainCol, alpha);
    return o;
}

float4 GrainPS(GrainPsIn pin) : SV_Target0
{
    // Exact 2-D shutter capsule distance in normalized grain-radius units
    float halfSeg = pin.CapsuleCoord.z;
    float dx = max(abs(pin.CapsuleCoord.x) - halfSeg, 0.0);
    float dy = pin.CapsuleCoord.y;
    float r2 = dx * dx + dy * dy;
    if (r2 > 1.0) discard;

    float alongNorm = (halfSeg > 0.05) ? saturate((pin.CapsuleCoord.x + halfSeg) / (2.0 * halfSeg)) : 1.0;
    float shutterTaper = lerp(0.75, 1.0, alongNorm);

    // Snowflakes have a softer feathery edge; Sand grains have a tighter mineral core
    float innerCore = (RenderExtra.y > 0.5) ? 0.08 : 0.24;
    float falloff = smoothstep(1.0, innerCore, r2) * shutterTaper;
    return float4(pin.Color.rgb, pin.Color.a * falloff);
}

// ---------- Sparse Wind Contour Ribbons ----------

StructuredBuffer<ContourNode> ContoursSRV : register(t10);

struct ContourPsIn
{
    float4 PosH : SV_Position;
    float V : TEXCOORD0;
    float4 Color : TEXCOORD1;
};

ContourPsIn ContourVS(uint vid : SV_VertexID)
{
    // Each segment s in [0 .. ContourLen-2] has 6 vertices
    uint segsPerTrail = ContourLen - 1u;
    uint globalSeg = vid / 6u;
    uint corner = vid % 6u;
    uint trailId = globalSeg / segsPerTrail;
    uint segIdx = globalSeg % segsPerTrail;

    ContourPsIn o;
    uint i0 = trailId * ContourLen + segIdx;
    uint i1 = i0 + 1u;

    ContourNode n0 = ContoursSRV[i0];
    ContourNode n1 = ContoursSRV[i1];

    float distJump = length(n0.Pos - n1.Pos);
    if (n0.SpeedAndAlpha <= 0.001 || n1.SpeedAndAlpha <= 0.001 || distJump > 0.22 || distJump < 1e-5)
    {
        o.PosH = float4(-10.0, -10.0, 0.0, 1.0);
        o.V = 0.0;
        o.Color = 0.0;
        return o;
    }

    static const float2 q[6] = {
        float2(0, -1), float2(1, -1), float2(1,  1),
        float2(0, -1), float2(1,  1), float2(0,  1)
    };
    float2 uv = q[corner];

    float4 c0 = mul(float4(n0.Pos, 1.0), ViewProj);
    float4 c1 = mul(float4(n1.Pos, 1.0), ViewProj);
    float2 p0 = c0.xy / max(1e-4, c0.w);
    float2 p1 = c1.xy / max(1e-4, c1.w);

    float2 pxSize = 2.0 / Resolution;
    float2 dPx = (p1 - p0) / pxSize;
    float dLen = length(dPx);
    float2 tang = (dLen > 1e-3) ? (dPx / dLen) : float2(1, 0);
    float2 perp = float2(-tang.y, tang.x);

    float4 cClip = lerp(c0, c1, uv.x);
    float halfWidthPx = 1.15;
    cClip.xy += (perp * uv.y * halfWidthPx * pxSize) * cClip.w;

    float uFrac = (float(segIdx) + uv.x) / float(segsPerTrail);
    // Taper head and tail into clean architectural calligraphy
    float taper = sin(uFrac * 3.14159265);
    taper = pow(saturate(taper), 0.75);

    float spd = lerp(n0.SpeedAndAlpha, n1.SpeedAndAlpha, uv.x);
    // Normalize against fixed physical reference speed so LaminarCalm reads calm/dim-gray and DryGales glow silver-blue!
    float refSpd = max(0.8, WeatherExtra.y * 1.55);
    float spdNorm = saturate(spd / refSpd);

    float3 slowCol = float3(0.32, 0.35, 0.40);
    float3 fastCol = float3(0.80, 0.90, 1.00);
    float3 lineCol = lerp(slowCol, fastCol, spdNorm);
    float alpha = taper * lerp(0.15, 0.55, spdNorm) * saturate(ContourAmount * 1.6);

    o.PosH = cClip;
    o.V = uv.y;
    o.Color = float4(lineCol, alpha);
    return o;
}

float4 ContourPS(ContourPsIn pin) : SV_Target0
{
    float aa = 1.0 - abs(pin.V);
    return float4(pin.Color.rgb, pin.Color.a * smoothstep(0.0, 0.85, aa));
}

// ---------- Wireframe Bounding Volume (12 extremely fine medium-gray axis-aligned borders) ----------

struct BoxEdge
{
    float3 A;
    float3 B;
};

static const BoxEdge VitrineEdges[12] = {
    // Bottom rectangle (y = 0)
    { float3(-1.25, 0.00, -1.00), float3( 1.25, 0.00, -1.00) },
    { float3( 1.25, 0.00, -1.00), float3( 1.25, 0.00,  1.00) },
    { float3( 1.25, 0.00,  1.00), float3(-1.25, 0.00,  1.00) },
    { float3(-1.25, 0.00,  1.00), float3(-1.25, 0.00, -1.00) },
    // Top rectangle (y = 1.25)
    { float3(-1.25, 1.25, -1.00), float3( 1.25, 1.25, -1.00) },
    { float3( 1.25, 1.25, -1.00), float3( 1.25, 1.25,  1.00) },
    { float3( 1.25, 1.25,  1.00), float3(-1.25, 1.25,  1.00) },
    { float3(-1.25, 1.25,  1.00), float3(-1.25, 1.25, -1.00) },
    // Four vertical pillars
    { float3(-1.25, 0.00, -1.00), float3(-1.25, 1.25, -1.00) },
    { float3( 1.25, 0.00, -1.00), float3( 1.25, 1.25, -1.00) },
    { float3( 1.25, 0.00,  1.00), float3( 1.25, 1.25,  1.00) },
    { float3(-1.25, 0.00,  1.00), float3(-1.25, 1.25,  1.00) }
};

struct BoxPsIn
{
    float4 PosH : SV_Position;
    float EdgeCross : TEXCOORD0;
};

BoxPsIn BoxVS(uint vid : SV_VertexID)
{
    uint edgeId = vid / 6u;
    uint corner = vid % 6u;
    BoxEdge e = VitrineEdges[edgeId];

    static const float2 q[6] = {
        float2(0, -1), float2(1, -1), float2(1,  1),
        float2(0, -1), float2(1,  1), float2(0,  1)
    };
    float2 uv = q[corner];

    float4 c0 = mul(float4(e.A, 1.0), ViewProj);
    float4 c1 = mul(float4(e.B, 1.0), ViewProj);

    // Screen-space anti-aliased hairline quad (1.15 px half-width -> crisp ~1px medium-gray line)
    float2 p0 = c0.xy / max(1e-4, c0.w);
    float2 p1 = c1.xy / max(1e-4, c1.w);
    float2 pxSize = 2.0 / Resolution;
    float2 dPx = (p1 - p0) / pxSize;
    float dLen = length(dPx);
    float2 tang = (dLen > 1e-3) ? (dPx / dLen) : float2(1, 0);
    float2 perp = float2(-tang.y, tang.x);

    float4 cClip = lerp(c0, c1, uv.x);
    cClip.xy += (perp * uv.y * 1.10 * pxSize) * cClip.w;

    BoxPsIn o;
    o.PosH = cClip;
    o.EdgeCross = uv.y;
    return o;
}

float4 BoxPS(BoxPsIn pin) : SV_Target0
{
    float cov = 1.0 - abs(pin.EdgeCross);
    float alpha = smoothstep(0.0, 0.95, cov) * 0.58;
    // Medium neutral gray in linear HDR (~0.46 sRGB)
    return float4(0.18, 0.185, 0.195, alpha);
}

// ---------- Post-Processing: Volumetric Tyndall Dust Shafts, Subtle Bloom & Filmic Tonemap ----------

Texture3D<float2> TyndallAirTex : register(t0);
Texture3D<float> TyndallSandSdf : register(t1);
Texture2D<float> TyndallMeshDist : register(t2);

float4 TyndallPS(FsOut pin) : SV_Target0
{
    float2 ndc = float2(pin.Uv.x * 2.0 - 1.0, 1.0 - pin.Uv.y * 2.0);
    float4 pNear = mul(float4(ndc, 0.0, 1.0), InvViewProj);
    float4 pFar  = mul(float4(ndc, 1.0, 1.0), InvViewProj);
    float3 ro = pNear.xyz / pNear.w;
    float3 rd = normalize(pFar.xyz / pFar.w - ro);

    float tEnter, tExit;
    if (!RayBoxIntersect(ro, rd, BoxMin, BoxMax, tEnter, tExit))
        return float4(0.0, 0.0, 0.0, 1.0);

    float tMesh = TyndallMeshDist.SampleLevel(LinearClamp, pin.Uv, 0);
    float tMax = min(tExit, tMesh);
    if (tMax <= tEnter + 0.01)
        return float4(0.0, 0.0, 0.0, 1.0);

    const int Steps = 20;
    float ds = (tMax - tEnter) / float(Steps);
    float jitter = frac(52.9829189 * frac(dot(pin.PosH.xy + float(FrameIndex & 7u) * 1.7, float2(0.06711056, 0.00583715))));

    float scatterSum = 0.0;
    [loop] for (int i = 0; i < Steps; i++)
    {
        float t = tEnter + (float(i) + jitter) * ds;
        float3 p = ro + rd * t;
        float3 uv = saturate(UvFromWorld(p));
        if (TyndallSandSdf.SampleLevel(LinearClamp, uv, 0) <= 0.0)
            break;
        scatterSum += TyndallAirTex.SampleLevel(LinearClamp, uv, 0).y * ds;
    }

    bool isSnow = (RenderExtra.y > 0.5);
    float3 L = normalize(KeyLightDir);
    // Forward/oblique Mie scattering phase through suspended dust & snow motes
    float cosTheta = dot(rd, -L);
    float phase = lerp(0.72, 1.48, pow(saturate(cosTheta * 0.5 + 0.5), 2.0));

    float3 mediumTint = isSnow ? float3(0.88, 0.94, 1.04) : float3(1.03, 0.91, 0.74);
    float strength = (isSnow ? 0.065 : 0.054) * (1.0 + 0.25 * KeyColorAndArc.w);
    float3 shaftHdr = KeyColorAndArc.xyz * mediumTint * (scatterSum * phase * strength);
    return float4(shaftHdr, 1.0);
}

Texture2D<float4> SceneTex : register(t0);
Texture2D<float4> BloomTex : register(t1);
Texture2D<float4> TyndallTex : register(t2);

float4 BrightPS(FsOut pin) : SV_Target0
{
    float3 c = SceneTex.Sample(LinearClamp, pin.Uv).rgb;
    float lum = dot(c, float3(0.2126, 0.7152, 0.0722));
    float k = max(0.0, lum - BloomThreshold) / max(1e-4, lum);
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
    float sceneFade = saturate(TransitionParams.z);
    float3 hdr = SceneTex.Sample(LinearClamp, pin.Uv).rgb * sceneFade;
    float3 bloom = BloomTex.Sample(LinearClamp, pin.Uv).rgb * sceneFade;
    float3 tyndall = TyndallTex.Sample(LinearClamp, pin.Uv).rgb * sceneFade;
    float3 col = (hdr + tyndall + bloom * BloomStrength) * Exposure;
    float3 ldr = pow(AcesFilm(col), 1.0 / 2.2) * sceneFade;

    // Subtle 8-bit dither (scaled by sceneFade so fade=0 is exact #000000 black)
    float dither = ((Hash31(float3(pin.PosH.xy, float(FrameIndex & 255u))) - 0.5) / 255.0) * sceneFade;
    return float4(saturate(ldr + dither), 1.0);
}
";
}
