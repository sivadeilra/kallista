internal static class CausticShaders {
    public const string Source = @"
cbuffer CausticParams : register(b0) {
    float2 WorldHalfExtent; // (halfWidth = 5.0 * aspect, halfHeight = 5.0)
    float2 Resolution;
    float2 BeamOrigin;
    float  BeamAngle;
    float  BeamHalfWidth;
    float  BeamSpread;
    uint   LightMode;       // 0=slit, 1=sheet, 2=lantern, 3=twin
    uint   ElementCount;
    uint   RayCount;
    uint   FrameIndex;
    float  Radiance;
    float  TemporalBlend;   // e.g. 0.14 when calm, 0.72 when user drags!
    float  Exposure;
    float  BloomStrength;
    float  GlassVisibility;
    float2 _Pad;
};

struct OpticElement {
    float2 Position;
    float  CosAngle;
    float  SinAngle;
    uint   Shape;      // 0=Prism, 1=Biconvex, 2=Meniscus, 3=Biconcave, 4=Drop, 5=WavePlate, 6=Mirror
    float  Scale;
    float  ParamA;
    float  ParamB;
    float  CauchyA;
    float  CauchyB;
    float  WavePhase;
    float  HoverState;
};

struct RaySeg {
    float4 P0P1;       // xy = start world pos, zw = end world pos
    float4 ColorWidth; // rgb = linear spectral radiance, w = halfWidthPx
};

StructuredBuffer<OpticElement> Elements   : register(t2);
StructuredBuffer<RaySeg>       RaySegsSrv : register(t3);
RWStructuredBuffer<RaySeg>     RaySegsUav : register(u0);

static const uint MAX_BOUNCES = 24u;
static const float EPS_HIT    = 0.0018;

// ============================================================================
// Low-discrepancy hashing & CIE 1931 2-deg XYZ Standard Observer
// ============================================================================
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

// Wyman, Sloan & Shirley analytic multi-lobe fit to CIE 1931 2-deg XYZ color matching
// functions, weighted to D65 white point (0.95047, 1.0, 1.08883). All HDR buffers
// accumulate unclipped CIE XYZ tristimulus values and gamut-map once in TonemapPS!
float3 WavelengthToCieXyz(float lambdaNm) {
    float t1 = (lambdaNm - 442.0) * ((lambdaNm < 442.0) ? 0.0624 : 0.0374);
    float t2 = (lambdaNm - 599.8) * ((lambdaNm < 599.8) ? 0.0264 : 0.0323);
    float t3 = (lambdaNm - 501.1) * ((lambdaNm < 501.1) ? 0.0490 : 0.0382);
    float x = 0.362 * exp(-0.5 * t1 * t1) + 1.056 * exp(-0.5 * t2 * t2) - 0.065 * exp(-0.5 * t3 * t3);

    float u1 = (lambdaNm - 568.8) * ((lambdaNm < 568.8) ? 0.0213 : 0.0247);
    float u2 = (lambdaNm - 530.9) * ((lambdaNm < 530.9) ? 0.0613 : 0.0322);
    float y = 0.821 * exp(-0.5 * u1 * u1) + 0.286 * exp(-0.5 * u2 * u2);

    float v1 = (lambdaNm - 437.0) * ((lambdaNm < 437.0) ? 0.0845 : 0.0278);
    float v2 = (lambdaNm - 459.0) * ((lambdaNm < 459.0) ? 0.0385 : 0.0725);
    float z = 1.217 * exp(-0.5 * v1 * v1) + 0.681 * exp(-0.5 * v2 * v2);

    float edgeFade = smoothstep(384.0, 408.0, lambdaNm) * smoothstep(710.0, 680.0, lambdaNm);
    float3 xyz = max(float3(x * 0.95047, y, z * 1.08883), float3(0.0, 0.0, 0.0));
    return xyz * (edgeFade * 2.65);
}

float3 LinearRgbToCieXyz(float3 rgb) {
    return float3(
        0.4124564 * rgb.r + 0.3575761 * rgb.g + 0.1804375 * rgb.b,
        0.2126729 * rgb.r + 0.7151522 * rgb.g + 0.0721750 * rgb.b,
        0.0193339 * rgb.r + 0.1191920 * rgb.g + 0.9503041 * rgb.b);
}

float3 CieXyzToLinearRgb(float3 xyz) {
    return float3(
         3.2404542 * xyz.x - 1.5371385 * xyz.y - 0.4985314 * xyz.z,
        -0.9692660 * xyz.x + 1.8760108 * xyz.y + 0.0415560 * xyz.z,
         0.0556434 * xyz.x - 0.2040259 * xyz.y + 1.0572252 * xyz.z);
}

float2 WorldToLocalPt(float2 wp, OpticElement e) {
    float2 d = wp - e.Position;
    return float2(d.x * e.CosAngle + d.y * e.SinAngle, -d.x * e.SinAngle + d.y * e.CosAngle);
}

float2 WorldToLocalDir(float2 wd, OpticElement e) {
    return float2(wd.x * e.CosAngle + wd.y * e.SinAngle, -wd.x * e.SinAngle + wd.y * e.CosAngle);
}

float2 LocalToWorldDir(float2 ld, OpticElement e) {
    return float2(ld.x * e.CosAngle - ld.y * e.SinAngle, ld.x * e.SinAngle + ld.y * e.CosAngle);
}

// ============================================================================
// Exact Analytical 2-D Ray-Optic Intersections & Outward Surface Normals
// ============================================================================
bool IntersectDiskInterval(
    float2 ro,
    float2 rd,
    float2 center,
    float radius,
    out float t0,
    out float t1) {
    float2 oc = ro - center;
    float b = dot(oc, rd);
    float c = dot(oc, oc) - radius * radius;
    float disc = b * b - c;
    if (disc < 0.0) {
        t0 = 1e9;
        t1 = -1e9;
        return false;
    }
    float sd = sqrt(disc);
    t0 = -b - sd;
    t1 = -b + sd;
    return true;
}

bool IntersectElementLocal(
    OpticElement el,
    float2 ro,
    float2 rd,
    out float hitT,
    out float2 outwardNormalLocal,
    out bool isMirror) {
    hitT = 1e9;
    outwardNormalLocal = float2(1.0, 0.0);
    isMirror = false;

    uint shape = el.Shape;

    // 0. Equilateral Prism (circumradius = Scale, inradius = 0.5 * Scale)
    if (shape == 0u) {
        float halfIn = 0.52 * el.Scale;
        float2 normals[3] = {
            float2( 0.8660254, 0.5),
            float2(-0.8660254, 0.5),
            float2( 0.0,      -1.0),
        };
        float tNear = -1e9;
        float tFar  =  1e9;
        float2 nNear = float2(1.0, 0.0);
        float2 nFar  = float2(1.0, 0.0);

        [unroll]
        for (int k = 0; k < 3; k++) {
            float num = halfIn - dot(normals[k], ro);
            float den = dot(normals[k], rd);
            if (abs(den) < 1e-7) {
                if (num < 0.0) {
                    return false;
                }
            } else {
                float t = num / den;
                if (den < 0.0) {
                    if (t > tNear) {
                        tNear = t;
                        nNear = normals[k];
                    }
                } else {
                    if (t < tFar) {
                        tFar = t;
                        nFar = normals[k];
                    }
                }
            }
        }

        if (tNear <= tFar && tFar > EPS_HIT) {
            if (tNear > EPS_HIT) {
                hitT = tNear;
                outwardNormalLocal = nNear;
            } else {
                hitT = tFar;
                outwardNormalLocal = nFar;
            }
            return true;
        }
        return false;
    }

    // 1. Biconvex Lens: Disk(+Cx, R) intersect Disk(-Cx, R) intersect |y| <= Scale
    if (shape == 1u) {
        float H = el.Scale;
        float R = el.ParamA;
        float W = el.ParamB;
        float cx = max(0.05, R - W);

        float a0;
        float a1;
        float b0;
        float b1;
        if (!IntersectDiskInterval(ro, rd, float2( cx, 0.0), R, a0, a1)) {
            return false;
        }
        if (!IntersectDiskInterval(ro, rd, float2(-cx, 0.0), R, b0, b1)) {
            return false;
        }

        float y0 = -1e9;
        float y1 =  1e9;
        float ny0 = 0.0;
        float ny1 = 0.0;
        if (abs(rd.y) < 1e-7) {
            if (abs(ro.y) > H) {
                return false;
            }
        } else {
            float tyA = (-H - ro.y) / rd.y;
            float tyB = ( H - ro.y) / rd.y;
            y0 = min(tyA, tyB);
            y1 = max(tyA, tyB);
            ny0 = (tyA < tyB) ? -1.0 : 1.0;
            ny1 = -ny0;
        }

        float tNear = max(max(a0, b0), y0);
        float tFar  = min(min(a1, b1), y1);
        if (tNear > tFar || tFar <= EPS_HIT) {
            return false;
        }

        if (tNear > EPS_HIT) {
            hitT = tNear;
            float2 hp = ro + rd * hitT;
            if (abs(tNear - a0) < 1e-4) {
                outwardNormalLocal = normalize(hp - float2(cx, 0.0));
            } else if (abs(tNear - b0) < 1e-4) {
                outwardNormalLocal = normalize(hp - float2(-cx, 0.0));
            } else {
                outwardNormalLocal = float2(0.0, ny0);
            }
        } else {
            hitT = tFar;
            float2 hp = ro + rd * hitT;
            if (abs(tFar - a1) < 1e-4) {
                outwardNormalLocal = normalize(hp - float2(cx, 0.0));
            } else if (abs(tFar - b1) < 1e-4) {
                outwardNormalLocal = normalize(hp - float2(-cx, 0.0));
            } else {
                outwardNormalLocal = float2(0.0, ny1);
            }
        }
        return true;
    }

    // 2. Crescent Meniscus Lens: (Disk1(c1, R1) \ Disk2(c2, R2)) intersect |y| <= Scale
    if (shape == 2u) {
        float H  = el.Scale;
        float R1 = el.ParamA;
        float R2 = el.ParamB;
        float2 c1 = float2(R1 - 0.52, 0.0);
        float2 c2 = float2(R2 + 0.12, 0.0);

        float a0;
        float a1;
        if (!IntersectDiskInterval(ro, rd, c1, R1, a0, a1)) {
            return false;
        }

        if (abs(rd.y) < 1e-7) {
            if (abs(ro.y) > H) {
                return false;
            }
        } else {
            float tyA = (-H - ro.y) / rd.y;
            float tyB = ( H - ro.y) / rd.y;
            a0 = max(a0, min(tyA, tyB));
            a1 = min(a1, max(tyA, tyB));
        }
        if (a0 > a1 || a1 <= EPS_HIT) {
            return false;
        }

        float s0;
        float s1;
        bool hitsSub = IntersectDiskInterval(ro, rd, c2, R2, s0, s1);

        // Up to 2 intervals after subtracting (s0, s1) from [a0, a1]:
        float2 ivs[2];
        int ivCount = 0;
        if (!hitsSub || s1 <= a0 || s0 >= a1) {
            ivs[ivCount++] = float2(a0, a1);
        } else {
            if (s0 > a0) {
                ivs[ivCount++] = float2(a0, min(a1, s0));
            }
            if (s1 < a1) {
                ivs[ivCount++] = float2(max(a0, s1), a1);
            }
        }

        float bestT = 1e9;
        for (int m = 0; m < ivCount; m++) {
            if (ivs[m].x > EPS_HIT && ivs[m].x < bestT) {
                bestT = ivs[m].x;
            } else if (ivs[m].x <= EPS_HIT && ivs[m].y > EPS_HIT && ivs[m].y < bestT) {
                bestT = ivs[m].y;
            }
        }
        if (bestT >= 1e8) {
            return false;
        }

        hitT = bestT;
        float2 hp = ro + rd * hitT;
        if (hitsSub && (abs(hitT - s0) < 1e-3 || abs(hitT - s1) < 1e-3)) {
            // Subtracted concave face: outward normal points INWARD toward c2!
            outwardNormalLocal = -normalize(hp - c2);
        } else if (abs(abs(hp.y) - H) < 2e-3) {
            outwardNormalLocal = float2(0.0, sign(hp.y));
        } else {
            outwardNormalLocal = normalize(hp - c1);
        }
        return true;
    }

    // 3. Biconcave Diverging Lens: Box[-W, W]x[-H, H] \ DiskLeft(-Cx, R) \ DiskRight(+Cx, R)
    if (shape == 3u) {
        float H = el.Scale;
        float R = el.ParamA;
        float waist = el.ParamB;
        float cx = R + waist;
        float halfBoxX = waist + (R - sqrt(max(0.01, R * R - H * H))) + 0.14;

        float bx0 = -1e9;
        float bx1 =  1e9;
        if (abs(rd.x) < 1e-7) {
            if (abs(ro.x) > halfBoxX) return false;
        } else {
            float txA = (-halfBoxX - ro.x) / rd.x;
            float txB = ( halfBoxX - ro.x) / rd.x;
            bx0 = min(txA, txB);
            bx1 = max(txA, txB);
        }
        if (abs(rd.y) < 1e-7) {
            if (abs(ro.y) > H) return false;
        } else {
            float tyA = (-H - ro.y) / rd.y;
            float tyB = ( H - ro.y) / rd.y;
            bx0 = max(bx0, min(tyA, tyB));
            bx1 = min(bx1, max(tyA, tyB));
        }
        if (bx0 > bx1 || bx1 <= EPS_HIT) {
            return false;
        }

        float l0;
        float l1;
        float r0;
        float r1;
        bool hitL = IntersectDiskInterval(ro, rd, float2(-cx, 0.0), R, l0, l1);
        bool hitR = IntersectDiskInterval(ro, rd, float2( cx, 0.0), R, r0, r1);

        // Candidate boundary times inside [bx0, bx1]
        float cands[6] = { bx0, bx1, l0, l1, r0, r1 };
        float bestT = 1e9;
        int bestSrc = -1;
        [unroll]
        for (int k = 0; k < 6; k++) {
            float tc = cands[k];
            if (tc <= EPS_HIT || tc < bx0 - 1e-4 || tc > bx1 + 1e-4 || tc >= bestT) {
                continue;
            }
            if ((k == 2 || k == 3) && !hitL) continue;
            if ((k == 4 || k == 5) && !hitR) continue;

            float2 hp = ro + rd * tc;
            if (abs(hp.x) > halfBoxX + 1e-3 || abs(hp.y) > H + 1e-3) continue;
            bool insideL = dot(hp - float2(-cx, 0.0), hp - float2(-cx, 0.0)) < R * R - 2e-3;
            bool insideR = dot(hp - float2( cx, 0.0), hp - float2( cx, 0.0)) < R * R - 2e-3;
            if (!insideL && !insideR) {
                bestT = tc;
                bestSrc = k;
            }
        }
        if (bestSrc < 0) {
            return false;
        }

        hitT = bestT;
        float2 pHit = ro + rd * hitT;
        if (bestSrc == 2 || bestSrc == 3) {
            outwardNormalLocal = -normalize(pHit - float2(-cx, 0.0));
        } else if (bestSrc == 4 || bestSrc == 5) {
            outwardNormalLocal = -normalize(pHit - float2(cx, 0.0));
        } else if (abs(abs(pHit.y) - H) < abs(abs(pHit.x) - halfBoxX)) {
            outwardNormalLocal = float2(0.0, sign(pHit.y));
        } else {
            outwardNormalLocal = float2(sign(pHit.x), 0.0);
        }
        return true;
    }

    // 4. Cylinder / Spherical Drop (radius = Scale)
    if (shape == 4u) {
        float t0;
        float t1;
        if (!IntersectDiskInterval(ro, rd, float2(0.0, 0.0), el.Scale, t0, t1)) {
            return false;
        }
        if (t1 <= EPS_HIT) {
            return false;
        }
        hitT = (t0 > EPS_HIT) ? t0 : t1;
        outwardNormalLocal = normalize(ro + rd * hitT);
        return true;
    }

    // 5. Sinusoidal Rippled WavePlate: x in [-W, +W + A*sin(k*y + phase)], |y| <= Scale
    if (shape == 5u) {
        float H   = el.Scale;
        float W   = el.ParamA;
        float amp = el.ParamB;
        float kFreq = 2.65;
        float maxW = W + amp + 0.02;

        float tNear = -1e9;
        float tFar  =  1e9;
        if (abs(rd.x) < 1e-7) {
            if (ro.x < -W || ro.x > maxW) return false;
        } else {
            float tx0 = (-W - ro.x) / rd.x;
            float tx1 = (maxW - ro.x) / rd.x;
            tNear = min(tx0, tx1);
            tFar  = max(tx0, tx1);
        }
        if (abs(rd.y) < 1e-7) {
            if (abs(ro.y) > H) return false;
        } else {
            float ty0 = (-H - ro.y) / rd.y;
            float ty1 = ( H - ro.y) / rd.y;
            tNear = max(tNear, min(ty0, ty1));
            tFar  = min(tFar,  max(ty0, ty1));
        }
        if (tNear > tFar || tFar <= EPS_HIT) {
            return false;
        }

        // March 6 sub-intervals across [max(0, tNear), tFar] & Newton-refine exact boundary crossing!
        float startT = max(EPS_HIT, tNear - 0.01);
        const int NSTEP = 6;
        float prevT = startT;
        float2 pPrev = ro + rd * prevT;
        float prevF = max(max(-W - pPrev.x, pPrev.x - (W + amp * sin(kFreq * pPrev.y + el.WavePhase))), abs(pPrev.y) - H);

        for (int s = 1; s <= NSTEP; s++) {
            float curT = lerp(startT, tFar + 0.01, (float)s / (float)NSTEP);
            float2 pCur = ro + rd * curT;
            float curF = max(max(-W - pCur.x, pCur.x - (W + amp * sin(kFreq * pCur.y + el.WavePhase))), abs(pCur.y) - H);
            if (prevF * curF <= 0.0) {
                float lo = prevT;
                float hi = curT;
                float fLo = prevF;
                [unroll]
                for (int it = 0; it < 6; it++) {
                    float mid = 0.5 * (lo + hi);
                    float2 pm = ro + rd * mid;
                    float fm = max(max(-W - pm.x, pm.x - (W + amp * sin(kFreq * pm.y + el.WavePhase))), abs(pm.y) - H);
                    if (fLo * fm <= 0.0) {
                        hi = mid;
                    } else {
                        lo = mid;
                        fLo = fm;
                    }
                }
                float tRoot = 0.5 * (lo + hi);
                if (tRoot > EPS_HIT) {
                    hitT = tRoot;
                    float2 hp = ro + rd * hitT;
                    if (abs(hp.x + W) < 2e-3) {
                        outwardNormalLocal = float2(-1.0, 0.0);
                    } else if (abs(abs(hp.y) - H) < 2e-3) {
                        outwardNormalLocal = float2(0.0, sign(hp.y));
                    } else {
                        float slope = amp * kFreq * cos(kFreq * hp.y + el.WavePhase);
                        outwardNormalLocal = normalize(float2(1.0, -slope));
                    }
                    return true;
                }
            }
            prevT = curT;
            prevF = curF;
        }
        return false;
    }

    // 6. Concave Circular Mirror Arc (radius = Scale, halfAngle = ParamA, arc at +X facing -X!)
    if (shape == 6u) {
        float t0;
        float t1;
        if (!IntersectDiskInterval(ro, rd, float2(0.0, 0.0), el.Scale, t0, t1)) {
            return false;
        }
        float cands[2] = { t0, t1 };
        [unroll]
        for (int k = 0; k < 2; k++) {
            float tc = cands[k];
            if (tc > EPS_HIT) {
                float2 hp = ro + rd * tc;
                float ang = atan2(hp.y, hp.x);
                if (abs(ang) <= el.ParamA) {
                    hitT = tc;
                    outwardNormalLocal = normalize(hp);
                    isMirror = true;
                    return true;
                }
            }
        }
        return false;
    }

    // 7. Monolithic Prism-Coupled Whispering-Gallery Resonator Disk:
    //    Exact CSG union of Disk((0,0), R) and CouplerTab([-0.76R, -0.15R] x [ParamA*R, ParamB*R])!
    if (shape == 7u) {
        float R = el.Scale;
        float bx0 = -0.76 * R;
        float bx1 = -0.15 * R;
        float by0 = el.ParamA * R;
        float by1 = el.ParamB * R;

        float d0 = 0.0;
        float d1 = 0.0;
        bool hasD = IntersectDiskInterval(ro, rd, float2(0.0, 0.0), R, d0, d1);
        float2 nd0 = hasD ? normalize(ro + rd * d0) : float2(1.0, 0.0);
        float2 nd1 = hasD ? normalize(ro + rd * d1) : float2(1.0, 0.0);

        float tx0 = -1e9;
        float tx1 =  1e9;
        float2 nx0 = float2(-1.0, 0.0);
        float2 nx1 = float2( 1.0, 0.0);
        if (abs(rd.x) < 1e-7) {
            if (ro.x < bx0 || ro.x > bx1) {
                tx0 = 1e9;
                tx1 = -1e9;
            }
        } else {
            float tL = (bx0 - ro.x) / rd.x;
            float tR = (bx1 - ro.x) / rd.x;
            if (tL < tR) {
                tx0 = tL;
                nx0 = float2(-1.0, 0.0);
                tx1 = tR;
                nx1 = float2( 1.0, 0.0);
            } else {
                tx0 = tR;
                nx0 = float2( 1.0, 0.0);
                tx1 = tL;
                nx1 = float2(-1.0, 0.0);
            }
        }

        float ty0 = -1e9;
        float ty1 =  1e9;
        float2 ny0 = float2(0.0, -1.0);
        float2 ny1 = float2(0.0,  1.0);
        if (abs(rd.y) < 1e-7) {
            if (ro.y < by0 || ro.y > by1) {
                ty0 = 1e9;
                ty1 = -1e9;
            }
        } else {
            float tB = (by0 - ro.y) / rd.y;
            float tT = (by1 - ro.y) / rd.y;
            if (tB < tT) {
                ty0 = tB;
                ny0 = float2(0.0, -1.0);
                ty1 = tT;
                ny1 = float2(0.0,  1.0);
            } else {
                ty0 = tT;
                ny0 = float2(0.0,  1.0);
                ty1 = tB;
                ny1 = float2(0.0, -1.0);
            }
        }

        float k0 = max(tx0, ty0);
        float k1 = min(tx1, ty1);
        float2 nk0 = (tx0 > ty0) ? nx0 : ny0;
        float2 nk1 = (tx1 < ty1) ? nx1 : ny1;
        bool hasK = k0 <= k1;

        float bestUnionT = 1e9;
        float2 bestUnionN = float2(1.0, 0.0);

        if (hasD && hasK && max(d0, k0) <= min(d1, k1) + 1e-4) {
            float u0 = min(d0, k0);
            float2 nu0 = (d0 < k0) ? nd0 : nk0;
            float u1 = max(d1, k1);
            float2 nu1 = (d1 > k1) ? nd1 : nk1;
            if (u0 > EPS_HIT) {
                bestUnionT = u0;
                bestUnionN = nu0;
            } else if (u1 > EPS_HIT) {
                bestUnionT = u1;
                bestUnionN = nu1;
            }
        } else {
            if (hasD) {
                if (d0 > EPS_HIT && d0 < bestUnionT) {
                    bestUnionT = d0;
                    bestUnionN = nd0;
                } else if (d1 > EPS_HIT && d1 < bestUnionT) {
                    bestUnionT = d1;
                    bestUnionN = nd1;
                }
            }
            if (hasK) {
                if (k0 > EPS_HIT && k0 < bestUnionT) {
                    bestUnionT = k0;
                    bestUnionN = nk0;
                } else if (k1 > EPS_HIT && k1 < bestUnionT) {
                    bestUnionT = k1;
                    bestUnionN = nk1;
                }
            }
        }

        if (bestUnionT < 1e8) {
            hitT = bestUnionT;
            outwardNormalLocal = bestUnionN;
            return true;
        }
        return false;
    }

    return false;
}

// ============================================================================
// 1. Compute Shader: Exact Spectral Photon Tracer (Snell + Fresnel + Cauchy)
// ============================================================================
[numthreads(256, 1, 1)]
void TraceRaysCS(uint3 id : SV_DispatchThreadID) {
    uint rayIdx = id.x;
    if (rayIdx >= RayCount) {
        return;
    }

    // Stratified 2-D quasi-random sampling across (spatial beam u, wavelength lambda)!
    uint numWavelengthStrata = 8u;
    uint spatialIdx = rayIdx / numWavelengthStrata;
    uint waveStratum = rayIdx % numWavelengthStrata;
    uint spatialCount = max(1u, RayCount / numWavelengthStrata);

    uint seed = HashU32(rayIdx * 747796405u + FrameIndex * 2891336453u + 1013904223u);
    float jSpatial = Hash01(seed);
    float jWave    = Hash01(seed ^ 0x9e3779b9u);
    float jAng     = Hash01(seed ^ 0x85ebca6bu);

    float uSpatial = ((float)spatialIdx + jSpatial) / (float)spatialCount; // [0, 1)
    float uWave    = ((float)waveStratum + jWave) / (float)numWavelengthStrata;
    float lambdaNm = lerp(392.0, 702.0, uWave);
    float lambdaUm = lambdaNm * 0.001;
    float invLambda2 = 1.0 / (lambdaUm * lambdaUm);

    // Construct incident ray (ro, rd) according to LightMode
    float2 mainDir = float2(cos(BeamAngle), sin(BeamAngle));
    float2 perpDir = float2(-mainDir.y, mainDir.x);

    float2 ro;
    float2 rd;
    if (LightMode == 2u) {
        // Point lantern diverging fan
        ro = BeamOrigin + perpDir * ((uSpatial * 2.0 - 1.0) * BeamHalfWidth);
        float fan = (uSpatial * 2.0 - 1.0) * BeamSpread + (jAng - 0.5) * 0.004;
        float a = BeamAngle + fan;
        rd = float2(cos(a), sin(a));
    } else if (LightMode == 3u) {
        // Twin narrow collimated beams (upper & lower grazing shafts!)
        float side = (uSpatial < 0.5) ? -1.0 : 1.0;
        float localU = (uSpatial < 0.5) ? (uSpatial * 2.0) : ((uSpatial - 0.5) * 2.0);
        float offset = side * BeamHalfWidth + (localU * 2.0 - 1.0) * 0.16;
        ro = BeamOrigin + perpDir * offset;
        float a = BeamAngle + (jAng - 0.5) * BeamSpread;
        rd = float2(cos(a), sin(a));
    } else {
        // Collimated slit or wide parallel sheet
        float offset = (uSpatial * 2.0 - 1.0) * BeamHalfWidth;
        ro = BeamOrigin + perpDir * offset;
        float a = BeamAngle + (jAng - 0.5) * BeamSpread;
        rd = float2(cos(a), sin(a));
    }

    // Exact pixel-cross-section flux calibration:
    //   - Wide parallel sheets stay at a whisper-quiet darkroom mist level (HDR Y ~ 0.022)
    //     so caustic folds (15x-30x compression) and cusps (50x-120x) leap out against velvet black!
    //   - Narrow collimated slits shine crisply (HDR Y ~ 0.34) so their 8x-dispersed rainbow
    //     ribbons and whispering-gallery plumes retain vivid spectral saturation!
    float pxPerUnit = Resolution.y / max(0.5, 2.0 * WorldHalfExtent.y);
    float effWidthWorld = (LightMode == 3u)
        ? 0.56
        : ((LightMode == 2u) ? max(0.50, 5.0 * BeamSpread) : max(0.18, 2.0 * BeamHalfWidth));
    float crossSectionPx = effWidthWorld * pxPerUnit;
    float targetSheetY = lerp(0.32, 0.015, saturate((effWidthWorld - 0.34) / 1.55));
    float segHalfWidthPx = 1.22;
    float perRayScale = (targetSheetY * Radiance * crossSectionPx) / max(1.0, (float)RayCount * 0.88 * segHalfWidthPx);

    float3 spectralXyz = WavelengthToCieXyz(lambdaNm) * perRayScale;
    // Unpolarized natural light starts with equal s- and p-polarized power (0.5, 0.5)
    float2 throughputSP = float2(0.5, 0.5);
    bool touchedOptic = false;

    uint baseSlot = rayIdx * MAX_BOUNCES;

    for (uint b = 0u; b < MAX_BOUNCES; b++) {
        float totalPower = throughputSP.x + throughputSP.y;
        if (totalPower < 0.0015) {
            RaySegsUav[baseSlot + b].P0P1 = float4(0.0, 0.0, 0.0, 0.0);
            RaySegsUav[baseSlot + b].ColorWidth = float4(0.0, 0.0, 0.0, 0.0);
            continue;
        }

        // Find nearest optical element hit
        float bestT = 26.0;
        uint hitElem = 0xffffffffu;
        float2 bestNormalWorld = float2(1.0, 0.0);
        bool bestIsMirror = false;

        for (uint e = 0u; e < ElementCount; e++) {
            OpticElement el = Elements[e];
            float2 lRo = WorldToLocalPt(ro, el);
            float2 lRd = WorldToLocalDir(rd, el);

            // Fast bounding-circle reject
            float boundR = (el.Shape == 6u) ? (el.Scale * 1.05) : (el.Scale * 1.48 + 0.5);
            float proj = dot(lRo, lRd);
            if (dot(lRo, lRo) - proj * proj > boundR * boundR) {
                continue;
            }

            float tCand;
            float2 nLoc;
            bool isMir;
            if (IntersectElementLocal(el, lRo, lRd, tCand, nLoc, isMir) && tCand < bestT) {
                bestT = tCand;
                hitElem = e;
                bestNormalWorld = normalize(LocalToWorldDir(nLoc, el));
                bestIsMirror = isMir;
            }
        }

        float2 endPt = ro + rd * bestT;
        float visScale = touchedOptic ? 1.0 : 0.14;
        float segWidth = touchedOptic ? segHalfWidthPx : 1.05;

        RaySegsUav[baseSlot + b].P0P1 = float4(ro, endPt);
        RaySegsUav[baseSlot + b].ColorWidth = float4(spectralXyz * (totalPower * visScale), segWidth);

        if (hitElem == 0xffffffffu) {
            // Ray exited into the dark room — zero out remaining bounce slots!
            for (uint rem = b + 1u; rem < MAX_BOUNCES; rem++) {
                RaySegsUav[baseSlot + rem].P0P1 = float4(0.0, 0.0, 0.0, 0.0);
                RaySegsUav[baseSlot + rem].ColorWidth = float4(0.0, 0.0, 0.0, 0.0);
            }
            break;
        }

        touchedOptic = true;
        ro = endPt;

        if (bestIsMirror) {
            float2 nFace = (dot(rd, bestNormalWorld) < 0.0) ? bestNormalWorld : -bestNormalWorld;
            rd = normalize(rd - 2.0 * dot(rd, nFace) * nFace);
            throughputSP *= 0.96;
            continue;
        }

        // Dielectric Cauchy dispersion: n(lambda) = A + B / lambda_um^2
        OpticElement hitEl = Elements[hitElem];
        float nGlass = max(1.05, hitEl.CauchyA + hitEl.CauchyB * invLambda2);

        bool entering = dot(rd, bestNormalWorld) < 0.0;
        float2 N = entering ? bestNormalWorld : -bestNormalWorld;
        float n1 = entering ? 1.0 : nGlass;
        float n2 = entering ? nGlass : 1.0;
        float eta = n1 / n2;

        float cosI = saturate(-dot(rd, N));
        float sin2T = eta * eta * (1.0 - cosI * cosI);

        if (sin2T >= 1.0) {
            // Exact Total Internal Reflection!
            rd = normalize(rd + 2.0 * cosI * N);
            throughputSP *= 0.985;
        } else {
            float cosT = sqrt(max(0.0, 1.0 - sin2T));
            float rs = (n1 * cosI - n2 * cosT) / max(1e-6, n1 * cosI + n2 * cosT);
            float rp = (n1 * cosT - n2 * cosI) / max(1e-6, n1 * cosT + n2 * cosI);
            float Rs = rs * rs;
            float Rp = rp * rp;
            float fresnelAvg = (throughputSP.x * Rs + throughputSP.y * Rp) / max(1e-8, totalPower);

            // Unbiased polarization-preserving Russian-roulette split
            float pRefl = clamp(sqrt(fresnelAvg) * 0.85, 0.20, 0.86);
            seed = HashU32(seed + b * 1664525u);
            float uChoice = Hash01(seed);

            if (uChoice < pRefl) {
                rd = normalize(rd + 2.0 * cosI * N);
                throughputSP *= (float2(Rs, Rp) / pRefl) * 0.994;
            } else {
                rd = normalize(eta * rd + (eta * cosI - cosT) * N);
                throughputSP *= (float2(1.0 - Rs, 1.0 - Rp) / (1.0 - pRefl)) * 0.994;
            }
        }
    }
}

// ============================================================================
// 2. Anti-Aliased Spectral Photon-Beam Rasterizer (BeamVS / BeamPS)
// ============================================================================
struct BeamVSOut {
    float4 Pos   : SV_Position;
    float2 Local : TEXCOORD0;
    float3 Color : TEXCOORD1;
};

static const float2 BeamQuad[6] = {
    float2(0.0, -1.0),
    float2(1.0, -1.0),
    float2(1.0,  1.0),
    float2(0.0, -1.0),
    float2(1.0,  1.0),
    float2(0.0,  1.0),
};

BeamVSOut BeamVS(uint vid : SV_VertexID) {
    BeamVSOut o = (BeamVSOut)0;
    uint segIdx = vid / 6u;
    uint corner = vid % 6u;

    RaySeg seg = RaySegsSrv[segIdx];
    float halfWidthPx = seg.ColorWidth.w;
    if (halfWidthPx <= 0.01) {
        return o;
    }

    float2 p0 = seg.P0P1.xy;
    float2 p1 = seg.P0P1.zw;
    float2 ndc0 = p0 / WorldHalfExtent;
    float2 ndc1 = p1 / WorldHalfExtent;

    float2 px0 = ndc0 * 0.5 * Resolution;
    float2 px1 = ndc1 * 0.5 * Resolution;
    float2 dPx = px1 - px0;
    float lenPx = length(dPx);
    if (lenPx < 0.05) {
        return o;
    }

    float2 dirPx = dPx / lenPx;
    float2 perpPx = float2(-dirPx.y, dirPx.x);
    float2 qc = BeamQuad[corner];

    float2 ptNdc = lerp(ndc0, ndc1, qc.x) + (perpPx * (qc.y * halfWidthPx * 2.0)) / max(Resolution, float2(1.0, 1.0));
    o.Pos = float4(ptNdc, 0.0, 1.0);
    o.Local = qc;
    o.Color = seg.ColorWidth.rgb;
    return o;
}

float4 BeamPS(BeamVSOut i) : SV_Target {
    float d = abs(i.Local.y);
    float profile = exp(-d * d * 3.8);
    return float4(i.Color * profile, 1.0);
}

// ============================================================================
// 3. Fullscreen Passes: Temporal Accumulation, Crystal Glass Overlay & Tonemap
// ============================================================================
Texture2D<float4> TexA    : register(t0);
Texture2D<float4> TexB    : register(t1);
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

// Blends fresh spectral frame (TexA) into persistent accumulation history (TexB)
float4 TemporalAccumPS(FullVSOut i) : SV_Target {
    float3 fresh = TexA.Sample(LinSamp, i.UV).rgb;
    float3 hist  = TexB.Sample(LinSamp, i.UV).rgb;
    float3 accum = lerp(hist, fresh, saturate(TemporalBlend));
    return float4(accum, 1.0);
}

// Exact analytical signed distance for crisp fwidth crystal silhouettes & subtle body sheen!
float EvalElementSdf(OpticElement el, float2 worldPt) {
    float2 p = WorldToLocalPt(worldPt, el);
    uint shape = el.Shape;

    if (shape == 0u) {
        // Equilateral prism
        float halfIn = 0.52 * el.Scale;
        float d0 = dot(p, float2( 0.8660254, 0.5)) - halfIn;
        float d1 = dot(p, float2(-0.8660254, 0.5)) - halfIn;
        float d2 = -p.y - halfIn;
        return max(max(d0, d1), d2);
    }
    if (shape == 1u) {
        float H = el.Scale;
        float R = el.ParamA;
        float W = el.ParamB;
        float cx = max(0.05, R - W);
        float d1 = length(p - float2( cx, 0.0)) - R;
        float d2 = length(p - float2(-cx, 0.0)) - R;
        return max(max(d1, d2), abs(p.y) - H);
    }
    if (shape == 2u) {
        float H  = el.Scale;
        float R1 = el.ParamA;
        float R2 = el.ParamB;
        float dOuter = length(p - float2(R1 - 0.52, 0.0)) - R1;
        float dSub   = length(p - float2(R2 + 0.12, 0.0)) - R2;
        return max(max(dOuter, -dSub), abs(p.y) - H);
    }
    if (shape == 3u) {
        float H = el.Scale;
        float R = el.ParamA;
        float waist = el.ParamB;
        float cx = R + waist;
        float halfBoxX = waist + (R - sqrt(max(0.01, R * R - H * H))) + 0.14;
        float dBox = max(abs(p.x) - halfBoxX, abs(p.y) - H);
        float dL = length(p - float2(-cx, 0.0)) - R;
        float dR = length(p - float2( cx, 0.0)) - R;
        return max(dBox, -min(dL, dR));
    }
    if (shape == 4u) {
        return length(p) - el.Scale;
    }
    if (shape == 5u) {
        float H = el.Scale;
        float W = el.ParamA;
        float amp = el.ParamB;
        float rightWave = W + amp * sin(2.65 * p.y + el.WavePhase);
        return max(max(-W - p.x, p.x - rightWave), abs(p.y) - H);
    }
    if (shape == 6u) {
        // Thin front-surface silvered mirror arc
        float r = length(p);
        float ang = atan2(p.y, p.x);
        if (abs(ang) <= el.ParamA) {
            return abs(r - el.Scale) - 0.032;
        }
        float2 endA = float2(cos(el.ParamA), sin(el.ParamA)) * el.Scale;
        float2 endB = float2(cos(-el.ParamA), sin(-el.ParamA)) * el.Scale;
        return min(length(p - endA), length(p - endB)) - 0.032;
    }
    if (shape == 7u) {
        float R = el.Scale;
        float dDisk = length(p) - R;
        float2 bMin = float2(-0.76 * R, el.ParamA * R);
        float2 bMax = float2(-0.15 * R, el.ParamB * R);
        float2 bCenter = 0.5 * (bMin + bMax);
        float2 bHalf = 0.5 * (bMax - bMin);
        float2 q = abs(p - bCenter) - bHalf;
        float dBox = length(max(q, 0.0)) + min(max(q.x, q.y), 0.0);
        return min(dDisk, dBox);
    }
    return 1e5;
}

float4 GlassOverlayPS(FullVSOut i) : SV_Target {
    if (GlassVisibility <= 0.001) {
        return float4(0.0, 0.0, 0.0, 0.0);
    }

    float2 ndc = float2(i.UV.x * 2.0 - 1.0, 1.0 - i.UV.y * 2.0);
    float2 wp = ndc * WorldHalfExtent;

    float3 rgb = float3(0.0, 0.0, 0.0);
    for (uint e = 0u; e < ElementCount; e++) {
        OpticElement el = Elements[e];
        float d = EvalElementSdf(el, wp);
        float fw = max(fwidth(d), 0.006);

        // 1. Hair-fine polished optical glass silhouette
        float dn = d / (fw * 1.10);
        float rim = exp(-dn * dn);
        // 2. Whisper-subtle internal bevel glow just inside the polished edge (d < 0)
        float bevel = (d < 0.0) ? exp(d / (fw * 5.5)) * 0.022 : 0.0;
        // 3. Minimal interior crystal presence (0.35% against #000000)
        float body = (d < 0.0) ? 0.0035 : 0.0;

        bool isFlint = el.CauchyB > 0.012;
        bool isMirror = el.Shape == 6u;
        float3 tint = isMirror
            ? float3(0.86, 0.89, 0.95)
            : (isFlint ? float3(0.66, 0.78, 0.96) : float3(0.84, 0.91, 0.96));

        float rimGain = (isMirror ? 0.30 : 0.15) * (1.0 + 0.90 * el.HoverState);
        rgb += tint * ((rim * rimGain + bevel + body) * GlassVisibility);
    }

    return float4(LinearRgbToCieXyz(rgb), 1.0);
}

float4 BrightPS(FullVSOut i) : SV_Target {
    float3 xyz = TexA.Sample(LinSamp, i.UV).rgb;
    float lumY = xyz.y;
    // Bloom activates ONLY around genuine caustic folds and focal cusps (Y > 0.85)!
    float knee = smoothstep(0.85, 3.60, lumY);
    return float4(xyz * (knee * 0.38), 1.0);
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
    TexA.GetDimensions(w, h);
    float2 texel = 1.0 / max(float2(w, h), float2(1.0, 1.0));
    float3 sum = TexA.Sample(LinSamp, i.UV).rgb * BlurWeights[0];
    [unroll]
    for (int k = 1; k < 5; k++) {
        float2 off = float2(texel.x * (float)k * 1.65, 0.0);
        sum += TexA.Sample(LinSamp, i.UV + off).rgb * BlurWeights[k];
        sum += TexA.Sample(LinSamp, i.UV - off).rgb * BlurWeights[k];
    }
    return float4(sum, 1.0);
}

float4 BlurVPS(FullVSOut i) : SV_Target {
    uint w;
    uint h;
    TexA.GetDimensions(w, h);
    float2 texel = 1.0 / max(float2(w, h), float2(1.0, 1.0));
    float3 sum = TexA.Sample(LinSamp, i.UV).rgb * BlurWeights[0];
    [unroll]
    for (int k = 1; k < 5; k++) {
        float2 off = float2(0.0, texel.y * (float)k * 1.65);
        sum += TexA.Sample(LinSamp, i.UV + off).rgb * BlurWeights[k];
        sum += TexA.Sample(LinSamp, i.UV - off).rgb * BlurWeights[k];
    }
    return float4(sum, 1.0);
}

float3 LinearToSrgbExact(float3 lin) {
    float3 lo = lin * 12.92;
    float3 hi = 1.055 * pow(max(lin, 1e-7), 1.0 / 2.4) - 0.055;
    return float3(
        (lin.r <= 0.0031308) ? lo.r : hi.r,
        (lin.g <= 0.0031308) ? lo.g : hi.g,
        (lin.b <= 0.0031308) ? lo.b : hi.b);
}

// CIE 1931 XYZ -> Linear sRGB with constant-luminance hue-preserving gamut compression,
// true IEC 61966-2-1 linear toe (preserving deep velvet darkroom air!), and a strictly
// bounded highlight shoulder so caustics never blow out into flat white!
float4 TonemapPS(FullVSOut i) : SV_Target {
    float3 xyzAccum = TexA.Sample(LinSamp, i.UV).rgb;
    float3 xyzBloom = TexB.Sample(LinSamp, i.UV).rgb;
    float3 xyz = max(float3(0.0, 0.0, 0.0), (xyzAccum + xyzBloom * BloomStrength) * Exposure);

    float3 rgb = CieXyzToLinearRgb(xyz);

    // Constant-luminance hue-preserving gamut compression for ultra-pure spectral violet/cyan
    float lum = max(0.0, xyz.y);
    float minC = min(rgb.r, min(rgb.g, rgb.b));
    if (minC < 0.0 && lum > 1e-6) {
        float tGamut = lum / (lum - minC);
        rgb = lum + (rgb - lum) * tGamut;
    }
    rgb = max(rgb, float3(0.0, 0.0, 0.0));

    // Strictly bounded exponential shoulder (< 1.0 everywhere) + singularity core glow
    float peak = max(rgb.r, max(rgb.g, rgb.b));
    if (peak > 1e-6) {
        float mapped = 1.0 - exp(-peak * 1.15);
        // Subtle darkroom contrast toe: keeps unconverged mist quiet while boosting caustics!
        mapped *= lerp(0.55, 1.0, smoothstep(0.008, 0.14, peak));
        float3 chromaPreserved = rgb * (mapped / peak);
        float singularity = smoothstep(2.4, 10.5, peak);
        rgb = lerp(chromaPreserved, float3(mapped, mapped * 0.992, mapped * 0.975), singularity * 0.72);
    }

    rgb = saturate(rgb);
    return float4(LinearToSrgbExact(rgb), 1.0);
}
";
}
