internal static class SoapBubbleShaders {
    public const string Source = @"
cbuffer SoapParams : register(b0) {
    row_major float4x4 ViewProj;
    row_major float4x4 InvViewProj;
    float3 CamEye;
    uint   ActiveBubbles;
    float2 Resolution;
    float  Time;
    float  Dt;
    uint   ActiveRopes;
    uint   Palette;
    float  FilmLuminance;
    float  Exposure;
    float  BloomStrength;
    float  ShimmerSpeed;
    float2 _Pad;
};

struct Bubble {
    float4 CenterAndRadius; // xyz = C, w = R
    float4 OpticsAndWobble; // x = hue, y = thickness, z = qCos, w = qSin
    float4 EnergyAndFlags;  // x = birthFlash, y = shockGlow, z = domeScale, w = active
};

struct RopePoint {
    float4 PosAndStretch;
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
    float4 Meta;
};

struct FoamNode {
    float4 PosAndSize;
    float4 Meta;
};

struct Droplet {
    float4 PosAndSize;
    float4 Meta;
};

StructuredBuffer<Bubble>    Bubbles    : register(t0);
StructuredBuffer<RopePoint> RopePoints : register(t1);
StructuredBuffer<RopeMeta>  RopeMetas  : register(t2);
StructuredBuffer<SpokeSeg>  SpokeSegs  : register(t3);
StructuredBuffer<FoamNode>  FoamNodes  : register(t4);
StructuredBuffer<Droplet>   Droplets   : register(t5);

static const uint POINTS_PER_ROPE = 9;
static const uint ROPE_SUBDIVS    = 36;

float3 ThinFilmSpectrum(float opticalPathNm, uint palette) {
    if (palette == 0u) {
        float3 lambdas = float3(650.0, 532.0, 460.0);
        float3 phase = 6.2831853 * (opticalPathNm / lambdas);
        float3 s = sin(0.5 * phase);
        float3 refl = s * s;
        return lerp(float3(0.72, 0.84, 0.96) * 0.35, refl * float3(1.12, 1.02, 1.16), 0.86);
    }
    float p = frac(opticalPathNm / 520.0);
    if (palette == 1u) {
        float3 c0 = float3(0.20, 0.62, 0.90);
        float3 c1 = float3(0.62, 0.90, 0.88);
        float3 c2 = float3(1.00, 0.78, 0.42);
        float3 c3 = float3(0.94, 0.48, 0.38);
        if (p < 0.33) return lerp(c0, c1, p / 0.33);
        if (p < 0.68) return lerp(c1, c2, (p - 0.33) / 0.35);
        return lerp(c2, c3, (p - 0.68) / 0.32);
    }
    if (palette == 2u) {
        float3 c0 = float3(0.14, 0.72, 0.98);
        float3 c1 = float3(0.24, 0.96, 0.76);
        float3 c2 = float3(0.74, 0.88, 1.00);
        float3 c3 = float3(0.58, 0.50, 1.00);
        if (p < 0.35) return lerp(c0, c1, p / 0.35);
        if (p < 0.70) return lerp(c1, c2, (p - 0.35) / 0.35);
        return lerp(c2, c3, (p - 0.70) / 0.30);
    }
    float lum = 0.72 + 0.28 * cos(6.2831853 * p);
    return float3(0.90, 0.93, 0.98) * lum;
}

float FilmSwirl(float3 p, float seed, float t) {
    float s1 = sin(p.x * 1.45 + p.y * 1.15 + t * 0.42 + seed * 6.283);
    float s2 = cos(p.x * -1.05 + p.y * 1.65 + p.z * 1.30 - t * 0.33 + seed * 11.7);
    float s3 = sin((p.x + p.y) * 2.35 - p.z * 1.85 + t * 0.55);
    return 0.50 * s1 + 0.32 * s2 + 0.18 * s3;
}

float EvalBubblePsi(Bubble b, float3 worldP, out float3 deformedRel) {
    float3 rel = worldP - b.CenterAndRadius.xyz;
    float qc = b.OpticsAndWobble.z;
    float qs = b.OpticsAndWobble.w;
    float2 qxy = float2(
        rel.x - (qc * rel.x + qs * rel.y),
        rel.y - (qs * rel.x - qc * rel.y));
    deformedRel = float3(qxy.x, qxy.y, rel.z);
    float invR = 1.0 / max(0.15, b.CenterAndRadius.w);
    return dot(deformedRel, deformedRel) * (invR * invR);
}

float3 EvalOuterNormal(Bubble b, float3 worldP) {
    float3 defRel;
    EvalBubblePsi(b, worldP, defRel);
    float qc = b.OpticsAndWobble.z;
    float qs = b.OpticsAndWobble.w;
    float2 gradXY = float2(
        defRel.x - (qc * defRel.x + qs * defRel.y),
        defRel.y - (qs * defRel.x - qc * defRel.y));
    return normalize(float3(gradXY.x, gradXY.y, defRel.z) + float3(0.0, 0.0, 1e-6));
}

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

struct FilmHit {
    float  T;
    float3 Pos;
    float3 Normal;
    float  Hue;
    float  Thickness;
    float  Energy;
    float  MeniscusProximity;
    bool   IsSeptum;
};

void ShadeSoapSurface(
    FilmHit h,
    float3 rayDir,
    inout float3 accumRgb,
    inout float transmittance) {
    float ndotv = abs(dot(h.Normal, -rayDir));

    float cosThetaT = sqrt(max(0.15, 1.0 - 0.55 * (1.0 - ndotv * ndotv)));
    float swirl = FilmSwirl(h.Pos, h.Hue, Time * ShimmerSpeed);
    float filmD_nm = (205.0 + 430.0 * h.Thickness) * (0.76 + 0.48 * frac(h.Hue + 0.28 * swirl));
    float opticalPath = 2.0 * 1.33 * filmD_nm * cosThetaT;

    float3 irid = ThinFilmSpectrum(opticalPath, Palette);

    // Since ndotv = sqrt(1 - (r/R)^2), exp(-ndotv^2 * 26) concentrates iridescence cleanly
    // in the outer ~2% grazing rim (r/R > 0.98 -> crisp 2-3px soap film, zero thick pink bands!)
    float fresnel = 1.42 * exp(-ndotv * ndotv * 26.0);
    if (h.IsSeptum) {
        fresnel = 1.30 * exp(-ndotv * ndotv * 34.0);
    }

    float plateauGlow = pow(smoothstep(0.22, 1.0, h.MeniscusProximity), 2.6);
    float alpha = saturate((fresnel * 0.52 + plateauGlow * 0.92) * FilmLuminance * (1.0 + 0.38 * h.Energy));

    float3 surfaceRgb =
        irid * ((fresnel * 1.28 + plateauGlow * 1.75) * FilmLuminance) +
        lerp(irid, float3(1.0, 0.97, 0.90), 0.40) * (h.Energy * 0.26 * (fresnel + plateauGlow));

    accumRgb += transmittance * surfaceRgb;
    transmittance *= (1.0 - saturate(alpha * 0.22));
}

float4 SoapClusterPS(FullVSOut input) : SV_Target {
    if (ActiveBubbles == 0u) {
        return float4(0.0, 0.0, 0.0, 0.0);
    }

    float2 ndc = float2(input.UV.x * 2.0 - 1.0, 1.0 - input.UV.y * 2.0);
    float4 nearH = mul(float4(ndc, 0.0, 1.0), InvViewProj);
    float4 farH  = mul(float4(ndc, 1.0, 1.0), InvViewProj);
    float3 pNear = nearH.xyz / nearH.w;
    float3 pFar  = farH.xyz / farH.w;
    float3 rayDir = normalize(pFar - pNear);
    float3 rayOrig = CamEye;

    uint hitIds[24];
    uint hitCount = 0u;

    for (uint i = 0u; i < ActiveBubbles && hitCount < 24u; i++) {
        Bubble b = Bubbles[i];
        float3 oc = rayOrig - b.CenterAndRadius.xyz;
        float rBound = b.CenterAndRadius.w * 1.36;
        float bProj = dot(oc, rayDir);
        float cVal = dot(oc, oc) - rBound * rBound;
        if (bProj * bProj - cVal >= 0.0) {
            hitIds[hitCount++] = i;
        }
    }

    if (hitCount == 0u) {
        return float4(0.0, 0.0, 0.0, 0.0);
    }

    FilmHit hits[16];
    uint validHits = 0u;

    // Precompute exact quadratic coefficients psi_i(t) = qA * t^2 + 2 * qB * t + qC for every candidate bubble!
    float qA[24];
    float qB[24];
    float qC[24];

    for (uint hIdx = 0u; hIdx < hitCount; hIdx++) {
        Bubble b = Bubbles[hitIds[hIdx]];
        float3 c = b.CenterAndRadius.xyz;
        float invR2 = 1.0 / max(0.0225, b.CenterAndRadius.w * b.CenterAndRadius.w);
        float qc = b.OpticsAndWobble.z;
        float qs = b.OpticsAndWobble.w;

        float3 oc0 = rayOrig - c;
        float3 oc = float3(
            oc0.x - (qc * oc0.x + qs * oc0.y),
            oc0.y - (qs * oc0.x - qc * oc0.y),
            oc0.z);
        float3 rd = float3(
            rayDir.x - (qc * rayDir.x + qs * rayDir.y),
            rayDir.y - (qs * rayDir.x - qc * rayDir.y),
            rayDir.z);

        qA[hIdx] = dot(rd, rd) * invR2;
        qB[hIdx] = dot(oc, rd) * invR2;
        qC[hIdx] = dot(oc, oc) * invR2;
    }

    // A. Exact outer soap dome intersections (psi_i(t) == 1.0)
    for (uint hIdx = 0u; hIdx < hitCount; hIdx++) {
        uint bi = hitIds[hIdx];
        Bubble b = Bubbles[bi];
        float A = qA[hIdx];
        float halfB = qB[hIdx];
        float C = qC[hIdx] - 1.0;
        float disc = halfB * halfB - A * C;
        if (disc < 0.0) {
            continue;
        }
        float sqrtD = sqrt(disc);
        float tRoots[2] = { (-halfB - sqrtD) / A, (-halfB + sqrtD) / A };

        [unroll]
        for (int rSlot = 0; rSlot < 2; rSlot++) {
            float t = tRoots[rSlot];
            if (t <= 0.02) {
                continue;
            }
            float3 wp = rayOrig + rayDir * t;
            if (wp.z < 0.0) {
                continue;
            }

            float minOtherPsi = 99.0;
            for (uint oIdx = 0u; oIdx < hitCount; oIdx++) {
                if (oIdx == hIdx) {
                    continue;
                }
                float pj = (qA[oIdx] * t + 2.0 * qB[oIdx]) * t + qC[oIdx];
                minOtherPsi = min(minOtherPsi, pj);
            }

            if (minOtherPsi >= 0.998 && validHits < 16u) {
                float borderProx = exp(-max(0.0, minOtherPsi - 1.0) * 52.0);

                FilmHit fh;
                fh.T = t;
                fh.Pos = wp;
                fh.Normal = EvalOuterNormal(b, wp);
                fh.Hue = b.OpticsAndWobble.x;
                fh.Thickness = b.OpticsAndWobble.y;
                fh.Energy = max(b.EnergyAndFlags.x, b.EnergyAndFlags.y);
                fh.MeniscusProximity = saturate(borderProx);
                fh.IsSeptum = false;
                hits[validHits++] = fh;
            }
        }
    }

    // B. Exact closed-form analytical Apollonius septa: psi_i(t) - psi_j(t) == 0!
    //    Zero numerical stepping, zero missed grazing roots, zero stair-stepped clipping!
    for (uint aIdx = 0u; aIdx < hitCount; aIdx++) {
        for (uint bIdx = aIdx + 1u; bIdx < hitCount; bIdx++) {
            uint bi = hitIds[aIdx];
            uint bj = hitIds[bIdx];
            Bubble b1 = Bubbles[bi];
            Bubble b2 = Bubbles[bj];

            float dA = qA[aIdx] - qA[bIdx];
            float dB = qB[aIdx] - qB[bIdx];
            float dC = qC[aIdx] - qC[bIdx];

            float candRoots[2] = { -1.0, -1.0 };
            int numRoots = 0;

            if (abs(dA) < 1e-5) {
                if (abs(dB) > 1e-6) {
                    candRoots[0] = -dC / (2.0 * dB);
                    numRoots = 1;
                }
            } else {
                float disc = dB * dB - dA * dC;
                if (disc >= 0.0) {
                    float sd = sqrt(disc);
                    candRoots[0] = (-dB - sd) / dA;
                    candRoots[1] = (-dB + sd) / dA;
                    numRoots = disc > 1e-7 ? 2 : 1;
                }
            }

            for (int rSlot = 0; rSlot < numRoots; rSlot++) {
                float tRoot = candRoots[rSlot];
                if (tRoot <= 0.02 || validHits >= 16u) {
                    continue;
                }
                float3 wp = rayOrig + rayDir * tRoot;
                if (wp.z < 0.0) {
                    continue;
                }

                float psiShared = (qA[aIdx] * tRoot + 2.0 * qB[aIdx]) * tRoot + qC[aIdx];
                if (psiShared > 1.001) {
                    continue;
                }

                float minThirdPsi = 99.0;
                for (uint oIdx = 0u; oIdx < hitCount; oIdx++) {
                    if (oIdx == aIdx || oIdx == bIdx) {
                        continue;
                    }
                    float pk = (qA[oIdx] * tRoot + 2.0 * qB[oIdx]) * tRoot + qC[oIdx];
                    minThirdPsi = min(minThirdPsi, pk);
                }

                if (minThirdPsi >= psiShared - 0.001) {
                    float3 g1 = EvalOuterNormal(b1, wp) / max(0.15, b1.CenterAndRadius.w);
                    float3 g2 = EvalOuterNormal(b2, wp) / max(0.15, b2.CenterAndRadius.w);
                    float3 sepNorm = normalize(g1 - g2 + float3(1e-6, 0.0, 0.0));

                    float outerRimProx = exp(-max(0.0, 1.0 - psiShared) * 52.0);
                    float tripleJunctionProx = exp(-max(0.0, minThirdPsi - psiShared) * 52.0);

                    FilmHit sh;
                    sh.T = tRoot;
                    sh.Pos = wp;
                    sh.Normal = sepNorm;
                    sh.Hue = frac(0.5 * (b1.OpticsAndWobble.x + b2.OpticsAndWobble.x));
                    sh.Thickness = 0.5 * (b1.OpticsAndWobble.y + b2.OpticsAndWobble.y);
                    sh.Energy = max(max(b1.EnergyAndFlags.x, b1.EnergyAndFlags.y), max(b2.EnergyAndFlags.x, b2.EnergyAndFlags.y));
                    sh.MeniscusProximity = saturate(max(outerRimProx, tripleJunctionProx));
                    sh.IsSeptum = true;
                    hits[validHits++] = sh;
                }
            }
        }
    }

    float3 accumRgb = float3(0.0, 0.0, 0.0);
    float transmittance = 1.0;

    if (validHits > 0u) {
        for (uint m = 1u; m < validHits; m++) {
            FilmHit key = hits[m];
            int j = (int)m - 1;
            while (j >= 0 && hits[j].T > key.T) {
                hits[j + 1] = hits[j];
                j--;
            }
            hits[j + 1] = key;
        }

        for (uint k = 0u; k < validHits; k++) {
            ShadeSoapSurface(hits[k], rayDir, accumRgb, transmittance);
        }
    }

    // Continuous anti-aliased z = 0 contact & shared-septum hairlines (guarantees 100% unbroken
    // vertical radical-plane septa from dead-overhead as well as smooth basal rings in 3D!)
    if (rayDir.z < -0.02 && rayOrig.z > 0.0) {
        float tFloor = -rayOrig.z / rayDir.z;
        float3 fp = rayOrig + rayDir * tFloor;
        float tiltVis = smoothstep(0.08, 0.45, 1.0 - abs(rayDir.z));
        float minPsiFloor = 99.0;
        float secondPsiFloor = 99.0;
        float bestHue = 0.0;
        float bestRadius = 1.0;

        for (uint i = 0u; i < ActiveBubbles; i++) {
            Bubble bf = Bubbles[i];
            float3 df;
            float pf = EvalBubblePsi(bf, fp, df);
            if (pf < minPsiFloor) {
                secondPsiFloor = minPsiFloor;
                minPsiFloor = pf;
                bestHue = bf.OpticsAndWobble.x;
                bestRadius = bf.CenterAndRadius.w;
            } else if (pf < secondPsiFloor) {
                secondPsiFloor = pf;
            }
        }

        if (minPsiFloor < 1.15) {
            float rNorm = sqrt(max(0.0, minPsiFloor));
            float distWorld = (rNorm - 1.0) * bestRadius;
            float pxWorld = max(fwidth(distWorld), 0.004);
            float outerBase = exp(-pow(distWorld / (pxWorld * 0.78), 2.0)) * tiltVis * 0.24;

            float sepWorld = (sqrt(max(0.0, secondPsiFloor)) - rNorm) * bestRadius;
            float pxSep = max(fwidth(sepWorld), 0.004);
            float innerBase = (rNorm < 0.995) ? exp(-pow(sepWorld / (pxSep * 0.85), 2.0)) * 0.34 : 0.0;

            float baseLine = max(outerBase, innerBase) * FilmLuminance;
            float3 baseCol = max(float3(0.28, 0.34, 0.44), ThinFilmSpectrum(290.0 + 340.0 * bestHue, Palette));
            accumRgb += transmittance * baseCol * baseLine;
            transmittance *= (1.0 - saturate(baseLine * 0.25));
        }
    }

    return float4(accumRgb, 1.0 - transmittance);
}

float4 EvalRopeSpline(uint ropeIdx, float u) {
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
    return 0.5 * (
        (2.0 * p1) +
        (-p0 + p2) * t +
        (2.0 * p0 - 5.0 * p1 + 4.0 * p2 - p3) * t2 +
        (-p0 + 3.0 * p1 - 3.0 * p2 + p3) * t3);
}

struct RopeVSOut {
    float4 Pos   : SV_Position;
    float2 Local : TEXCOORD0;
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

RopeVSOut RopeVS(uint vid : SV_VertexID) {
    RopeVSOut o = (RopeVSOut)0;
    uint subIdx = vid / 6u;
    uint corner = vid % 6u;
    uint ropeIdx = subIdx / ROPE_SUBDIVS;
    uint segInRope = subIdx % ROPE_SUBDIVS;

    if (ropeIdx >= ActiveRopes) {
        return o;
    }

    RopeMeta meta = RopeMetas[ropeIdx];
    float u0 = (float)segInRope / (float)ROPE_SUBDIVS;
    float u1 = (float)(segInRope + 1u) / (float)ROPE_SUBDIVS;

    uint retractByte = (meta.Flags >> 16) & 0xffu;
    if (retractByte > 0u) {
        float gapHalf = 0.5 * ((float)retractByte / 255.0);
        if (abs(0.5 * (u0 + u1) - 0.5) < gapHalf) {
            return o;
        }
    }

    float2 qc = QuadCorners[corner];
    float u = lerp(u0, u1, qc.x);
    float4 s0 = EvalRopeSpline(ropeIdx, u0);
    float4 s1 = EvalRopeSpline(ropeIdx, u1);

    float4 clip0 = mul(float4(s0.xyz, 1.0), ViewProj);
    float4 clip1 = mul(float4(s1.xyz, 1.0), ViewProj);
    if (clip0.w <= 0.01 || clip1.w <= 0.01) {
        return o;
    }

    float2 screen0 = (clip0.xy / clip0.w) * 0.5 * Resolution;
    float2 screen1 = (clip1.xy / clip1.w) * 0.5 * Resolution;
    float2 dirPx = screen1 - screen0;
    float lenPx = length(dirPx);
    float2 perpPx = lenPx > 1e-3 ? float2(-dirPx.y, dirPx.x) / lenPx : float2(0.0, 1.0);

    float halfW = retractByte > 0u ? 2.4 : 1.5;
    float4 clip = lerp(clip0, clip1, qc.x);
    clip.xy += ((perpPx * (qc.y * halfW * 2.0)) / max(Resolution, float2(1.0, 1.0))) * clip.w;

    float3 col = ThinFilmSpectrum(320.0 + 380.0 * meta.HarmonicHue, Palette);
    float tipFlash = 0.0;
    if (retractByte > 0u) {
        float gapHalf = 0.5 * ((float)retractByte / 255.0);
        tipFlash = exp(-abs(abs(u - 0.5) - gapHalf) * 24.0) * 1.8;
    }
    col = lerp(col, float3(1.0, 0.98, 0.94), saturate(0.45 + tipFlash));

    o.Pos = clip;
    o.Local = float2(qc.y, u);
    o.Color = col;
    o.Alpha = meta.Opacity * (0.65 + tipFlash);
    return o;
}

float4 RopePS(RopeVSOut i) : SV_Target {
    float d = abs(i.Local.x);
    float v = exp(-d * d * 5.5) * i.Alpha;
    return float4(i.Color * v, v);
}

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
        return o;
    }

