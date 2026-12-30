using System.Numerics;
using System.Runtime.InteropServices;

internal enum OpticShape : uint {
    EquilateralPrism = 0,
    BiconvexLens = 1,
    MeniscusLens = 2,
    BiconcaveLens = 3,
    CylinderDrop = 4,
    WavePlate = 5,
    ConcaveMirror = 6,
    WhisperingDisk = 7,
}

[StructLayout(LayoutKind.Sequential)]
internal struct OpticElementGpu {
    public Vector2 Position;
    public float CosAngle;
    public float SinAngle;

    public uint Shape;
    public float Scale;       // Characteristic half-size / aperture H or radius R
    public float ParamA;      // Curvature R1 / slab half-thickness / mirror half-angle
    public float ParamB;      // Curvature R2 / wave amplitude / prism aspect

    public float CauchyA;     // Base refractive index n_0
    public float CauchyB;     // Dispersion coefficient B (in um^2)
    public float WavePhase;   // Breathing phase for WavePlate, or hover glow
    public float HoverState;  // 0 = idle, 0.5 = translate-grab, 1.0 = rotate-grab
}

/// <summary>
/// Manages the optical elements, incident light source configuration, gentle orbital
/// drift choreography, and direct mouse manipulation (drag center to translate,
/// drag rim to rotate, drag dark background to steer the beam) for Caustic.
/// </summary>
internal sealed class OpticalBench {
    public const int MaxElements = 8;
    public const float BenchHalfHeight = 5.0f;

    private struct ElementState {
        public OpticShape Shape;
        public Vector2 BasePos;
        public Vector2 Pos;
        public float BaseAngle;
        public float Angle;
        public float Scale;
        public float ParamA;
        public float ParamB;
        public float CauchyA;
        public float CauchyB;
        public float DriftAmpPos;
        public float DriftFreqPos;
        public float DriftAmpAng;
        public float DriftFreqAng;
        public float PhaseOffset;
        public bool UserMoved;
    }

    private readonly ElementState[] _elements = new ElementState[MaxElements];
    private int _elementCount;
    private int _sceneIndex;
    private int _lightModeOverride = -1; // -1 = scene default, 0..3 = user override

    // Incident light source parameters
    private Vector2 _beamOrigin = new Vector2(-7.75f, 0f);
    private float _beamAngle;
    private float _beamHalfWidth = 1.6f;
    private float _beamSpreadAngle;
    private int _defaultLightMode;

    // Pointer interaction state
    private enum DragKind {
        None,
        TranslateElement,
        RotateElement,
        SteerBeam,
    }

    private DragKind _dragKind = DragKind.None;
    private int _dragIdx = -1;
    private Vector2 _dragOffset;
    private float _dragStartAngle;
    private float _dragPointerStartAngle;
    private float _motionImpulse;
    private double _simTime;

    public int ElementCount => _elementCount;
    public Vector2 BeamOrigin => _beamOrigin;
    public float BeamAngle => _beamAngle;
    public float BeamHalfWidth => _beamHalfWidth;
    public float BeamSpreadAngle => _beamSpreadAngle;
    public int EffectiveLightMode => _lightModeOverride >= 0 ? _lightModeOverride : _defaultLightMode;

    /// <summary>
    /// High during active user dragging or fast drift so temporal accumulation adapts crisp &amp; lag-free!
    /// </summary>
    public float MotionFactor => Math.Clamp(_motionImpulse, 0f, 1f);

    public OpticalBench() {
        LoadScene(0);
    }

    public void SetLightModeOverride(int modeIndex) {
        // 0 = Scene Default, 1 = Narrow Slit, 2 = Wide Parallel Sheet, 3 = Point Lantern, 4 = Twin Beams
        _lightModeOverride = modeIndex - 1;
        ApplyLightPreset(EffectiveLightMode);
        _motionImpulse = 1.0f;
    }

