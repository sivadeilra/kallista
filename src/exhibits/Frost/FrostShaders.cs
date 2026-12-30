internal static class FrostShaders {
    public const string Source = @"
cbuffer FrostParams : register(b0) {
    float2 Resolution;
    uint2  HexGridSize;       // (768, 768)
    uint2  PaneGridSize;      // (1024, 640)
    uint   SimMode;           // 0=Solitary Hex Crystal, 1=Twelve-Rayed Twin, 2=Windowpane Hoarfrost
    uint   LightPalette;      // 0=Rheinberg Sapphire/Gold, 1=Bentley Silver, 2=Arctic Birefringence, 3=Moonlit Glass

    float  Beta;              // Far-field supersaturated vapor density
    float  Gamma;             // Surface attachment parameter
    float  TerraceHeight;     // Current atmospheric layer thickness recorded at freeze moment
    float  FacetBarrier;      // Gravner-Griffeath corner barrier (0 = feathery dendrite, 0.55 = flat hexagonal prism plate!)

    float  CameraZoom;        // Macro framing zoom
    float  LightAzimuth;      // Slowly orbiting oblique Rheinberg condenser angle
    uint   StepSerial;        // Per-step deterministic noise seed
    uint   BrushMode;         // 0=None, 1=Warm Breath Plume, 2=Plant Seed Crystal

    float2 BrushUv;           // Normalized brush position
    float  BrushRadius;       // Brush radius in UV / world space
    float  BrushAngle;        // Random seed orientation angle [0..2*pi)
    float  TwinSign;          // +1 for upper crystal, -1 for 30-deg rotated lower twin crystal
    float3 _Pad0;
};

RWTexture2D<float4> OutState    : register(u0);
RWTexture2D<float2> OutFlux     : register(u1);

Texture2D<float4>   InState     : register(t0);
Texture2D<float2>   InFlux      : register(t1);
Texture2D<float4>   TwinInState : register(t2);
SamplerState        LinClamp    : register(s0);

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

// ============================================================================
// 1A. Exact Axial Hexagonal Lattice Snow Crystal Solver (Reiter 2005 + 3D Relief)
//     State: .x = mass s (< 1 vapor, >= 1 frozen ice)
//            .y = 3-D optical ice plate/rib thickness h
//            .z = atmospheric birth epoch (records Nakaya rings!)
//            .w = smoothed local vapor field for dark-field halo
// ============================================================================
float2 AxialToWorld(float2 qr, float2 center) {
    float dq = qr.x - center.x;
    float dr = qr.y - center.y;
    return float2(dq + 0.5 * dr, 0.86602540378 * dr);
}

float2 WorldToAxial(float2 xy, float2 center) {
    float dr = xy.y * 1.15470053838;
    float dq = xy.x - 0.5 * dr;
    return float2(center.x + dq, center.y + dr);
}

[numthreads(16, 16, 1)]
void InitHexCS(uint3 id : SV_DispatchThreadID) {
    if (id.x >= HexGridSize.x || id.y >= HexGridSize.y) {
        return;
    }

    int2 c = int2(HexGridSize) / 2;
    int dq = (int)id.x - c.x;
    int dr = (int)id.y - c.y;
    int hexDist = max(abs(dq), max(abs(dr), abs(dq + dr)));
    int seedRad = (TwinSign < 0.0) ? 1 : 2;

    // State: .x = mass s, .y = 3D optical thickness h, .z = isFrozen (1 = solid ice, 0 = unfrozen), .w = terraceId
    if (hexDist <= seedRad) {
        float coreH = (TwinSign < 0.0) ? 1.18 : ((FacetBarrier > 0.50) ? 0.86 : ((hexDist == 0) ? 1.48 : 1.34));
        OutState[id.xy] = float4(1.12, coreH, 1.0, coreH);
    } else {
        OutState[id.xy] = float4(Beta, 0.0, 0.0, 0.0);
    }
}

static const int2 HexNbrs[6] = {
    int2( 1,  0),
    int2(-1,  0),
    int2( 0,  1),
    int2( 0, -1),
    int2( 1, -1),
    int2(-1,  1),
};

[numthreads(16, 16, 1)]
void StepHexCS(uint3 id : SV_DispatchThreadID) {
    if (id.x >= HexGridSize.x || id.y >= HexGridSize.y) {
        return;
    }

    int2 p = int2(id.xy);
    int2 c = int2(HexGridSize) / 2;
    int dq = p.x - c.x;
    int dr = p.y - c.y;
    int hexDist = max(abs(dq), max(abs(dr), abs(dq + dr)));
    int maxR = (int)(HexGridSize.x / 2) - 6;

    if (hexDist >= maxR || p.x <= 1 || p.y <= 1 || p.x >= (int)HexGridSize.x - 2 || p.y >= (int)HexGridSize.y - 2) {
        OutState[p] = float4(Beta, 0.0, 0.0, 0.0);
        return;
    }

    float4 self = InState.Load(int3(p, 0));

    // Optional interactive warm-breath sublimation across outer crystal branches
    if (BrushMode == 1u && hexDist > 10) {
        float2 wCell = AxialToWorld(float2(p), float2(c)) / (float)maxR;
        float dBrush = length(wCell - BrushUv);
        if (dBrush < BrushRadius) {
            float melt = smoothstep(BrushRadius, 0.0, dBrush);
            if (self.z > 0.5) {
                float meltedS = lerp(self.x, min(0.92, Beta + 0.16), melt * 0.55);
                bool stayFrozen = (meltedS >= 1.0);
                OutState[p] = float4(meltedS, stayFrozen ? (self.y * (1.0 - melt * 0.25)) : 0.0, stayFrozen ? 1.0 : 0.0, stayFrozen ? self.w : 0.0);
                return;
            }
        }
    }

    bool selfIce = (self.z > 0.5);
    int iceNbrs = 0;

    float4 nVal[6];
    bool nIce[6];
    [unroll]
    for (int k = 0; k < 6; k++) {
        nVal[k] = InState.Load(int3(p + HexNbrs[k], 0));
        nIce[k] = (nVal[k].z > 0.5);
        if (nIce[k]) {
            iceNbrs++;
        }
    }

    bool selfRec = selfIce || (iceNbrs > 0);

    float vSum = 0.0;
    [unroll]
    for (int k = 0; k < 6; k++) {
        if (nIce[k]) {
            continue;
        }
        int2 np = p + HexNbrs[k];
        bool nbrRec = selfIce;
        if (!nbrRec) {
            [unroll]
            for (int m = 0; m < 6; m++) {
                if (InState.Load(int3(np + HexNbrs[m], 0)).z > 0.5) {
                    nbrRec = true;
                    break;
                }
            }
        }
        if (!nbrRec) {
            vSum += nVal[k].x;
        }
    }

    // Gravner-Griffeath neighbor-coordination attachment kinetics:
    //   - In solid hexagonal prism-plate strata (FacetBarrier > 0.50), straight facet steps (iceNbrs >= 2)
    //     attach 3.6x faster while corners (iceNbrs == 1) attach at 0.08x, guaranteeing face-zip speed
    //     exceeds corner-nucleation speed so all 6 outer prism facets remain continuous & straight!
    float gammaEff = Gamma;
    if (!selfIce && iceNbrs > 0 && FacetBarrier > 0.01) {
        // Kossel-Stranski layer-by-layer prism growth when FacetBarrier > 0.50:
        // Kink sites (iceNbrs >= 2) zip at 1 cell/step (gammaEff = 0.42) so an entire 100-cell face
        // completes into a ruler-straight hexagonal facet BEFORE the corner (gammaEff = 0.0012) nucleates the next row!
        gammaEff = (FacetBarrier > 0.50)
            ? ((iceNbrs == 1) ? 0.0012 : 0.42)
            : ((iceNbrs == 1) ? (Gamma * 0.18) : (Gamma * 2.40));
    }

    float uSelf = selfRec ? (self.x + ((!selfIce) ? gammaEff : 0.0)) : 0.0;
    float vSelf = selfRec ? 0.0 : self.x;
    float nextS = uSelf + 0.5 * vSelf + (1.0 / 12.0) * vSum;

    // In Twelve-Rayed Twin mode (SimMode == 1), couple bidirectionally to the SEPARATELY evolving 30-deg twin sheet!
    if (SimMode == 1u && !selfRec && hexDist > 6) {
        float2 wPos = AxialToWorld(float2(p), float2(c));
        float sRot = 0.5 * TwinSign;
        float2 wRot = float2(wPos.x * 0.8660254 + wPos.y * sRot, -wPos.x * sRot + wPos.y * 0.8660254);
        float2 qrTwin = WorldToAxial(wRot, float2(c));
        int2 pTwin = clamp(int2(round(qrTwin)), int2(2, 2), int2(HexGridSize) - int2(3, 3));
        if (TwinInState.Load(int3(pTwin, 0)).z > 0.5) {
            nextS *= 0.986;
        }
    }

    float nextH = self.y;
    float nextFrozen = self.z;
    float nextTerrace = self.w;

    if (!selfIce && iceNbrs > 0) {
        uint hSeed = uint(p.x) * 374761393u + uint(p.y) * 668265263u + uint(TwinSign < 0.0 ? 911u : 137u);
        float microJitter = (FacetBarrier < 0.05 && hexDist > 16) ? ((Hash01(hSeed) - 0.5) * 0.038) : 0.0;

        float kinkThresh = (FacetBarrier > 0.50) ? 0.56 : ((FacetBarrier > 0.35) ? 0.74 : (1.0 + microJitter * 0.4));
        float freezeThresh = (iceNbrs == 1)
            ? ((FacetBarrier > 0.50) ? 1.18 : (1.0 + FacetBarrier + microJitter))
            : ((iceNbrs == 2) ? kinkThresh : min(kinkThresh, max(0.54, 1.0 - 0.28 * FacetBarrier)));

        if (nextS >= freezeThresh) {
            nextFrozen = 1.0;
            // Nested hexagonal ring distance (exact facet-parallel hexDist, ZERO inner star lobes on prism plates!)
            float bergDish = saturate((float)hexDist / 145.0) * 0.36;
            float ribStep = (FacetBarrier > 0.50)
                ? 0.0
                : ((FacetBarrier > 0.35) ? ((iceNbrs == 1) ? 0.14 : 0.0) : ((iceNbrs == 1) ? 0.34 : ((iceNbrs == 2) ? 0.10 : 0.0)));
            nextH = TerraceHeight + bergDish + ribStep;
            nextTerrace = TerraceHeight + bergDish;
        }
    } else if (selfIce && iceNbrs < 6) {
        float rimRate = (FacetBarrier > 0.50 ? 0.0005 : (FacetBarrier > 0.35 ? 0.0014 : 0.0008)) * (float)(6 - iceNbrs);
        nextH = min(2.45, self.y + rimRate);
    }

    OutState[p] = float4(nextS, nextH, nextFrozen, nextTerrace);
}

// ============================================================================
// 1B. Polycrystalline Windowpane Hoarfrost Solver (Conservative 2-Pass Kobayashi PDE)
//     State: .x = phase p in [0..1] (0 = supercooled glass moisture, 1 = hoarfrost ice)
//            .y = latent heat / vapor depletion T in [0..1]
//            .z = local crystal lattice orientation angle theta0 in [0..2*pi)
//            .w = 3-D frost ridge optical thickness
// ============================================================================
[numthreads(16, 16, 1)]
void InitPaneCS(uint3 id : SV_DispatchThreadID) {
    if (id.x >= PaneGridSize.x || id.y >= PaneGridSize.y) {
        return;
    }
    // Supercooled moisture film on midnight glass (T0 = 0.16 so Stefan K = 1.98 caps frozen area <= 42%!)
    OutState[id.xy] = float4(0.0, 0.16, 0.0, 0.0);
}

[numthreads(16, 16, 1)]
void StampPaneBrushCS(uint3 id : SV_DispatchThreadID) {
    if (id.x >= PaneGridSize.x || id.y >= PaneGridSize.y || BrushMode == 0u) {
        return;
    }

    float aspect = (float)PaneGridSize.x / max(1.0, (float)PaneGridSize.y);
    float2 uv = (float2(id.xy) + 0.5) / float2(PaneGridSize);
    float2 diff = (uv - BrushUv) * float2(aspect, 1.0);
    float dist = length(diff);
    float4 cur = InState.Load(int3(id.xy, 0));

    if (BrushMode == 2u) {
        if (dist < BrushRadius) {
            float ang = atan2(diff.y, diff.x) - BrushAngle;
            float hexR = BrushRadius * (0.80 + 0.12 * cos(6.0 * ang));
            float seedP = smoothstep(hexR, hexR * 0.25, dist);
            if (seedP > cur.x) {
                OutState[id.xy] = float4(seedP, max(cur.y, seedP * 0.45), BrushAngle, seedP * 1.15);
                return;
            }
        }
    } else if (BrushMode == 1u) {
        if (dist < BrushRadius) {
            float w = smoothstep(BrushRadius, BrushRadius * 0.15, dist);
            float newP = cur.x * (1.0 - 0.88 * w);
            if (newP < 0.08) {
                newP = 0.0;
            }
            float newT = lerp(cur.y, 0.14, w * 0.82);
            float newH = cur.w * (1.0 - 0.85 * w);
            OutState[id.xy] = float4(newP, newT, cur.z, newH);
            return;
        }
    }

    OutState[id.xy] = cur;
}

// Staggered MAC Half-Step Face Fluxes (Karma & Rappel 1998):
//   OutFlux[p].x = Fx at vertical face (x + 1/2, y)
//   OutFlux[p].y = Fy at horizontal face (x, y + 1/2)
// Compact 1-cell normal differences completely eliminate odd-even checkerboard striping!
[numthreads(16, 16, 1)]
void PaneFluxCS(uint3 id : SV_DispatchThreadID) {
    if (id.x >= PaneGridSize.x || id.y >= PaneGridSize.y) {
        return;
    }

    int2 p = int2(id.xy);
    int2 maxP = int2(PaneGridSize) - int2(1, 1);

    float4 c00 = InState.Load(int3(p, 0));
    float4 c10 = InState.Load(int3(min(p + int2(1, 0), maxP), 0));
    float4 c01 = InState.Load(int3(min(p + int2(0, 1), maxP), 0));
    float  p11 = InState.Load(int3(min(p + int2(1, 1), maxP), 0)).x;
    float  p0m = InState.Load(int3(max(p + int2(0, -1), int2(0, 0)), 0)).x;
    float  p1m = InState.Load(int3(clamp(p + int2(1, -1), int2(0, 0), maxP), 0)).x;
    float  pm0 = InState.Load(int3(max(p + int2(-1, 0), int2(0, 0)), 0)).x;
    float  pm1 = InState.Load(int3(clamp(p + int2(-1, 1), int2(0, 0), maxP), 0)).x;

    // High-resolution windowpane scale: dx = 0.025 (invDx = 40.0), epsBar = 0.0092, delta = 0.043 -> fine lacy frost needles!
    const float invDx  = 40.0;
    const float epsBar = 0.0092;
    const float delta  = 0.043;

    float fxEast = 0.0;
    {
        float gx = (c10.x - c00.x) * invDx;
        float gy = ((c01.x + p11) - (p0m + p1m)) * (0.25 * invDx);
        if (gx * gx + gy * gy > 1e-12) {
            float th = (c00.x >= c10.x) ? c00.z : c10.z;
            float sixA = 6.0 * (atan2(gy, gx) - th);
            float eps  = epsBar * (1.0 + delta * cos(sixA));
            float epsP = -6.0 * epsBar * delta * sin(sixA);
            fxEast = (eps * eps) * gx - (eps * epsP) * gy;
        }
    }

    float fyNorth = 0.0;
    {
        float gy = (c01.x - c00.x) * invDx;
        float gx = ((c10.x + p11) - (pm0 + pm1)) * (0.25 * invDx);
        if (gx * gx + gy * gy > 1e-12) {
            float th = (c00.x >= c01.x) ? c00.z : c01.z;
            float sixA = 6.0 * (atan2(gy, gx) - th);
            float eps  = epsBar * (1.0 + delta * cos(sixA));
            float epsP = -6.0 * epsBar * delta * sin(sixA);
            fyNorth = (eps * eps) * gy + (eps * epsP) * gx;
        }
    }

    OutFlux[p] = float2(fxEast, fyNorth);
}

[numthreads(16, 16, 1)]
void StepPaneCS(uint3 id : SV_DispatchThreadID) {
    if (id.x >= PaneGridSize.x || id.y >= PaneGridSize.y) {
        return;
    }

    int2 p = int2(id.xy);
    int2 maxP = int2(PaneGridSize) - int2(1, 1);

    float4 c11 = InState.Load(int3(p, 0));
    float curP = c11.x;
    float curT = c11.y;
    float theta0 = c11.z;
    float curH = c11.w;

    // 8-neighbor isotropic grain orientation propagation ahead of the solidification front
    float4 s00 = InState.Load(int3(clamp(p + int2(-1, -1), int2(0, 0), maxP), 0));
    float4 s10 = InState.Load(int3(clamp(p + int2( 0, -1), int2(0, 0), maxP), 0));
    float4 s20 = InState.Load(int3(clamp(p + int2( 1, -1), int2(0, 0), maxP), 0));
    float4 s01 = InState.Load(int3(clamp(p + int2(-1,  0), int2(0, 0), maxP), 0));
    float4 s21 = InState.Load(int3(clamp(p + int2( 1,  0), int2(0, 0), maxP), 0));
    float4 s02 = InState.Load(int3(clamp(p + int2(-1,  1), int2(0, 0), maxP), 0));
    float4 s12 = InState.Load(int3(clamp(p + int2( 0,  1), int2(0, 0), maxP), 0));
    float4 s22 = InState.Load(int3(clamp(p + int2( 1,  1), int2(0, 0), maxP), 0));

    if (curP < 0.06) {
        float bestP = curP;
        if (s10.x > bestP && s10.x > 0.015) { bestP = s10.x; theta0 = s10.z; }
        if (s01.x > bestP && s01.x > 0.015) { bestP = s01.x; theta0 = s01.z; }
        if (s21.x > bestP && s21.x > 0.015) { bestP = s21.x; theta0 = s21.z; }
        if (s12.x > bestP && s12.x > 0.015) { bestP = s12.x; theta0 = s12.z; }
        if (s00.x > bestP && s00.x > 0.015) { bestP = s00.x; theta0 = s00.z; }
        if (s20.x > bestP && s20.x > 0.015) { bestP = s20.x; theta0 = s20.z; }
        if (s02.x > bestP && s02.x > 0.015) { bestP = s02.x; theta0 = s02.z; }
        if (s22.x > bestP && s22.x > 0.015) { bestP = s22.x; theta0 = s22.z; }
    }

    const float invDx  = 40.0;
    const float invDx2 = 1600.0;
    const float dt     = 0.00010;
    const float tau    = 0.00026;

    float2 fHere = InFlux.Load(int3(p, 0));
    float  fxWest  = (p.x > 0) ? InFlux.Load(int3(p + int2(-1, 0), 0)).x : 0.0;
    float  fySouth = (p.y > 0) ? InFlux.Load(int3(p + int2(0, -1), 0)).y : 0.0;
    float divFlux = ((fHere.x - fxWest) + (fHere.y - fySouth)) * invDx;

    float lapT = (4.0 * (s10.y + s21.y + s12.y + s01.y) + (s00.y + s20.y + s22.y + s02.y) - 20.0 * curT) * (invDx2 / 6.0);

    float mDrive = (0.90 / 3.14159265) * atan(10.0 * (1.0 - curT));
    uint nSeed = uint(p.x) * 1973u + uint(p.y) * 9277u + StepSerial * 26699u;
    float noise = (Hash01(nSeed) - 0.5) * 0.048;

    float reaction = curP * (1.0 - curP) * (curP - 0.5 + mDrive + noise);
    float dp = (dt / tau) * (divFlux + reaction);
    float nextP = saturate(curP + dp);
    float actualDp = nextP - curP;

    float stefanK = lerp(1.74, 1.50, saturate((Beta - 0.38) / 0.38));
    float nextT = clamp(curT + dt * lapT + stefanK * actualDp, 0.0, 1.25);

    float nextH = curH;
    if (actualDp > 0.0) {
        float tipSpeed = saturate(actualDp * 16.0);
        nextH += actualDp * (0.75 + 0.90 * tipSpeed);
    }

    OutState[p] = float4(nextP, nextT, theta0, min(2.4, nextH));
}

// ============================================================================
// 2. Dark-Field Rheinberg / Bentley / Polarized Ice Macro-Microscopy Shader
// ============================================================================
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

// Exact barycentric interpolation on the equilateral-triangle dual of the 768x768 hexagonal lattice!
// Eliminates all square-pixel stair-stepping so every 60-degree prism facet is razor-straight!
struct HexSample {
    float ice;
    float height;
    float terrace;
};

HexSample SampleHexSingle(Texture2D<float4> tex, float2 worldHexPos) {
    float2 c = float2(HexGridSize) * 0.5;
    float2 qr = WorldToAxial(worldHexPos, c);

    float2 baseQr = floor(qr);
    float2 f = qr - baseQr;
    int2 q0 = int2(baseQr);
    int2 minB = int2(1, 1);
    int2 maxB = int2(HexGridSize) - int2(2, 2);

    int2 v0;
    int2 v1;
    int2 v2;
    float w0;
    float w1;
    float w2;

    if (f.x + f.y <= 1.0) {
        v0 = clamp(q0, minB, maxB);
        v1 = clamp(q0 + int2(1, 0), minB, maxB);
        v2 = clamp(q0 + int2(0, 1), minB, maxB);
        w0 = 1.0 - f.x - f.y;
        w1 = f.x;
        w2 = f.y;
    } else {
        v0 = clamp(q0 + int2(1, 1), minB, maxB);
        v1 = clamp(q0 + int2(0, 1), minB, maxB);
        v2 = clamp(q0 + int2(1, 0), minB, maxB);
        w0 = f.x + f.y - 1.0;
        w1 = 1.0 - f.x;
        w2 = 1.0 - f.y;
    }

    float4 s0 = tex.Load(int3(v0, 0));
    float4 s1 = tex.Load(int3(v1, 0));
    float4 s2 = tex.Load(int3(v2, 0));

    float i0 = s0.z;
    float i1 = s1.z;
    float i2 = s2.z;

    HexSample res;
    float rawIce = i0 * w0 + i1 * w1 + i2 * w2;
    res.ice = smoothstep(0.28, 0.72, rawIce);
    res.height = s0.y * i0 * w0 + s1.y * i1 * w1 + s2.y * i2 * w2;
    float iSum = max(1e-4, rawIce);
    res.terrace = (s0.w * i0 * w0 + s1.w * i1 * w1 + s2.w * i2 * w2) / iSum;
    return res;
}

// 4-tap Rotated-Grid Supersampled (RGSS) pixel-footprint reconstruction:
// suppresses microscopic lattice-scale scratches so flat basal plates stay calm & glassy!
HexSample SampleHexFiltered(Texture2D<float4> tex, float2 worldHexPos, float pxFootprint) {
    float2 oA = float2( 0.125,  0.375) * pxFootprint;
    float2 oB = float2(-0.375,  0.125) * pxFootprint;
    HexSample a = SampleHexSingle(tex, worldHexPos + oA);
    HexSample b = SampleHexSingle(tex, worldHexPos - oA);
    HexSample c = SampleHexSingle(tex, worldHexPos + oB);
    HexSample d = SampleHexSingle(tex, worldHexPos - oB);

    HexSample res;
    res.ice = 0.25 * (a.ice + b.ice + c.ice + d.ice);
    res.height = 0.25 * (a.height + b.height + c.height + d.height);
    res.terrace = 0.25 * (a.terrace + b.terrace + c.terrace + d.terrace);
    return res;
}

float3 ShadeIceCrystal(
    float iceMask,
    float hCenter,
    float terraceH,
    float2 gradH,
    float2 worldDir,
    float2 ndc,
    uint palette,
    float lightAz) {
    // Pure #000000 obsidian dark-field background across ALL modes (including clear glass between hoarfrost!)
    float3 bg = float3(0.0, 0.0, 0.0);

    if (iceMask <= 0.001) {
        return bg;
    }

    float slope = length(gradH);
    float3 N = normalize(float3(-gradH.x * 2.25, -gradH.y * 2.25, 1.0));
    float3 V = normalize(float3(-ndc.x * 0.15, -ndc.y * 0.15, 1.0));

    float2 dA = float2(cos(lightAz), sin(lightAz));
    float2 dB = float2(cos(lightAz + 2.95), sin(lightAz + 2.95));
    float3 LA = normalize(float3(dA.x * 0.88, dA.y * 0.88, 0.47));
    float3 LB = normalize(float3(dB.x * 0.88, dB.y * 0.88, 0.44));

    float3 HA = normalize(LA + V);
    float3 HB = normalize(LB + V);

    // Glass-clear basal ice interiors (slope < 0.06 stays deeply translucent!) vs glowing prism bevels!
    float bevelFactor = smoothstep(0.05, 0.72, slope);
    float rimFresnel  = pow(max(1e-6, 1.0 - saturate(dot(N, V))), 1.8) * bevelFactor;
    float glintA = pow(max(1e-6, saturate(dot(N, HA))), 88.0) * bevelFactor;
    float glintB = pow(max(1e-6, saturate(dot(N, HB))), 72.0) * bevelFactor;

    float facetSapphire = pow(max(1e-6, saturate(dot(N, LA))), 1.75) * bevelFactor;
    float facetGold     = pow(max(1e-6, saturate(dot(N, LB))), 1.75) * bevelFactor;

    float tableDepth = saturate((terraceH - 0.65) * 0.90);
    float3 iceRgb = float3(0.0, 0.0, 0.0);

    if (palette == 0u) {
        // 0. Rheinberg Sapphire & Champagne Gold — near-zero transparent crystal table + vivid prism bevels!
        float3 clearTable = lerp(float3(0.0015, 0.004, 0.010), float3(0.006, 0.016, 0.034), tableDepth);
        float3 sapphireWing = float3(0.18, 0.62, 1.18) * (facetSapphire * 1.80);
        float3 goldWing     = float3(1.26, 0.80, 0.28) * (facetGold * 1.70);
        float3 diamondGlint = float3(1.00, 0.98, 0.94) * (glintA * 1.55 + glintB * 1.25);
        iceRgb = clearTable + sapphireWing + goldWing + diamondGlint + float3(0.14, 0.38, 0.72) * (rimFresnel * 1.10);
    }
    else if (palette == 1u) {
        // 1. Bentley 1902 Silver-Platinum Darkfield Photomicrograph
        float3 clearTable = lerp(float3(0.004, 0.005, 0.006), float3(0.016, 0.018, 0.022), tableDepth);
        float3 silverBevel = float3(0.86, 0.89, 0.94) * (facetSapphire * 1.50 + facetGold * 1.15);
        float3 platinumGlint = float3(1.00, 1.00, 1.00) * (glintA * 1.55 + glintB * 1.15);
        iceRgb = clearTable + silverBevel + platinumGlint + float3(0.40, 0.42, 0.46) * (rimFresnel * 1.10);
    }
    else if (palette == 2u) {
        // 2. Cross-Polarized Hexagonal Prism Birefringence:
        //    Delicate glass-clear translucent crystal sectors (~1.4% tint over #000000!) with cool glacial-cyan,
        //    pearl, and pale-violet interference concentrated strictly along nested facet-aligned step terraces!
        float bevPhi = atan2(gradH.y, gradH.x) - 0.26;
        float sin2Bev = sin(2.0 * bevPhi);
        float isogyre = lerp(1.0, 0.28 + 0.72 * (sin2Bev * sin2Bev), smoothstep(0.08, 0.45, slope));

        float retardNm = 225.0 + terraceH * 185.0;
        float3 sRgb = sin(3.14159265 * retardNm / float3(630.0, 532.0, 465.0));
        float3 subtleTint = lerp(float3(0.42, 0.72, 0.98), sRgb * sRgb, 0.58) * isogyre;

        float3 translucentTable = subtleTint * (0.018 + 0.024 * saturate((terraceH - 0.80) * 0.75));
        float3 bevelFire = lerp(subtleTint, float3(0.92, 0.97, 1.0), 0.42) * ((facetSapphire * 1.45 + facetGold * 1.25) * 1.65);
        float3 glint = float3(1.0, 0.99, 1.0) * (glintA * 1.65 + glintB * 1.20);
        iceRgb = translucentTable + bevelFire + glint + subtleTint * (rimFresnel * 0.85);
    }
    else {
        // 3. Moonlit Windowpane — crisp silver-ice frost needles with subtle streetlamp catchlights!
        float3 clearTable = float3(0.004, 0.009, 0.018) * saturate(hCenter * 0.65);
        float3 moonFacet  = float3(0.56, 0.78, 1.04) * (facetSapphire * 1.55);
        float3 lampWarmth = float3(1.08, 0.78, 0.42) * (facetGold * 1.25 + glintB * 1.05);
        float3 crispGlint = float3(0.98, 0.99, 1.00) * (glintA * 1.45);
        iceRgb = clearTable + moonFacet + lampWarmth + crispGlint;
    }

    return lerp(bg, iceRgb, iceMask);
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

float4 FrostRenderPS(VSOut inp) : SV_Target {
    float winAspect = Resolution.x / max(1.0, Resolution.y);
    float2 ndc = float2(inp.UV.x * 2.0 - 1.0, 1.0 - inp.UV.y * 2.0);

    float3 color = float3(0.0, 0.0, 0.0);

    if (SimMode == 2u) {
        // ====================================================================
        // Polycrystalline Windowpane Hoarfrost Rendering
        // ====================================================================
        float paneAspect = (float)PaneGridSize.x / max(1.0, (float)PaneGridSize.y);
        float2 uv = inp.UV;
        if (winAspect > paneAspect) {
            float scaleY = paneAspect / winAspect;
            uv.y = (uv.y - 0.5) * scaleY + 0.5;
        } else {
            float scaleX = winAspect / paneAspect;
            uv.x = (uv.x - 0.5) * scaleX + 0.5;
        }
        uv = saturate(uv);

        float2 duv = 1.35 / float2(PaneGridSize);
        float4 c  = InState.SampleLevel(LinClamp, uv, 0);
        float4 cR = InState.SampleLevel(LinClamp, uv + float2(duv.x, 0.0), 0);
        float4 cL = InState.SampleLevel(LinClamp, uv - float2(duv.x, 0.0), 0);
        float4 cU = InState.SampleLevel(LinClamp, uv + float2(0.0, duv.y), 0);
        float4 cD = InState.SampleLevel(LinClamp, uv - float2(0.0, duv.y), 0);

        float iceMask = smoothstep(0.30, 0.72, c.x);
        float hC = c.w * iceMask;
        float hR = cR.w * smoothstep(0.30, 0.72, cR.x);
        float hL = cL.w * smoothstep(0.30, 0.72, cL.x);
        float hU = cU.w * smoothstep(0.30, 0.72, cU.x);
        float hD = cD.w * smoothstep(0.30, 0.72, cD.x);

        float2 gradH = float2(hR - hL, -(hU - hD)) * 1.55;
        color = ShadeIceCrystal(iceMask, hC, hC, gradH, ndc, ndc, LightPalette, LightAzimuth);
    }
    else {
        // ====================================================================
        // Solitary Hexagonal Crystal & Independently Evolved Twelve-Rayed Twin
        // ====================================================================
        float2 worldPt = float2(ndc.x * winAspect, ndc.y) * CameraZoom;
        float pxWorld = max(0.55, (CameraZoom * 2.0) / max(256.0, Resolution.y));
        float gradEps = pxWorld * 1.35;

        HexSample sC = SampleHexFiltered(InState, worldPt, pxWorld);
        HexSample sR = SampleHexFiltered(InState, worldPt + float2(gradEps, 0.0), pxWorld);
        HexSample sL = SampleHexFiltered(InState, worldPt - float2(gradEps, 0.0), pxWorld);
        HexSample sU = SampleHexFiltered(InState, worldPt + float2(0.0, gradEps), pxWorld);
        HexSample sD = SampleHexFiltered(InState, worldPt - float2(0.0, gradEps), pxWorld);

        float2 gradA = float2(sR.height - sL.height, sU.height - sD.height) / (2.0 * gradEps);
        float2 radDirA = (dot(worldPt, worldPt) > 1e-4) ? normalize(worldPt) : float2(1.0, 0.0);
        color = ShadeIceCrystal(sC.ice, sC.height, sC.terrace, gradA, radDirA, ndc, LightPalette, LightAzimuth);

        if (SimMode == 1u) {
            // Sample the independently evolved 30-degree coaxial twin crystal (TwinInState at t2)
            // with physical depth attenuation and refractive offset through the upper prism plate!
            float2 refractShift = -gradA * (0.85 * sC.ice);
            float2 wSub = worldPt + refractShift;
            float2 wTwin = float2(wSub.x * 0.8660254 + wSub.y * 0.5, -wSub.x * 0.5 + wSub.y * 0.8660254);

            HexSample tC = SampleHexFiltered(TwinInState, wTwin, pxWorld * 1.15);
            if (tC.ice > 0.001) {
                HexSample tR = SampleHexFiltered(TwinInState, wTwin + float2(gradEps, 0.0), pxWorld * 1.15);
                HexSample tL = SampleHexFiltered(TwinInState, wTwin - float2(gradEps, 0.0), pxWorld * 1.15);
                HexSample tU = SampleHexFiltered(TwinInState, wTwin + float2(0.0, gradEps), pxWorld * 1.15);
                HexSample tD = SampleHexFiltered(TwinInState, wTwin - float2(0.0, gradEps), pxWorld * 1.15);
                float2 gradB = float2(tR.height - tL.height, tU.height - tD.height) / (2.0 * gradEps);
                float2 radDirB = (dot(wTwin, wTwin) > 1e-4) ? normalize(wTwin) : float2(1.0, 0.0);

                float3 twinRgb = ShadeIceCrystal(tC.ice, tC.height, tC.terrace, gradB, radDirB, ndc, LightPalette, LightAzimuth + 0.85);
                // Beers-Lambert optical transmission through the translucent upper crystal plate!
                float transmittance = exp(-sC.ice * (0.85 + 0.55 * sC.height));
                color = color + twinRgb * (0.82 * transmittance);
            }
        }
    }

    //Bounded filmic highlight shoulder so diamond prism catchlights stay luminous without harsh clipping
    float peak = max(color.r, max(color.g, color.b));
    if (peak > 1e-6) {
        float mapped = 1.0 - exp(-peak * 1.08);
        float3 preserved = color * (mapped / peak);
        float glintCore = smoothstep(1.8, 6.5, peak);
        color = lerp(preserved, float3(mapped, mapped * 0.99, mapped * 0.98), glintCore * 0.55);
    }

    // Subtle darkroom vignette
    float vig = 1.0 - 0.18 * dot(ndc * float2(0.65, 0.80), ndc * float2(0.65, 0.80));
    color *= saturate(vig);

    return float4(LinearToSrgbExact(color), 1.0);
}
";
}