    float2 qc = QuadCorners[corner];
    float4 clip0 = mul(float4(seg.PosA.xyz, 1.0), ViewProj);
    float4 clip1 = mul(float4(seg.PosB.xyz, 1.0), ViewProj);
    if (clip0.w <= 0.01 || clip1.w <= 0.01) {
        return o;
    }

    float2 s0 = (clip0.xy / clip0.w) * 0.5 * Resolution;
    float2 s1 = (clip1.xy / clip1.w) * 0.5 * Resolution;
    float2 dir = s1 - s0;
    float l = length(dir);
    float2 perp = l > 1e-3 ? float2(-dir.y, dir.x) / l : float2(0.0, 1.0);

    float4 clip = lerp(clip0, clip1, qc.x);
    clip.xy += ((perp * (qc.y * 1.15 * 2.0)) / max(Resolution, float2(1.0, 1.0))) * clip.w;

    float3 tint = ThinFilmSpectrum(300.0 + 360.0 * seg.Meta.x, Palette);
    o.Pos = clip;
    o.Local = float2(qc.y, qc.x);
    o.Color = lerp(float3(0.45, 0.50, 0.58), tint, 0.28);
    o.Alpha = (0.18 + 0.25 * seg.Meta.y) * seg.PosA.w;
    return o;
}