    private void ApplyLightPreset(int mode) {
        switch (mode) {
            case 0: // Narrow Collimated Slit
                _beamHalfWidth = 0.24f;
                _beamSpreadAngle = 0.004f;
                break;

            case 1: // Wide Parallel Sheet
                _beamHalfWidth = 2.25f;
                _beamSpreadAngle = 0.002f;
                break;

            case 2: // Diverging Point Lantern
                _beamHalfWidth = 0.05f;
                _beamSpreadAngle = 0.34f;
                break;

            case 3: // Twin Collimated Beams
                _beamHalfWidth = 1.35f;
                _beamSpreadAngle = 0.003f;
                break;
        }
    }

    public void LoadScene(int index) {
        _sceneIndex = Math.Clamp(index, 0, 4);
        _elementCount = 0;
        _dragKind = DragKind.None;
        _dragIdx = -1;
        _motionImpulse = 1.0f;

        switch (_sceneIndex) {
            case 0: {
                // 1. Newton's Experimentum Crucis (1672):
                //    Collimated white slit -> Upright Flint Prism 1 -> Crown Refocusing Lens
                //    -> Inverted Flint Prism 2 recombining the spectrum into a white beam!
                _defaultLightMode = 0;
                _beamOrigin = new Vector2(-8.75f, -0.02f);
                _beamAngle = 0.42f;
                _beamHalfWidth = 0.12f;
                _beamSpreadAngle = 0.002f;

                // Upright flint prism near minimum deviation
                AddElement(new ElementState {
                    Shape = OpticShape.EquilateralPrism,
                    BasePos = new Vector2(-5.25f, 1.68f),
                    BaseAngle = 0.0f,
                    Scale = 1.62f,
                    CauchyA = 1.605f,
                    CauchyB = 0.0145f,
                    DriftAmpAng = 0.022f,
                    DriftFreqAng = 0.17f,
                    PhaseOffset = 0.2f,
                });

                // Stronger BK7 crown biconvex lens converging the dispersed colors onto Prism 2
                AddElement(new ElementState {
                    Shape = OpticShape.BiconvexLens,
                    BasePos = new Vector2(-1.05f, -0.32f),
                    BaseAngle = -0.47f,
                    Scale = 1.65f,
                    ParamA = 2.58f,
                    ParamB = 0.48f,
                    CauchyA = 1.512f,
                    CauchyB = 0.0040f,
                    DriftAmpPos = 0.08f,
                    DriftFreqPos = 0.14f,
                    DriftAmpAng = 0.025f,
                    DriftFreqAng = 0.16f,
                    PhaseOffset = 1.4f,
                });

                // Inverted flint prism folding the converging colors back into a long white beam
                AddElement(new ElementState {
                    Shape = OpticShape.EquilateralPrism,
                    BasePos = new Vector2(2.55f, -1.68f),
                    BaseAngle = MathF.PI + 0.025f,
                    Scale = 1.68f,
                    CauchyA = 1.605f,
                    CauchyB = 0.0145f,
                    DriftAmpAng = 0.022f,
                    DriftFreqAng = 0.19f,
                    PhaseOffset = 2.7f,
                });
                break;
            }

            case 1: {
                // 2. Catastrophe Bench (Echelon & Relay of Four Pointed A3 Cusps):
                //    Central crown biconvex lens (-5.6, 0) forms pointed Cusp #1 at (-3.5, 0) and
                //    relays through an on-axis flint sphere (+1.65, 0) into pointed rainbow Cusp #2
                //    at (+4.3, 0), flanked by non-overlapping upper and lower echelon flint lenses
                //    forming twin pointed cusps at (+0.3, +-2.75)!
                _defaultLightMode = 1;
                _beamOrigin = new Vector2(-8.65f, 0.0f);
                _beamAngle = 0.0f;
                _beamHalfWidth = 3.92f;
                _beamSpreadAngle = 0.0010f;

                AddElement(new ElementState {
                    Shape = OpticShape.BiconvexLens,
                    BasePos = new Vector2(-5.60f, 0.0f),
                    BaseAngle = 0.0f,
                    Scale = 1.32f,
                    ParamA = 1.95f,
                    ParamB = 0.48f,
                    CauchyA = 1.535f,
                    CauchyB = 0.0065f,
                    DriftAmpAng = 0.035f,
                    DriftFreqAng = 0.14f,
                    PhaseOffset = 0.0f,
                });

                AddElement(new ElementState {
                    Shape = OpticShape.CylinderDrop,
                    BasePos = new Vector2(1.65f, 0.0f),
                    BaseAngle = 0.0f,
                    Scale = 1.52f,
                    CauchyA = 1.695f,
                    CauchyB = 0.0175f,
                    DriftAmpPos = 0.12f,
                    DriftFreqPos = 0.13f,
                    PhaseOffset = 0.8f,
                });

                AddElement(new ElementState {
                    Shape = OpticShape.BiconvexLens,
                    BasePos = new Vector2(-2.45f, 2.75f),
                    BaseAngle = -0.10f,
                    Scale = 1.22f,
                    ParamA = 2.20f,
                    ParamB = 0.46f,
                    CauchyA = 1.665f,
                    CauchyB = 0.0155f,
                    DriftAmpAng = 0.05f,
                    DriftFreqAng = 0.17f,
                    PhaseOffset = 1.7f,
                });

                AddElement(new ElementState {
                    Shape = OpticShape.BiconvexLens,
                    BasePos = new Vector2(-2.45f, -2.75f),
                    BaseAngle = 0.10f,
                    Scale = 1.22f,
                    ParamA = 2.20f,
                    ParamB = 0.46f,
                    CauchyA = 1.665f,
                    CauchyB = 0.0155f,
                    DriftAmpAng = 0.05f,
                    DriftFreqAng = 0.17f,
                    PhaseOffset = 2.9f,
                });
                break;
            }

            case 2: {
                // 3. Descartes' Raindrop (1637 Primary 42-Degree Rainbow):
                //    Narrow sunbeam aimed at Descartes' stationary impact zone (b ~ 0.86 R) of a
                //    drop near the right margin so the returning 42-deg internal-reflection rainbow
                //    blazes across 11 units of darkroom space!
                _defaultLightMode = 0;
                _beamOrigin = new Vector2(-8.65f, 4.00f);
                _beamAngle = 0.0f;
                _beamHalfWidth = 0.23f;
                _beamSpreadAngle = 0.0010f;

                AddElement(new ElementState {
                    Shape = OpticShape.CylinderDrop,
                    BasePos = new Vector2(5.15f, 2.15f),
                    BaseAngle = 0f,
                    Scale = 2.20f,
                    CauchyA = 1.326f,
                    CauchyB = 0.0115f,
                    DriftAmpPos = 0.07f,
                    DriftFreqPos = 0.13f,
                    PhaseOffset = 0.3f,
                });
                break;
            }

            case 3: {
                // 4. Teacup Nephroid (Semicircular Silvered Mirror):
                _defaultLightMode = 1;
                _beamOrigin = new Vector2(-8.65f, 0.0f);
                _beamAngle = 0.0f;
                _beamHalfWidth = 3.05f;
                _beamSpreadAngle = 0.0012f;

                // Semicircular front-surface silvered mirror (174-deg span) -> textbook nephroid cusp!
                AddElement(new ElementState {
                    Shape = OpticShape.ConcaveMirror,
                    BasePos = new Vector2(0.85f, 0.0f),
                    BaseAngle = 0.0f,
                    Scale = 3.55f,
                    ParamA = 1.52f,
                    CauchyA = 1.0f,
                    CauchyB = 0.0f,
                    DriftAmpAng = 0.065f,
                    DriftFreqAng = 0.12f,
                    PhaseOffset = 0.0f,
                });
                break;
            }

            case 4: {
                // 5. Whispering Gallery (Monolithic Prism-Coupled TIR Microresonator):
                //    Rotated -51.6 deg so the incoming top-left shaft couples into 12-24 clockwise
                //    Total Internal Reflection chords and couples back out as a sweeping horizontal
                //    30-deg dispersed rainbow plume across the right half of the darkroom!
                _defaultLightMode = 0;
                _beamOrigin = new Vector2(-3.85f, 7.85f);
                _beamAngle = -1.08f;
                _beamHalfWidth = 0.15f;
                _beamSpreadAngle = 0.0018f;

                AddElement(new ElementState {
                    Shape = OpticShape.WhisperingDisk,
                    BasePos = new Vector2(-1.65f, -0.25f),
                    BaseAngle = -0.90f,
                    Scale = 2.72f,
                    ParamA = 0.77f,
                    ParamB = 0.94f,
                    CauchyA = 1.660f,
                    CauchyB = 0.0185f,
                    DriftAmpAng = 0.014f,
                    DriftFreqAng = 0.14f,
                    PhaseOffset = 0.0f,
                });
                break;
            }
        }

        if (_lightModeOverride >= 0) {
            ApplyLightPreset(_lightModeOverride);
        }

        Step(0f, driftSpeed: 1.0f);
    }

