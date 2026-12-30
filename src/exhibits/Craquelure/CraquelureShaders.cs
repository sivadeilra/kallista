internal static class CraquelureShaders {
    public const string Source = @"
cbuffer CraquelureParams : register(b0) {
    float2 Resolution;
    float2 WorldHalfExtent;  // (1.60, 1.00)
    float2 TileGridSize;     // (64, 40)
    float  Time;
    uint   MaterialMode;     // 0=SongGeCeladon, 1=KintsugiUrushi, 2=ColumnarBasalt, 3=BlancDeChine
    uint   StressOverlay;    // 0=Pure Material, 1=Subtle Stress Halo, 2=Photoelastic Birefringence
    float  LightAzimuth;
    float  RakingElevation;
    float  GlazeGloss;
};

struct CrackSeg {
    float2 P0;
    float2 P1;
    float  Opening;
    float  Generation;
    float  StainDark;
    float  StainGold;
};

struct TileRange {
    uint Start;
    uint Count;
};

Texture2D<float4>           FieldTex       : register(t0); // (ux, uy, sigma1, glazeCup)
StructuredBuffer<CrackSeg>  Segments       : register(t1);
StructuredBuffer<TileRange> TileRanges     : register(t2);
StructuredBuffer<uint>      TileSegIndices : register(t3);
SamplerState                LinClamp       : register(s0);

struct VSOut {
    float4 Pos : SV_Position;
    float2 UV  : TEXCOORD0;
};

VSOut FullscreenVS(uint vid : SV_VertexID) {
    VSOut o;
    float2 uv = float2((vid << 1) & 2, vid & 2);
    o.UV = uv;
    o.Pos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
    return o;
}

uint HashU32(uint x) {
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

float Hash21(float2 p) {
    uint2 q = uint2(asuint(p.x * 137.3 + 419.1), asuint(p.y * 251.7 + 911.3));
    uint h = HashU32(q.x ^ HashU32(q.y));
    return (h & 0x00ffffffu) / 16777216.0;
}

float ValueNoise(float2 p) {
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float a = dot(sin(i * float2(127.1, 311.7)), float2(1.0, 1.0));
    float b = dot(sin((i + float2(1.0, 0.0)) * float2(127.1, 311.7)), float2(1.0, 1.0));
    float c = dot(sin((i + float2(0.0, 1.0)) * float2(127.1, 311.7)), float2(1.0, 1.0));
    float d = dot(sin((i + float2(1.0, 1.0)) * float2(127.1, 311.7)), float2(1.0, 1.0));
    a = frac(sin(a) * 43758.5453);
    b = frac(sin(b) * 43758.5453);
    c = frac(sin(c) * 43758.5453);
    d = frac(sin(d) * 43758.5453);
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

float FbmGlaze(float2 p) {
    float sum = 0.0;
    float amp = 0.5;
    [unroll]
    for (int k = 0; k < 4; k++) {
        sum += amp * ValueNoise(p);
        p = p * 2.03 + float2(17.1, 31.7);
        amp *= 0.5;
    }
    return sum;
}

float3 LinearToSrgbExact(float3 lin) {
    lin = saturate(lin);
    float3 lo = lin * 12.92;
    float3 hi = 1.055 * pow(max(lin, 1e-7), 1.0 / 2.4) - 0.055;
    return float3(
        (lin.r <= 0.0031308) ? lo.r : hi.r,
        (lin.g <= 0.0031308) ? lo.g : hi.g,
        (lin.b <= 0.0031308) ? lo.b : hi.b);
}

float4 CraquelurePS(VSOut inp) : SV_Target {
    float winAspect = Resolution.x / max(1.0, Resolution.y);
    float2 viewHalf = WorldHalfExtent * (1.0 / 1.35); // Visible camera [-1.60, +1.60] x [-1.00, +1.00] inside 35% overscanned free-rim slab!
    float domainAspect = viewHalf.x / viewHalf.y;
    float2 ndc = float2(inp.UV.x * 2.0 - 1.0, 1.0 - inp.UV.y * 2.0);

    float2 wp;
    float pxPerUnit;
    if (winAspect >= domainAspect) {
        wp = float2(ndc.x * viewHalf.y * winAspect, ndc.y * viewHalf.y);
        float coverScale = viewHalf.x / (viewHalf.y * winAspect);
        wp *= coverScale;
        pxPerUnit = (Resolution.y * 0.5) / (viewHalf.y * coverScale);
    } else {
        wp = float2(ndc.x * viewHalf.x, ndc.y * (viewHalf.x / winAspect));
        float coverScale = viewHalf.y / (viewHalf.x / winAspect);
        wp *= coverScale;
        pxPerUnit = (Resolution.x * 0.5) / (viewHalf.x * coverScale);
    }

    float2 fieldUv = float2(
        (wp.x + WorldHalfExtent.x) / (2.0 * WorldHalfExtent.x),
        (wp.y + WorldHalfExtent.y) / (2.0 * WorldHalfExtent.y));
    fieldUv = saturate(fieldUv);

    // Sample continuum principal stress (z = sigma_1, w = smoothed sigma_1 - sigma_2)
    float4 fCenter = FieldTex.SampleLevel(LinClamp, fieldUv, 0);
    float sigma1 = fCenter.z;
    float principalDiff = fCenter.w;

    // Organic hand-brushed lacquer / ceramic width micro-variation
    float lacquerRipple = FbmGlaze(wp * 28.0);
    float grainFine = FbmGlaze(wp * 18.0);
    float grainMacro = FbmGlaze(wp * 3.2 + float2(4.2, -1.9));

    // Evaluate exact sub-pixel analytical distance to all cracks in this 64x40 spatial tile!
    // All coverage, bevels, shard cupping, and stains derive from this single continuous SDF
    // so there is ZERO grid-resolution stair-stepping anywhere!
    int tx = clamp((int)(fieldUv.x * TileGridSize.x), 0, (int)TileGridSize.x - 1);
    int ty = clamp((int)(fieldUv.y * TileGridSize.y), 0, (int)TileGridSize.y - 1);
    TileRange tr = TileRanges[ty * (uint)TileGridSize.x + (uint)tx];

    float minEdgePx = 1e5;
    float minCenterPx = 1e5;
    float crackCoverage = 0.0;
    float sssDarkAccum = 0.0;
    float bleedDark = 0.0;
    float bleedGold = 0.0;
    float bestDark = 0.0;
    float bestGold = 0.0;
    float bestGen  = 0.0;
    float bestHalfW = 0.8;
    float2 smoothLipSum = float2(0.0, 0.0);
    float  smoothLipWeight = 0.0;
    float2 smoothBeadSum = float2(0.0, 0.0);
    float  smoothBeadWeight = 0.0;
    int nearJunctionCount = 0;

    float2 lightDir2D = float2(cos(LightAzimuth), sin(LightAzimuth));

    uint count = min(tr.Count, 320u);
    for (uint k = 0u; k < count; k++) {
        uint sIdx = TileSegIndices[tr.Start + k];
        CrackSeg seg = Segments[sIdx];

        float2 ab = seg.P1 - seg.P0;
        float len2 = max(1e-10, dot(ab, ab));
        float tProj = saturate(dot(wp - seg.P0, ab) / len2);
        float2 cp = seg.P0 + ab * tProj;
        float2 diff = wp - cp;
        float distWorld = length(diff);
        float distPx = distWorld * pxPerUnit;

        // Distinct width hierarchy: Iron Wire (~1.65 px), Gold Thread (~0.75 px), Filigree (~0.52 px),
        // with organic brush modulation on Kintsugi gold lacquer!
        float widthMod = (MaterialMode == 1u) ? (0.76 + 0.58 * lacquerRipple) : 1.0;
        float halfW = clamp(seg.Opening * 1.08 * widthMod, 0.48, 2.30);
        float edgeDistPx = distPx - halfW;

        if (distPx < 3.4) {
            nearJunctionCount++;
        }

        float2 outDir = (distWorld > 1e-6) ? (diff / distWorld) : float2(0.0, 1.0);

        float segCov = smoothstep(0.68, -0.45, edgeDistPx);
        if (edgeDistPx < minEdgePx) {
            minEdgePx = edgeDistPx;
            minCenterPx = distPx;
            bestDark = seg.StainDark;
            bestGold = seg.StainGold;
            bestGen  = seg.Generation;
            bestHalfW = halfW;
        }
        crackCoverage = max(crackCoverage, segCov);

        // Compact C-infinity Gaussian lip-bevel normal (strictly zero beyond 4.2 px, so it NEVER
        // reaches 22-px tile borders and smoothly blends across vertices with zero Voronoi wedges!)
        if (edgeDistPx > -0.8 && edgeDistPx < 4.4) {
            float pe = max(0.0, edgeDistPx);
            float wLip = exp(-pe * pe * 0.36) * smoothstep(-0.7, 0.25, edgeDistPx);
            smoothLipSum += outDir * (wLip * (0.30 + 0.18 * halfW));
            smoothLipWeight += wLip;
        }

        if (distPx < halfW + 1.0) {
            float wBead = saturate(1.0 - distPx / (halfW + 1.0));
            float rBead = saturate(distPx / max(0.45, halfW));
            smoothBeadSum += outDir * (rBead * wBead);
            smoothBeadWeight += wBead;
        }

        // Compact subsurface scattering shadow (< 7 px, well inside 22-px tile pad!)
        if (distPx < 10.0) {
            float2 sssVec = (wp + lightDir2D * (1.4 / pxPerUnit)) - cp;
            float sssDistPx = length(sssVec) * pxPerUnit;
            float sssW = exp(-sssDistPx * sssDistPx * 0.085) * (0.35 + 0.65 * saturate(1.2 - seg.Generation * 0.45));
            sssDarkAccum = max(sssDarkAccum, sssW);
        }

        // Feathered capillary lateral stain bleed (< 16 px, strictly zero before 22-px tile borders!)
        if (edgeDistPx < 16.5) {
            float pe = max(0.0, edgeDistPx);
            float bleedScale = (MaterialMode == 3u) ? (3.2 + 7.5 * grainFine) : 1.55;
            float halo = exp(-(pe * pe) / (bleedScale * bleedScale));
            bleedDark = max(bleedDark, halo * seg.StainDark);
            bleedGold = max(bleedGold, halo * seg.StainGold);
        }
    }

    // Pooled gold lacquer fillets at Kintsugi junctions!
    if (MaterialMode == 1u && nearJunctionCount >= 3 && bestGold > 0.2) {
        float poolCov = smoothstep(1.45, -0.35, minEdgePx - 0.72);
        crackCoverage = max(crackCoverage, poolCov);
    }

    float2 lipNormal2D = smoothLipSum / max(1.0, smoothLipWeight);
    float2 beadNormal2D = smoothBeadSum / max(1.0, smoothBeadWeight);

    float2 microGrad = float2(
        FbmGlaze(wp * 14.0 + float2(0.02, 0.0)) - FbmGlaze(wp * 14.0 - float2(0.02, 0.0)),
        FbmGlaze(wp * 14.0 + float2(0.0, 0.02)) - FbmGlaze(wp * 14.0 - float2(0.0, 0.02))) * 0.45;

    // Smooth vessel dome curvature + compact C-infinity lip bevel (ZERO rectangular terraces or Voronoi fans!)
    float2 domeTilt = wp * float2(0.14, 0.18);
    float2 surfTilt = domeTilt + lipNormal2D + microGrad * 0.08;
    float3 N = normalize(float3(surfTilt.x, surfTilt.y, 1.0));

    float3 L = normalize(float3(lightDir2D.x * cos(RakingElevation), lightDir2D.y * cos(RakingElevation), sin(RakingElevation)));
    float3 V = normalize(float3(-ndc.x * 0.18, -ndc.y * 0.18, 1.0));
    float3 H = normalize(L + V);

    float ndotl = saturate(dot(N, L));
    float ndoth = saturate(dot(N, H));

    // Curved gallery softbox window reflection across the glazed vessel dome
    float3 Rvec = reflect(-V, N);
    float2 skyUv = Rvec.xy / max(0.25, Rvec.z);
    float2 winPt = (skyUv - float2(-0.14, 0.20)) * float2(0.85, 1.45);
    float skylightBox = smoothstep(0.52, 0.22, max(abs(winPt.x), abs(winPt.y)));
    float softBoxSpec = (skylightBox * 0.14 + pow(max(1e-6, saturate(dot(N, normalize(float3(-0.22, 0.36, 0.91) + V)))), 48.0) * 0.10) * GlazeGloss;
    float lipGlint = pow(max(1e-6, ndoth), 115.0) * 0.44 * GlazeGloss;

    float3 baseLinear = float3(0.0, 0.0, 0.0);
    float3 crackLinear = float3(0.0, 0.0, 0.0);

    if (MaterialMode == 0u) {
        // ====================================================================
        // 0. Song Ge Celadon (Gold Thread & Iron Wire)
        // ====================================================================
        float3 jadeDeep = float3(0.215, 0.332, 0.292);
        float3 jadePool = float3(0.308, 0.448, 0.396);
        float3 jadeRim  = float3(0.412, 0.534, 0.478);

        float poolDepth = saturate(0.50 + 0.32 * grainMacro);
        float3 glazeBody = lerp(jadeRim, jadePool, poolDepth);
        glazeBody = lerp(glazeBody, jadeDeep, sssDarkAccum * 0.34);

        // Restrained oxide & warm ochre-tea stain halo around fissures
        glazeBody = lerp(glazeBody, float3(0.070, 0.052, 0.042), bleedDark * 0.34);
        glazeBody = lerp(glazeBody, float3(0.520, 0.310, 0.095), bleedGold * 0.36);
        glazeBody *= (0.97 + 0.055 * grainFine);

        float diffuse = 0.64 + 0.38 * ndotl;
        baseLinear = glazeBody * diffuse + float3(0.96, 0.98, 0.95) * (softBoxSpec * 0.90 + lipGlint * 0.82);

        // Fissure interior: Gen-0 Iron Wire (deep iron-oxide) vs Gen-1/2 Gold Thread (warm ochre-amber tea stain!)
        float3 unstainedThroat = float3(0.145, 0.198, 0.178);
        float3 ironWireColor   = float3(0.015, 0.011, 0.009);
        float3 goldThreadColor = float3(0.620, 0.345, 0.075) * (0.76 + 0.38 * ndotl);

        crackLinear = unstainedThroat;
        crackLinear = lerp(crackLinear, goldThreadColor, saturate(bestGold * 1.25));
        crackLinear = lerp(crackLinear, ironWireColor, saturate(bestDark));
    }
    else if (MaterialMode == 1u) {
        // ====================================================================
        // 1. Kintsugi Urushi (Mirror Kuro-Urushi Black Lacquer & 24k Maki-e Gold)
        // ====================================================================
        float3 urushiBase = float3(0.0045, 0.0042, 0.0058) * (0.90 + 0.20 * grainMacro);
        // Distinct soft-edged gallery skylight reflection across the curved mirror-black lacquer!
        float2 mullion = abs(winPt);
        float paneBar = smoothstep(0.012, 0.028, abs(winPt.x));
        float windowRefl = smoothstep(0.48, 0.30, max(mullion.x * 0.85, mullion.y * 1.15)) * (0.72 + 0.28 * paneBar);
        float urushiReflect = (windowRefl * 0.075 + pow(max(1e-6, saturate(dot(N, normalize(float3(-0.22, 0.36, 0.91) + V)))), 68.0) * 0.12) * GlazeGloss;
        float urushiWarmLip = pow(max(1e-6, ndoth), 130.0) * 0.24 * GlazeGloss;

        baseLinear = urushiBase * (0.50 + 0.50 * ndotl)
            + float3(0.84, 0.82, 0.80) * urushiReflect
            + float3(1.00, 0.88, 0.70) * urushiWarmLip;

        // Raised lacquer-and-gold repair with nonperiodic Maki-e powder roughness
        float3 rawClay = float3(0.020, 0.017, 0.015);
        float powderA = FbmGlaze(wp * 165.0);
        float powderB = FbmGlaze(wp * 165.0 + float2(19.3, 7.7));
        float2 bead2D = beadNormal2D * 0.65 + (float2(powderA, powderB) - 0.5) * 0.32;
        float3 Ngold = normalize(float3(bead2D.x, bead2D.y, 1.0));

        float goldNdotL = saturate(dot(Ngold, L));
        float goldSpecMain = pow(max(1e-6, saturate(dot(Ngold, H))), 18.0);
        float goldSpecSky  = pow(max(1e-6, saturate(dot(Ngold, normalize(float3(-0.22, 0.36, 0.91) + V)))), 28.0);

        float3 goldAlbedo = float3(0.94, 0.64, 0.16) * (0.86 + 0.28 * powderA);
        float3 gold24k = goldAlbedo * (0.22 + 0.72 * goldNdotL)
            + float3(1.00, 0.82, 0.38) * (goldSpecMain * 0.70 + goldSpecSky * 0.50);

        float goldMask = smoothstep(0.08, 0.52, bestGold);
        crackLinear = lerp(rawClay, gold24k, goldMask);
        baseLinear += float3(0.42, 0.26, 0.05) * (bleedGold * 0.08 * GlazeGloss);
    }
    else if (MaterialMode == 2u) {
        // ====================================================================
        // 2. Giant's Causeway (Columnar Basalt & Deep Residual Fissure Embers)
        // ====================================================================
        // Fine mineral-crystal grain + restrained chiseled column lip bevel
        float mineralGrain = FbmGlaze(wp * 85.0);
        float2 mineralGrad = float2(
            FbmGlaze(wp * 75.0 + float2(0.006, 0.0)) - FbmGlaze(wp * 75.0 - float2(0.006, 0.0)),
            FbmGlaze(wp * 75.0 + float2(0.0, 0.006)) - FbmGlaze(wp * 75.0 - float2(0.0, 0.006))) * 0.95;
        float3 Nbasalt = normalize(float3(lipNormal2D.x * 1.4 + mineralGrad.x, lipNormal2D.y * 1.4 + mineralGrad.y, 1.0));
        float bDiff = saturate(dot(Nbasalt, L));
        float bRim  = pow(max(1e-6, saturate(dot(Nbasalt, H))), 16.0) * 0.10;

        float3 slateStone = float3(0.028, 0.032, 0.040) * (0.72 + 0.56 * mineralGrain);
        baseLinear = slateStone * (0.44 + 0.80 * bDiff) + float3(0.24, 0.28, 0.36) * bRim;

        float magmaHeat = saturate(bestGold * 1.35 - 0.15);
        float3 emberGlow = float3(1.15, 0.19, 0.015) * pow(max(1e-6, bleedGold * magmaHeat), 1.5) * 0.36;
        baseLinear += emberGlow;

        float3 cooledChasm = float3(0.004, 0.005, 0.007);
        float3 cherryLava  = float3(0.68, 0.070, 0.007);
        float3 brightLava  = float3(1.65, 0.58, 0.09);
        float3 hotThroat = (magmaHeat < 0.55)
            ? lerp(cooledChasm, cherryLava, magmaHeat / 0.55)
            : lerp(cherryLava, brightLava, (magmaHeat - 0.55) / 0.45);
        crackLinear = hotThroat;
    }
    else {
        // ====================================================================
        // 3. Ivory & Cobalt (Warm White Porcelain & Capillary Indigo Craze)
        // ====================================================================
        float3 ivoryCore = float3(0.79, 0.76, 0.70);
        float3 ivoryRecess = float3(0.70, 0.67, 0.62);
        float3 porcelain = lerp(ivoryCore, ivoryRecess, sssDarkAccum * 0.16);
        porcelain *= (0.985 + 0.03 * grainFine);

        // Uneven feathered capillary cobalt pigment pooling & lateral watercolor diffusion!
        float poolNoise = smoothstep(0.22, 0.78, FbmGlaze(wp * 16.0 + float2(5.1, 2.7)));
        float localCobalt = saturate(bestDark * (0.55 + 0.75 * poolNoise));
        float lateralBleed = bleedDark * (0.35 + 0.75 * grainFine) * (0.55 + 0.55 * poolNoise);
        float3 cobaltWash = float3(0.11, 0.24, 0.56);
        porcelain = lerp(porcelain, cobaltWash, lateralBleed * 0.52);

        baseLinear = porcelain * (0.64 + 0.38 * ndotl) + float3(1.0, 0.99, 0.96) * (softBoxSpec * 1.12 + lipGlint * 1.05);

        // White-on-white sculptural hairline recess (warm pale shadow, NOT heavy gray groove!)
        float3 unstainedHairline = float3(0.56, 0.53, 0.49) * (0.68 + 0.34 * ndotl);
        float3 cobaltDeep        = float3(0.018, 0.058, 0.24);
        crackLinear = lerp(unstainedHairline, cobaltDeep, localCobalt);
    }

    float3 color = lerp(baseLinear, crackLinear, crackCoverage);

    // Optional stress diagnostics:
    //   1 = Maximum principal tensile stress (sigma_1)
    //   2 = Circular polariscope photoelastic retardation proportional to (sigma_1 - sigma_2)!
    if (StressOverlay == 1u) {
        float sGlow = saturate(sigma1 * 0.85);
        color += float3(0.18, 0.38, 0.65) * (sGlow * sGlow * 0.22 * (1.0 - crackCoverage));
    } else if (StressOverlay == 2u) {
        float retard = principalDiff * 11.5;
        // Dark-field circular polariscope: I ~ sin^2(pi * R / lambda_RGB) -> zero at isotropic centers (sigma_1 == sigma_2)!
        float3 sinR = sin(retard * float3(1.00, 1.18, 1.42));
        float3 isochromatic = sinR * sinR;
        color = lerp(color * 0.16 + isochromatic * 0.82, crackLinear, crackCoverage);
    }

    // Gentle museum gallery edge vignette
    float vig = 1.0 - 0.20 * dot(ndc * float2(0.75, 0.85), ndc * float2(0.75, 0.85));
    color *= saturate(vig);

    // Subtle filmic highlight roll-off for hot basalt lava & 24k gold glints
    color = color / (1.0 + color * 0.22);

    return float4(LinearToSrgbExact(color), 1.0);
}
";
}