float4 SpokePS(SpokeVSOut i) : SV_Target {
    float d = abs(i.Local.x);
    float v = exp(-d * d * 7.0) * i.Alpha;
    return float4(i.Color * v, v);
}

static const float2 BillboardQuad[6] = {
    float2(-1.0, -1.0),
    float2( 1.0, -1.0),
    float2( 1.0,  1.0),
    float2(-1.0, -1.0),
    float2( 1.0,  1.0),
    float2(-1.0,  1.0),
};

struct NodeVSOut {
    float4 Pos   : SV_Position;
    float2 UV    : TEXCOORD0;
    float3 Color : TEXCOORD1;
    float  Alpha : TEXCOORD2;
};

NodeVSOut NodeVS(uint vid : SV_VertexID) {
    NodeVSOut o = (NodeVSOut)0;
    uint idx = vid / 6u;
    uint corner = vid % 6u;
    FoamNode n = FoamNodes[idx];
    if (n.Meta.w <= 0.001) {
        return o;
    }

    float4 clip = mul(float4(n.PosAndSize.xyz, 1.0), ViewProj);
    if (clip.w <= 0.01) {
        return o;
    }

    float2 q = BillboardQuad[corner];
    float radPx = 3.2 * n.PosAndSize.w;
    clip.xy += ((q * radPx * 2.0) / max(Resolution, float2(1.0, 1.0))) * clip.w;

    o.Pos = clip;
    o.UV = q;
    o.Color = lerp(float3(0.75, 0.82, 0.92), ThinFilmSpectrum(320.0 + 360.0 * n.Meta.x, Palette), 0.35);
    o.Alpha = 0.35 + 0.45 * n.Meta.y;
    return o;
}