    private void AddElement(in ElementState init) {
        if (_elementCount >= MaxElements) {
            return;
        }
        ElementState s = init;
        s.Pos = init.BasePos;
        s.Angle = init.BaseAngle;
        _elements[_elementCount++] = s;
    }

    public void Step(float dt, float driftSpeed) {
        _simTime += dt * driftSpeed;
        float prevImpulse = _motionImpulse;
        _motionImpulse *= MathF.Exp(-dt * 6.5f);

        float maxDelta = 0f;
        for (int i = 0; i < _elementCount; i++) {
            ref ElementState e = ref _elements[i];
            if (_dragIdx == i && _dragKind != DragKind.None) {
                continue;
            }

            if (!e.UserMoved && driftSpeed > 0.001f) {
                float t = (float)_simTime;
                Vector2 newPos = e.BasePos + new Vector2(
                    0f,
                    e.DriftAmpPos * MathF.Sin(t * e.DriftFreqPos + e.PhaseOffset));
                float newAng = e.BaseAngle + e.DriftAmpAng * MathF.Sin(t * e.DriftFreqAng + e.PhaseOffset * 1.3f);

                float dMove = Vector2.Distance(newPos, e.Pos) + MathF.Abs(newAng - e.Angle) * 1.5f;
                if (dMove > maxDelta) {
                    maxDelta = dMove;
                }
                e.Pos = newPos;
                e.Angle = newAng;
            }
        }

        if (dt > 1e-5f) {
            float velFactor = Math.Clamp((maxDelta / dt) * 0.45f, 0f, 0.55f);
            _motionImpulse = MathF.Max(_motionImpulse, velFactor);
        }
        _ = prevImpulse;
    }

