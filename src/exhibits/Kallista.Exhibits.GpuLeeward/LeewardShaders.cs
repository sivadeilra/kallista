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
    float4 WeatherExtra;  // .x = ScourIntensity, .y = BaseWindRef, .zw = prevailing ripple XZ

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

// -------------------- 1. Bake Scene Solid SDF (once per composition) --------------------

Texture3D<float> ObjSdf0 : register(t0);
Texture3D<float> ObjSdf1 : register(t1);
Texture3D<float> ObjSdf2 : register(t2);
Texture3D<float> ObjSdf3 : register(t3);
Texture3D<float> ObjSdf4 : register(t4);
Texture3D<float> ObjSdf5 : register(t5);
RWTexture3D<float> SolidSdfOut : register(u0);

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
    float d = 10.0;
    [loop] for (uint i = 0; i < PlacedCount; i++)
    {
        d = min(d, SampleObjectSdf(i, wp));
    }
    SolidSdfOut[id] = d;
}

// -------------------- 2. 3D Navier-Stokes Wind Solver --------------------

Texture3D<float> SolidSdf : register(t0);
Texture3D<float2> SandVolRead : register(t1);   // .x = fill [0,1], .y = slide activity [0,1]
Texture3D<float4> VelIn : register(t2);         // .xyz = u, .w = |omega|
Texture3D<float> DivIn : register(t3);
Texture3D<float> PresIn : register(t4);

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

// Sample 16 world-space 3D fluid velocity probes (2 for wind-chime + 12 for cloth banner + 2 spare)
StructuredBuffer<float4> ProbePoints : register(t13);
RWStructuredBuffer<float4> ProbeVelocities : register(u6);

[numthreads(16, 1, 1)]
void SampleWindProbesCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 16u) return;
    float3 wp = ProbePoints[id.x].xyz;
    float3 u = VelIn.SampleLevel(LinearClamp, saturate(UvFromWorld(wp)), 0).xyz;
    ProbeVelocities[id.x] = float4(u, 0.0);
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

Texture3D<float> SandSdfRead : register(t5);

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
    float Active; // > 0 active, <= 0 waiting to spawn
    float3 Vel;
    float Seed;
};

RWStructuredBuffer<Grain> Grains : register(u0);
RWTexture3D<uint> DepositGrid : register(u1);
RWTexture3D<uint> ErodeGridRW : register(u5);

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
    Grains[id.x] = g;
}