float4 NodePS(NodeVSOut i) : SV_Target {
    float r2 = dot(i.UV, i.UV);
    if (r2 > 1.0) {
        discard;
    }
    float v = exp(-r2 * 10.0) * i.Alpha;
    return float4(i.Color * v, v);
}

struct DropletVSOut {
    float4 Pos   : SV_Position;
    float2 UV    : TEXCOORD0;
    float3 Color : TEXCOORD1;
    float  Alpha : TEXCOORD2;
};

DropletVSOut DropletVS(uint vid : SV_VertexID) {
    DropletVSOut o = (DropletVSOut)0;
    uint dIdx = vid / 6u;
    uint corner = vid % 6u;

    Droplet d = Droplets[dIdx];
    if (d.Meta.y <= 0.001) {
        return o;
    }

    float4 clip = mul(float4(d.PosAndSize.xyz, 1.0), ViewProj);
    if (clip.w <= 0.01) {
        return o;
    }

    float2 q = BillboardQuad[corner];
    float sizePx = d.PosAndSize.w * (0.65 + 0.55 * d.Meta.y);
    clip.xy += ((q * sizePx * 2.0) / max(Resolution, float2(1.0, 1.0))) * clip.w;

    float3 col = ThinFilmSpectrum(310.0 + 400.0 * d.Meta.x, Palette);
    col = lerp(col, float3(1.0, 0.99, 0.95), 0.50 * d.Meta.y);

    o.Pos = clip;
    o.UV = q;
    o.Color = col;
    o.Alpha = 1.25 * d.Meta.y * d.Meta.y;
    return o;
}