    public void PackGpuElements(float dispersionScale, OpticElementGpu[] dst) {
        for (int i = 0; i < _elementCount; i++) {
            ref ElementState e = ref _elements[i];
            float hover = 0f;
            if (_dragIdx == i) {
                hover = _dragKind == DragKind.RotateElement ? 1.0f : 0.55f;
            }

            dst[i] = new OpticElementGpu {
                Position = e.Pos,
                CosAngle = MathF.Cos(e.Angle),
                SinAngle = MathF.Sin(e.Angle),
                Shape = (uint)e.Shape,
                Scale = e.Scale,
                ParamA = e.ParamA,
                ParamB = e.ParamB,
                CauchyA = e.CauchyA,
                CauchyB = e.CauchyB * dispersionScale,
                WavePhase = e.PhaseOffset + 0.42f * MathF.Sin((float)_simTime * 0.32f),
                HoverState = hover,
            };
        }
    }

    // =========================================================================
    // Intuitive Direct-Hand Manipulation:
    //   - Grab inside 72% radius of any glass piece -> Translate smoothly
    //   - Grab outer rim (72%..125% radius)        -> Rotate smoothly
    //   - Drag dark #000000 space                  -> Aim & position light beam!
    // =========================================================================
    public float OnPointerDown(Vector2 worldPt) {
        int bestIdx = -1;
        float bestNormDist = 1.28f;

        for (int i = 0; i < _elementCount; i++) {
            ref ElementState e = ref _elements[i];
            Vector2 hitCenter = e.Shape == OpticShape.ConcaveMirror
                ? e.Pos + new Vector2(MathF.Cos(e.Angle), MathF.Sin(e.Angle)) * e.Scale
                : e.Pos;
            float hitRad = e.Shape == OpticShape.ConcaveMirror ? e.Scale * 0.55f : e.Scale;

            float normD = Vector2.Distance(worldPt, hitCenter) / MathF.Max(0.5f, hitRad);
            if (normD < bestNormDist) {
                bestNormDist = normD;
                bestIdx = i;
            }
        }

        if (bestIdx >= 0) {
            _dragIdx = bestIdx;
            _elements[bestIdx].UserMoved = true;
            if (bestNormDist < 0.72f) {
                _dragKind = DragKind.TranslateElement;
                _dragOffset = _elements[bestIdx].Pos - worldPt;
            } else {
                _dragKind = DragKind.RotateElement;
                _dragStartAngle = _elements[bestIdx].Angle;
                Vector2 rel = worldPt - _elements[bestIdx].Pos;
                _dragPointerStartAngle = MathF.Atan2(rel.Y, rel.X);
            }
            _motionImpulse = 1.0f;
            return 0.75f;
        }

        _dragKind = DragKind.SteerBeam;
        _dragIdx = -1;
        SteerBeamToward(worldPt);
        _motionImpulse = 1.0f;
        return 0.45f;
    }