[numthreads(256, 1, 1)]
void GrainStepCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= GrainCount) return;

    Grain g = Grains[id.x];
    uint rng = HashU(id.x * 1664525u + FrameIndex * 1013904223u + (uint)(Seed * 4096.0));

    if (g.Active <= 0.0)
    {
        // First 20,480 threads (bijectively mapped 1-to-1 onto GX*GZ = 160*128 columns!) handle
        // physical wind scouring / re-entrainment of EXISTING resting sand during high-speed blows!
        if (id.x < 20480u)
        {
            uint col = (id.x * 16777619u + FrameIndex * 49979693u) % 20480u;
            int rx = (int)(col % 160u);
            int rz = (int)(col / 160u);

            if (rx > 1 && rx < GX - 2 && rz > 1 && rz < GZ - 2)
            {
                // Locate topmost exposed resting sand cell in this column (roofs, shoulders, or floor dunes)
                int topY = -1;
                float topFill = 0.0;
                [loop] for (int ry = GY - 2; ry >= 0; ry--)
                {
                    int3 cTest = int3(rx, ry, rz);
                    if (SolidSdf[cTest] > 0.0)
                    {
                        float f = SandVolRead[cTest].x;
                        if (f >= GrainQuantum * 0.95)
                        {
                            topY = ry;
                            topFill = f;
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

                    // Exposed elevated caps & windward crests scour readily when a high-speed gust hits
                    float scourBoost = WeatherExtra.x;
                    float elevBias = (topY >= 3) ? 0.28 : 0.0;
                    float thresh = lerp(1.90, 1.15, saturate(scourBoost * 0.90)) - elevBias;

                    float scourProb = saturate((spdLocal - thresh) * 0.65) * saturate(0.22 + scourBoost * 0.90);
                    if (Hash01(rng + 53u) < scourProb)
                    {
                        InterlockedAdd(ErodeGridRW[int3(rx, topY, rz)], 1u);

                        float3 cellBase = BoxMin + float3(float(rx) + 0.5, float(topY) + topFill + 0.22, float(rz) + 0.5) * VoxelSize;
                        float3 jitter = float3(Hash01(rng + 61u) - 0.5, 0.0, Hash01(rng + 67u) - 0.5) * VoxelSize;
                        float lift = lerp(0.38, 1.25, Hash01(rng + 73u)) * saturate(spdLocal * 0.40);
                        float3 scatter = (float3(Hash01(rng + 79u), 0.5, Hash01(rng + 83u)) - 0.5) * (0.48 * saturate(Turbulence));

                        g.Pos = cellBase + jitter;
                        g.Vel = uLocal * lerp(0.50, 0.92, Hash01(rng + 89u)) + float3(0.0, lift, 0.0) + scatter;
                        g.Active = 1.6; // marks scoured grain
                        Grains[id.x] = g;
                        return;
                    }
                }
            }
            Grains[id.x] = g;
            return;
        }

        // Remaining 110,592 threads spawn EXTERNAL windborne sand in heterogeneous billowing plumes
        // (SandRate becomes 0 during DryGale blows, ~0.04 during LaminarCalm, and bursts in SandSquall!)
        float rH = Hash01(rng + 5u);
        float y0 = (rH < 0.55)
            ? lerp(0.015, 0.52, pow(rH / 0.55, 1.25))
            : lerp(0.48, 1.18, (rH - 0.55) / 0.45);
        float3 p0 = SampleUpwindEntryPoint(rng + 13u, y0, 0.90);

        // Evaluate heterogeneous external plume concentration at entry point p0
        float zCross = p0.z * WindDir.x - (p0.x - BoxMin.x) * WindDir.z;
        float dy0 = (p0.y - SandPlume0.x) * SandPlume0.z;
        float dz0 = (zCross - SandPlume0.y) * SandPlume0.w;
        float dy1 = (p0.y - SandPlume1.x) * SandPlume1.z;
        float dz1 = (zCross - SandPlume1.y) * SandPlume1.w;

        float billow = Noise3(p0 * 3.4 - WindDir * (Time * 1.9) + Seed);
        float plumeMask = max(exp(-(dy0 * dy0 + dz0 * dz0)), exp(-(dy1 * dy1 + dz1 * dz1)) * 0.85);
        // Mix localized streamers (84%) with subtle ambient drift (16%)
        float spatialSand = (0.16 + 1.85 * plumeMask) * (0.42 + 1.18 * billow);

        float spawnProb = SandRate * spatialSand * saturate(WindSpeed / 1.5) * 0.030;
        if (Hash01(rng) < spawnProb)
        {
            float3 u0 = InflowVelocity(p0);
            g.Pos = p0;
            g.Vel = u0 * lerp(0.84, 1.05, Hash01(rng + 41u));
            g.Active = 1.0;
        }
        Grains[id.x] = g;
        return;
    }

    // Substepped aerodynamic integration (gravity + linear/quadratic Bagnold drag)
    float subDt = Dt * 0.5;
    [unroll] for (int sub = 0; sub < 2; sub++)
    {
        float3 uv = saturate(UvFromWorld(g.Pos));
        float3 uWind = VelIn.SampleLevel(LinearClamp, uv, 0).xyz;

        // Fine suspended grains stay aloft in free-stream wind and rain out when wind slows in wakes!
        float dragCoeff = lerp(2.8, 5.6, g.Seed);
        float grav = lerp(2.25, 1.05, g.Seed);

        float3 rel = uWind - g.Vel;
        float relSpd = length(rel);
        float3 drag = dragCoeff * (1.0 + 0.36 * relSpd) * rel;

        // Subtle turbulent micro-flutter
        float3 flutter = (float3(
            Hash01(rng + (uint)sub * 31u + 3u),
            Hash01(rng + (uint)sub * 31u + 7u),
            Hash01(rng + (uint)sub * 31u + 13u)) - 0.5) * (0.45 * saturate(length(uWind) * 0.4));

        g.Vel += subDt * (float3(0.0, -grav, 0.0) + drag + flutter);
        g.Pos += subDt * g.Vel;

        // Exit open downwind / side / ceiling boundaries cleanly into void
        if (g.Pos.x > BoxMax.x || g.Pos.x < BoxMin.x - 0.08 ||
            abs(g.Pos.z) > BoxMax.z || g.Pos.y > BoxMax.y + 0.08)
        {
            g.Active = 0.0;
            break;
        }

        // Collide with floor, sculptures, Platonic solids, and growing sand drifts
        float dSurf;
        float3 nSurf = SampleTotalSdfGrad(g.Pos, SolidSdf, SandSdfRead, dSurf);

        if (dSurf <= 0.0028)
        {
            g.Pos += nSurf * (0.0032 - dSurf);

            float vn = dot(g.Vel, nSurf);
            float3 vTang = g.Vel - vn * nSurf;
            float impactSpd = length(g.Vel);

            float3 uShear = VelIn.SampleLevel(LinearClamp, saturate(UvFromWorld(g.Pos + nSurf * (VoxelSize * 1.6))), 0).xyz;
            // Use ABSOLUTE physical air speed (m/s), NOT normalized ratio, so LaminarCalm settles grains
            // gently while high-speed DryGale blasts keep grains saltating until they reach deep leeward shelter!
            float shearSpd = length(uShear);
            float solidNear = SolidSdf.SampleLevel(LinearClamp, saturate(UvFromWorld(g.Pos)), 0);
            float sandNear  = SandSdfRead.SampleLevel(LinearClamp, saturate(UvFromWorld(g.Pos)), 0);

            bool onSculpture = (solidNear <= 0.032);
            bool onExistingDrift = (sandNear <= 0.012);

            float trapChance = 0.0;
            if (onSculpture)
            {
                if (nSurf.y > 0.75)
                {
                    trapChance = saturate((1.90 - shearSpd) * 0.65) * saturate((nSurf.y - 0.72) * 3.8);
                }
            }
            else
            {
                bool nearObstacleApron = (solidNear < 0.14) && (shearSpd < 1.55);
                bool inLeewardWake = (shearSpd < 1.34) && (solidNear < 0.92 || onExistingDrift);
                bool onDuneSlipFace = onExistingDrift && (shearSpd < 1.44);

                if ((nearObstacleApron || inLeewardWake || onDuneSlipFace) && nSurf.y > 0.52)
                {
                    trapChance = saturate((1.58 - shearSpd) * 1.15) * saturate(1.55 - impactSpd * 0.38);
                }
            }

            if (trapChance > 0.0 && Hash01(rng + 99u + (uint)sub) < trapChance)
            {
                int3 cell = int3(floor((g.Pos - BoxMin) / VoxelSize));
                if (SolidSdf[clamp(cell, int3(0,0,0), int3(GX-1, GY-1, GZ-1))] <= 0.0)
                {
                    cell = int3(floor((g.Pos + nSurf * (VoxelSize * 0.85) - BoxMin) / VoxelSize));
                }
                if (InGrid(cell) && SolidSdf[cell] > -VoxelSize * 0.20)
                {
                    InterlockedAdd(DepositGrid[cell], 1u);
                    g.Active = 0.0;
                    break;
                }
            }

            // Otherwise SALTATE! On steep statue walls, absorb energy so sand trickles down into crevices/laps/aprons;
            // on flat exposed floor, hop briskly downwind!
            if (vn < 0.0)
            {
                float3 randDir = normalize(float3(
                    Hash01(rng + 101u) - 0.5,
                    Hash01(rng + 103u) * 0.85 + 0.15,
                    Hash01(rng + 107u) - 0.5));
                if (dot(randDir, nSurf) < 0.0) randDir = -randDir;

                float restitution = onSculpture ? 0.14 : 0.34;
                float friction = onSculpture ? 0.38 : 0.78;
                g.Vel = vTang * friction - vn * restitution * lerp(nSurf, randDir, 0.30);
            }
        }
    }

    Grains[id.x] = g;
}

// -------------------- 5. Volumetric Resting Sand, Overhang Packing & Hysteretic Avalanches --------------------

RWTexture3D<float2> SandVolWrite : register(u0); // .x = fill [0,1], .y = slideActivity [0,1]
RWTexture3D<uint> DepositGridRW : register(u1);
RWTexture3D<float4> FluxCard : register(u2);     // +X, -X, +Z, -Z outgoing mass from cell
RWTexture3D<float4> FluxDiag : register(u3);     // +X+Z, -X+Z, +X-Z, -X-Z outgoing mass
RWTexture3D<float> SandSdfWrite : register(u4);

[numthreads(8, 8, 8)]
void SandClearCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)GX || id.y >= (uint)GY || id.z >= (uint)GZ) return;
    SandVolWrite[id] = float2(0.0, 0.0);
    DepositGridRW[id] = 0u;
    ErodeGridRW[id] = 0u;
    SandSdfWrite[id] = 10.0;
}