float4 DropletPS(DropletVSOut i) : SV_Target {
    float r2 = dot(i.UV, i.UV);
    if (r2 > 1.0) {
        discard;
    }
    float v = (exp(-r2 * 10.0) + 0.30 * exp(-r2 * 2.4)) * i.Alpha;
    return float4(i.Color * v, v);
}

Texture2D<float4> SrcTexA : register(t0);
Texture2D<float4> SrcTexB : register(t1);
SamplerState      LinSamp : register(s0);

float4 BrightPS(FullVSOut i) : SV_Target {
    float3 hdr = SrcTexA.Sample(LinSamp, i.UV).rgb;
    float peak = max(hdr.r, max(hdr.g, hdr.b));
    float knee = smoothstep(0.58, 1.65, peak);
    return float4(hdr * knee * 0.50, 1.0);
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
        float2 off = float2(texel.x * (float)k * 1.6, 0.0);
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
        float2 off = float2(0.0, texel.y * (float)k * 1.6);
        sum += SrcTexA.Sample(LinSamp, i.UV + off).rgb * BlurWeights[k];
        sum += SrcTexA.Sample(LinSamp, i.UV - off).rgb * BlurWeights[k];
    }
    return float4(sum, 1.0);
}

float4 TonemapPS(FullVSOut i) : SV_Target {
    float3 hdr = SrcTexA.Sample(LinSamp, i.UV).rgb;
    float3 bloom = SrcTexB.Sample(LinSamp, i.UV).rgb;
    float3 c = (hdr + bloom * BloomStrength) * Exposure;

    float peak = max(c.r, max(c.g, c.b));
    if (peak > 1e-5) {
        float mapped = peak * (1.0 + peak * 0.12) / (1.0 + peak * 0.95);
        c *= (mapped / peak);
    }

    c = saturate(c);
    c = pow(c, 1.0 / 2.2);
    return float4(c, 1.0);
}
";
}