    public float OnPointerDrag(Vector2 worldPt) {
        if (_dragKind == DragKind.None) {
            return 0f;
        }

        float prevVal = 0f;
        float newVal = 0f;

        if (_dragKind == DragKind.TranslateElement && _dragIdx >= 0) {
            Vector2 prev = _elements[_dragIdx].Pos;
            Vector2 target = worldPt + _dragOffset;
            target.X = Math.Clamp(target.X, -7.2f, 7.2f);
            target.Y = Math.Clamp(target.Y, -4.6f, 4.6f);
            _elements[_dragIdx].Pos = target;
            prevVal = prev.Length();
            newVal = target.Length();
        } else if (_dragKind == DragKind.RotateElement && _dragIdx >= 0) {
            float prev = _elements[_dragIdx].Angle;
            Vector2 rel = worldPt - _elements[_dragIdx].Pos;
            if (rel.LengthSquared() > 1e-4f) {
                float curPtr = MathF.Atan2(rel.Y, rel.X);
                _elements[_dragIdx].Angle = _dragStartAngle + (curPtr - _dragPointerStartAngle);
            }
            prevVal = prev;
            newVal = _elements[_dragIdx].Angle;
        } else if (_dragKind == DragKind.SteerBeam) {
            prevVal = _beamAngle;
            SteerBeamToward(worldPt);
            newVal = _beamAngle;
        }

        _motionImpulse = 1.0f;
        return MathF.Abs(newVal - prevVal);
    }

    public void OnPointerUp() {
        _dragKind = DragKind.None;
        _dragIdx = -1;
    }

    private void SteerBeamToward(Vector2 worldPt) {
        if (worldPt.X < -4.5f) {
            _beamOrigin.Y = Math.Clamp(worldPt.Y, -3.8f, 3.8f);
        } else {
            Vector2 dir = worldPt - _beamOrigin;
            if (dir.LengthSquared() > 0.25f) {
                _beamAngle = Math.Clamp(MathF.Atan2(dir.Y, MathF.Max(0.5f, dir.X)), -0.65f, 0.65f);
            }
        }
    }

    public void ComputeAudioTelemetry(out float dispersionSpread, out float focalBrightness, out float stereoPan) {
        float dispSum = 0f;
        float panSum = 0f;
        for (int i = 0; i < _elementCount; i++) {
            dispSum += _elements[i].CauchyB * 38.0f;
            panSum += _elements[i].Pos.X * 0.08f;
        }
        dispersionSpread = Math.Clamp(dispSum / Math.Max(1, _elementCount), 0.1f, 1.0f);
        focalBrightness = 0.45f + 0.35f * MathF.Sin((float)(_simTime * 0.23)) + 0.20f * _motionImpulse;
        stereoPan = Math.Clamp(panSum / Math.Max(1, _elementCount), -0.65f, 0.65f);
    }
}