// Column pass 1: integrate atomic deposits & scoured ejections, and pack vertically onto floor & 3D overhangs!
[numthreads(16, 1, 16)]
void SandColumnPackCS(uint3 id : SV_DispatchThreadID)
{
    int x = (int)id.x;
    int z = (int)id.z;
    if (x >= GX || z >= GZ) return;

    // Drain open downwind & side border rim so excess sand exits cleanly at the wireframe border
    if (x >= GX - 1 || z == 0 || z >= GZ - 1)
    {
        for (int y = 0; y < GY; y++)
        {
            int3 c = int3(x, y, z);
            DepositGridRW[c] = 0u;
            ErodeGridRW[c] = 0u;
            SandVolWrite[c] = float2(0.0, 0.0);
        }
        return;
    }

    float colFill[GY];
    float colSlide[GY];
    bool colSolid[GY];

    [loop] for (int y = 0; y < GY; y++)
    {
        int3 c = int3(x, y, z);
        uint dep = 0u;
        uint ero = 0u;
        InterlockedExchange(DepositGridRW[c], 0u, dep);
        InterlockedExchange(ErodeGridRW[c], 0u, ero);

        float2 prev = SandVolRead[c];
        bool solid = (SolidSdf[c] <= 0.0);
        colSolid[y] = solid;

        if (solid)
        {
            colFill[y] = 0.0;
            colSlide[y] = 0.0;
        }
        else
        {
            float net = (float(dep) - float(ero)) * GrainQuantum;
            colFill[y] = max(0.0, prev.x + net);
            float eroAct = (ero > 0u) ? 0.55 : 0.0;
            colSlide[y] = max(eroAct, prev.y * 0.90);
        }
    }

    // Settle unsupported sand downward within each air interval between solid overhangs!
    // Sweep bottom-to-top per contiguous non-solid segment [segStart .. segEnd]
    int ys = 0;
    while (ys < GY)
    {
        if (colSolid[ys]) { ys++; continue; }

        int segStart = ys;
        float totalMass = 0.0;
        float maxSlide = 0.0;
        while (ys < GY && !colSolid[ys])
        {
            //Wait: only compact contiguous resting pile + sand within 2 cells above it so high falling avalanche drops step down fast (4 cells/frame) rather than teleporting through huge arches instantaneously!
            ys++;
        }
        int segEnd = ys - 1;

        // Fast bounded gravity fall (up to 4 cells per step) + bottom-up compaction of resting stack
        for (int pIter = 0; pIter < 3; pIter++)
        {
            for (int k = segStart; k < segEnd; k++)
            {
                if (colFill[k] < 1.0 && colFill[k + 1] > 0.0)
                {
                    float room = 1.0 - colFill[k];
                    float move = min(room, colFill[k + 1]);
                    colFill[k] += move;
                    colFill[k + 1] -= move;
                    if (move > 0.01)
                        colSlide[k] = max(colSlide[k], max(colSlide[k + 1], 0.45));
                }
            }
        }

        // Excess mass exceeding segment ceiling spills excess cleanly
        for (int k = segStart; k <= segEnd; k++)
        {
            if (colFill[k] > 1.0 && k + 1 <= segEnd)
            {
                colFill[k + 1] += (colFill[k] - 1.0);
                colFill[k] = 1.0;
            }
            else
            {
                colFill[k] = saturate(colFill[k]);
            }
        }
    }

    [loop] for (int yw = 0; yw < GY; yw++)
    {
        SandVolWrite[int3(x, yw, z)] = float2(colFill[yw], colSlide[yw]);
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
    float2 sv = SandVolRead[c];
    if (sv.x <= 0.002) return;

    // Only top surface cells of a sand pile (air or empty above, or solid ceiling opening laterally) slump outward!
    if (c.y + 1 < GY && SolidSdf[c + int3(0,1,0)] > 0.0 && SandVolRead[c + int3(0,1,0)].x > 0.02)
        return;

    float hSelf = float(c.y) + sv.x;
    bool isSliding = (sv.y > 0.10);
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
        if (nStone.y > 0.74)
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
                ? SandVolRead[int3(nx, max(0, min(GY - 1, (int)floor(hNbr))), nz)].y : 0.0;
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

// Pass 3: Strictly mass-conserving gather of lateral avalanche fluxes
[numthreads(8, 8, 8)]
void SandApplyFluxCS(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)GX || id.y >= (uint)GY || id.z >= (uint)GZ) return;
    int3 c = int3(id);
    if (SolidSdf[c] <= 0.0)
    {
        SandVolWrite[c] = float2(0.0, 0.0);
        return;
    }

    float2 sv = SandVolRead[c];
    float4 outC = FluxCardIn[c];
    float4 outD = FluxDiagIn[c];
    float totalOut = dot(outC, 1.0) + dot(outD, 1.0);

    // Incoming from 8 horizontal neighbors at the same elevation band y
    // (SandColumnPackCS immediately drops incoming overhang flux down to the supporting ledge!)
    float totalIn = 0.0;
    if (c.x > 0)              totalIn += FluxCardIn[c + int3(-1, 0, 0)].x; // neighbor's +X
    if (c.x + 1 < GX)         totalIn += FluxCardIn[c + int3( 1, 0, 0)].y; // neighbor's -X
    if (c.z > 0)              totalIn += FluxCardIn[c + int3( 0, 0,-1)].z; // neighbor's +Z
    if (c.z + 1 < GZ)         totalIn += FluxCardIn[c + int3( 0, 0, 1)].w; // neighbor's -Z

    if (c.x > 0 && c.z > 0)           totalIn += FluxDiagIn[c + int3(-1, 0,-1)].x; // +X+Z
    if (c.x + 1 < GX && c.z > 0)      totalIn += FluxDiagIn[c + int3( 1, 0,-1)].y; // -X+Z
    if (c.x > 0 && c.z + 1 < GZ)      totalIn += FluxDiagIn[c + int3(-1, 0, 1)].z; // +X-Z
    if (c.x + 1 < GX && c.z + 1 < GZ) totalIn += FluxDiagIn[c + int3( 1, 0, 1)].w; // -X-Z

    float newFill = max(0.0, sv.x - totalOut + totalIn);
    float fluxMag = totalOut + totalIn;
    float newSlide = (fluxMag > 0.004) ? saturate(sv.y + fluxMag * 8.0 + 0.35) : (sv.y * 0.85);

    SandVolWrite[c] = float2(newFill, newSlide);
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

// -------------------- 6. 3D Rendering: Sculptures, Sand Raymarcher, Particles, Contours & Vitrine --------------------

void GetPaletteColors(uint pal, out float3 marbleCol, out float3 basaltCol, out float3 travCol, out float3 sandBright, out float3 sandShadow)
{
    if (pal == 1) // Ochre & Slate
    {
        marbleCol  = float3(0.46, 0.48, 0.52);
        basaltCol  = float3(0.10, 0.11, 0.14);
        travCol    = float3(0.38, 0.39, 0.42);
        sandBright = float3(0.88, 0.56, 0.28);
        sandShadow = float3(0.24, 0.13, 0.06);
    }
    else if (pal == 2) // Volcanic Basalt (black volcanic sand against pale Carrara marble!)
    {
        marbleCol  = float3(0.74, 0.74, 0.73);
        basaltCol  = float3(0.44, 0.46, 0.50);
        travCol    = float3(0.60, 0.59, 0.57);
        sandBright = float3(0.16, 0.155, 0.15);
        sandShadow = float3(0.03, 0.03, 0.035);
    }
    else if (pal == 3) // Bone & Ash
    {
        marbleCol  = float3(0.38, 0.38, 0.37);
        basaltCol  = float3(0.10, 0.10, 0.11);
        travCol    = float3(0.30, 0.30, 0.29);
        sandBright = float3(0.82, 0.78, 0.70);
        sandShadow = float3(0.20, 0.19, 0.17);
    }
    else // 0: Silica & Marble (cool museum marble + dark basalt solids + warm golden desert quartz)
    {
        marbleCol  = float3(0.52, 0.54, 0.58);
        basaltCol  = float3(0.12, 0.13, 0.16);
        travCol    = float3(0.44, 0.45, 0.48);
        sandBright = float3(0.90, 0.70, 0.42);
        sandShadow = float3(0.26, 0.17, 0.09);
    }
}

float SoftSceneShadow(float3 worldPos, float3 lightDir, Texture3D<float> solidTex, Texture3D<float> sandTex)
{
    float res = 1.0;
    float t = 0.028;
    [unroll] for (int i = 0; i < 16; i++)
    {
        float3 p = worldPos + lightDir * t;
        if (any(p < BoxMin - 0.05) || any(p > BoxMax + 0.05)) break;
        float3 uv = saturate(UvFromWorld(p));
        float d = min(solidTex.SampleLevel(LinearClamp, uv, 0), sandTex.SampleLevel(LinearClamp, uv, 0));
        if (d < 0.001) return 0.08;
        res = min(res, 7.5 * d / t);
        t += clamp(d, 0.022, 0.11);
    }
    return clamp(res, 0.08, 1.0);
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

struct MeshPsOut
{
    float4 Color : SV_Target0;
    float RayDist : SV_Target1;
};

MeshPsOut MeshPS(MeshPsIn pin)
{
    float3 N = normalize(pin.WorldNormal);
    float3 V = normalize(CameraPos - pin.WorldPos);
    float3 L = normalize(KeyLightDir);

    float3 marbleCol, basaltCol, travCol, sandBright, sandShadow;
    GetPaletteColors(Palette, marbleCol, basaltCol, travCol, sandBright, sandShadow);

    float shadow = SoftSceneShadow(pin.WorldPos + N * 0.012, L, SolidSdf, SandSdfRead);
    float ndl = saturate(dot(N, L));
    float3 H = normalize(L + V);
    float3 rimDir = normalize(float3(-L.x, 0.35, -L.z));
    float rim = pow(1.0 - saturate(dot(N, V)), 3.2) * saturate(dot(N, rimDir) * 0.6 + 0.4);
    float3 keyCol = float3(1.04, 0.99, 0.93);
    float3 fillCol = float3(0.14, 0.16, 0.20);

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

    // Check nearby sand SDF & upward concavity for delicate silica micro-dusting in crevices!
    float3 uv = saturate(UvFromWorld(pin.WorldPos + N * 0.008));
    float dSand = SandSdfRead.SampleLevel(LinearClamp, uv, 0);
    float2 sandCell = SandVolRead.SampleLevel(LinearClamp, uv, 0);
    float2 sandBelow = SandVolRead.SampleLevel(LinearClamp, saturate(UvFromWorld(pin.WorldPos)), 0);
    float hasRealSand = saturate(max(sandCell.x, sandBelow.x) * 8.0);

    float upward = saturate((N.y - 0.18) * 1.6);
    float cavity = saturate((pin.AoCurv.y - 0.46) * 2.4 + (1.0 - pin.AoCurv.x) * 0.45);
    float nearDrift = smoothstep(0.022, -0.004, dSand) * hasRealSand;
    float creviceDust = saturate(nearDrift * 0.82 + upward * cavity * saturate(sandCell.x * 4.5) * 0.72);

    float3 albedo = lerp(baseAlbedo, sandBright * 0.92, creviceDust);
    float ao = lerp(0.25, 1.0, pin.AoCurv.x);

    // Subtle marble subsurface wrap vs crisp basalt specular
    float wrap = saturate((dot(N, L) + 0.25) / 1.25);
    float specPow = (matKind > 0.5 && matKind < 1.5) ? 42.0 : 22.0;
    float specAmt = (matKind > 0.5 && matKind < 1.5) ? 0.14 : 0.06;
    float spec = pow(saturate(dot(N, H)), specPow) * specAmt * shadow * (1.0 - creviceDust);

    float3 col = albedo * (keyCol * (ndl * 0.78 + wrap * 0.16) * shadow + fillCol * ao)
               + float3(0.22, 0.25, 0.30) * rim * ao * 0.38
               + spec;

    // Optional Reading == 1: Aerodynamic Surface Shear diagnostic tint
    if (Reading == 1)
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

    // Aeolian wind-ripple micro-relief aligned with prevailing wind + fine quartz grain normal perturbation
    float3 rippleAxis = normalize(float3(WeatherExtra.z, 0.0, WeatherExtra.w) + float3(1e-5, 0.0, 0.0));
    float rippleCoord = dot(hitPos, rippleAxis) * 62.0 + Noise3(hitPos * 9.0) * 2.4;
    float rippleSlope = cos(rippleCoord) * 0.055 * saturate(N.y * 1.2);
    float3 grainBump = float3(
        Noise3(hitPos * 260.0) - 0.5,
        Noise3(hitPos * 260.0 + 17.3) - 0.5,
        Noise3(hitPos * 260.0 + 41.7) - 0.5) * 0.11;
    N = normalize(N + rippleAxis * rippleSlope + grainBump);

    float3 V = -rd;
    float3 L = normalize(KeyLightDir);

    float3 marbleCol, basaltCol, travCol, sandBright, sandShadow;
    GetPaletteColors(Palette, marbleCol, basaltCol, travCol, sandBright, sandShadow);

    // Check active avalanche shimmer
    float2 sv = SandVolRead.SampleLevel(LinearClamp, saturate(UvFromWorld(hitPos)), 0);
    float slideGlow = saturate(sv.y);

    float shadow = SoftSceneShadow(hitPos + N * 0.015, L, SolidSdf, SandSdfRead);
    float ndl = saturate(dot(N, L));

    // Oren-Nayar-inspired rough granular diffuse + crisp windward/leeward slope contrast + quartz micro-glints
    float wrap = saturate((dot(N, L) + 0.10) / 1.10);
    float3 albedo = lerp(sandShadow, sandBright, saturate(0.16 + 0.84 * wrap));
    albedo *= (0.94 + 0.11 * Noise3(hitPos * 190.0));
    albedo = lerp(albedo, sandBright * 1.12, slideGlow * 0.25);

    // Tiny individual crystal glints when catching key light
    float glintHash = Hash31(floor(hitPos * 380.0));
    float3 H = normalize(L + V);
    float glint = smoothstep(0.986, 0.999, glintHash) * pow(saturate(dot(N, H)), 16.0) * shadow * 0.65;

    // Subtle ambient occlusion where sand tucks against stone models
    float dSolidNear = SolidSdf.SampleLevel(LinearClamp, saturate(UvFromWorld(hitPos + N * 0.02)), 0);
    float contactAo = lerp(0.45, 1.0, saturate(dSolidNear / 0.10));

    float3 col = albedo * (float3(1.08, 0.98, 0.88) * ndl * 0.92 * shadow + float3(0.18, 0.19, 0.22) * contactAo)
               + glint * float3(1.0, 0.95, 0.84);

    if (Reading == 2) // Avalanche & Repose reading: highlight active slip-faces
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

StructuredBuffer<Grain> GrainsSRV : register(t9);

struct GrainPsIn
{
    float4 PosH : SV_Position;
    float2 QuadUv : TEXCOORD0;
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
        o.QuadUv = 0.0;
        o.Color = 0.0;
        return o;
    }

    static const float2 quad[6] = {
        float2(-1, -1), float2( 1, -1), float2( 1,  1),
        float2(-1, -1), float2( 1,  1), float2(-1,  1)
    };
    float2 q = quad[corner];

    // Project grain center and velocity-stretched tip for crisp motion-blurred grain streaks
    float4 cClip = mul(float4(g.Pos, 1.0), ViewProj);
    float4 tipClip = mul(float4(g.Pos + g.Vel * 0.0085, 1.0), ViewProj);

    float2 cNdc = cClip.xy / max(1e-4, cClip.w);
    float2 tNdc = tipClip.xy / max(1e-4, tipClip.w);
    float2 pxSize = 2.0 / Resolution;

    float2 deltaPx = (tNdc - cNdc) / pxSize;
    float lenPx = length(deltaPx);
    float2 dirPx = (lenPx > 0.25) ? (deltaPx / lenPx) : float2(1.0, 0.0);
    float2 perpPx = float2(-dirPx.y, dirPx.x);

    float halfLen = clamp(lenPx * 0.34 + 0.68, 0.68, 3.1);
    float halfWid = 0.64;

    float2 offsetNdc = (dirPx * (q.x * halfLen) + perpPx * (q.y * halfWid)) * pxSize;

    float3 marbleCol, basaltCol, travCol, sandBright, sandShadow;
    GetPaletteColors(Palette, marbleCol, basaltCol, travCol, sandBright, sandShadow);

    // Fast 2-tap shadow probe (avoids 32-tap raymarch per vertex!)
    float3 L = normalize(KeyLightDir);
    float dL1 = SolidSdf.SampleLevel(LinearClamp, saturate(UvFromWorld(g.Pos + L * 0.12)), 0);
    float dL2 = SolidSdf.SampleLevel(LinearClamp, saturate(UvFromWorld(g.Pos + L * 0.32)), 0);
    float shadow = saturate(min(dL1 * 18.0, dL2 * 9.0) * 0.8 + 0.2);

    float3 grainCol = sandBright * lerp(0.32, 1.08, shadow) * lerp(0.85, 1.15, g.Seed);
    float baseAlpha = (g.Active > 1.2) ? lerp(0.09, 0.24, g.Seed) : lerp(0.05, 0.14, g.Seed);
    float alpha = baseAlpha;

    o.PosH = float4(cClip.xy + offsetNdc * cClip.w, cClip.z, cClip.w);
    o.QuadUv = q;
    o.Color = float4(grainCol, alpha);
    return o;
}

float4 GrainPS(GrainPsIn pin) : SV_Target0
{
    float r2 = dot(pin.QuadUv, pin.QuadUv);
    if (r2 > 1.0) discard;
    float falloff = (1.0 - r2) * (1.0 - r2);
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

// ---------- Post-Processing: Subtle Bloom & Filmic Tonemap ----------

Texture2D<float4> SceneTex : register(t0);
Texture2D<float4> BloomTex : register(t1);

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
    float3 hdr = SceneTex.Sample(LinearClamp, pin.Uv).rgb;
    float3 bloom = BloomTex.Sample(LinearClamp, pin.Uv).rgb;
    float3 col = (hdr + bloom * BloomStrength) * Exposure;
    float3 ldr = pow(AcesFilm(col), 1.0 / 2.2);

    // Subtle 8-bit dither so black space stays completely band-free
    float dither = (Hash31(float3(pin.PosH.xy, float(FrameIndex & 255u))) - 0.5) / 255.0;
    return float4(saturate(ldr + dither), 1.0);
}
";
}
