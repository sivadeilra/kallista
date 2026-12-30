using System.Diagnostics;
using NAudio.Wave;

/// <summary>
/// Synthesizes delicate crystalline ice-lattice chimes, quartz-celesta harmonics, and
/// soft winter breath air for Frost. Active 60-degree dendritic branching triggers
/// sparse shimmering overtones that quiet naturally into winter silence once surrounding
/// water vapor is exhausted.
/// </summary>
internal sealed class FrostSynth : ISampleProvider {
    private const int SampleRate = 48_000;
    private const int MaxVoices = 18;

    // Crystalline ice-prism / celesta partial ratios (pure octave + fifth + bell shimmer)
    private static readonly double[] IceRatios = {
        1.000,
        2.002,
        3.004,
        4.756,
    };

    private static readonly float[] IceGains = {
        1.00f,
        0.46f,
        0.24f,
        0.11f,
    };

    private static readonly float[] IceDecays = {
        1.00f,
        1.55f,
        2.30f,
        3.60f,
    };

    // High crystalline Lydian-ninth winter intervals above F5 (698.46 Hz)
    private static readonly double[] WinterSemitones = {
        0.0,
        2.0,
        4.0,
        6.0,
        7.0,
        9.0,
        11.0,
        12.0,
        14.0,
        16.0,
        19.0,
        21.0,
        24.0,
    };

    private struct ChimeVoice {
        public bool Active;
        public double BaseFreq;
        public double P0;
        public double P1;
        public double P2;
        public double P3;
        public float E0;
        public float E1;
        public float E2;
        public float E3;
        public float AttackEnv;
        public float DecayRate;
        public float PanL;
        public float PanR;
    }

    private readonly object _lock = new();
    private readonly ChimeVoice[] _voices = new ChimeVoice[MaxVoices];
    private int _nextVoice;
    private uint _rng = 0x51F2_9C3Du;

    private volatile float _masterVolume = 0.50f;
    private volatile float _growthActivity;
    private volatile float _breathLevel;
    private volatile float _habitFacetness; // 0 = feathery dendrite, 1 = broad prism plate

    private double _shimmerTimer;
    private double _padPhaseA;
    private double _padPhaseB;
    private double _padPhaseC;
    private float _smoothGrowth;
    private float _smoothBreath;
    private float _breathLpA;
    private float _breathLpB;

    // 4-line Householder ice-cavern reverb
    private readonly float[] _d0 = new float[2311];
    private readonly float[] _d1 = new float[2953];
    private readonly float[] _d2 = new float[3671];
    private readonly float[] _d3 = new float[4483];
    private int _i0;
    private int _i1;
    private int _i2;
    private int _i3;
    private float _lp0;
    private float _lp1;
    private float _lp2;
    private float _lp3;

    private long _lastFrameTick = Stopwatch.GetTimestamp();
    private float _hostGate = 1f;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2);

    public void NotifyFrameRendered() {
        Volatile.Write(ref _lastFrameTick, Stopwatch.GetTimestamp());
    }

    public void SetVolume(float volume) {
        _masterVolume = Math.Clamp(volume, 0f, 1f);
    }

    public void UpdateGrowthState(float growthActivity, float habitFacetness, float breathEnergy) {
        _growthActivity = Math.Clamp(growthActivity, 0f, 1f);
        _habitFacetness = Math.Clamp(habitFacetness, 0f, 1f);
        _breathLevel = Math.Clamp(breathEnergy, 0f, 1f);
    }

    public void TriggerCrystalChime(float radiusNorm, float pan, float intensity) {
        if (_masterVolume <= 0.001f || intensity <= 0.01f) {
            return;
        }

        float r = Math.Clamp(radiusNorm, 0f, 1f);
        int degCount = WinterSemitones.Length;
        // Inner prism core rings warmer; outer feathery tips sparkle in high celesta register!
        int baseIdx = Math.Clamp((int)(r * (degCount - 4)), 0, degCount - 4);
        int pick = baseIdx + (int)(Next01() * 3.99f);
        double semi = WinterSemitones[Math.Clamp(pick, 0, degCount - 1)];
        double detune = (Next01() - 0.5f) * 0.05;
        double freq = 698.46 * Math.Pow(2.0, (semi + detune) / 12.0);

        float facet = _habitFacetness;
        float amp = Math.Clamp(intensity, 0.04f, 1.0f) * 0.075f;
        float decay = 1.65f + (1f - facet) * 2.4f + r * 1.4f;

        float p = Math.Clamp(pan, -0.80f, 0.80f);
        float ang = (p + 1f) * (MathF.PI * 0.25f);

        lock (_lock) {
            ref ChimeVoice v = ref _voices[_nextVoice];
            _nextVoice = (_nextVoice + 1) % MaxVoices;
            v.Active = true;
            v.BaseFreq = freq;
            v.P0 = 0.0;
            v.P1 = 0.0;
            v.P2 = 0.0;
            v.P3 = 0.0;
            v.E0 = amp * IceGains[0];
            v.E1 = amp * IceGains[1];
            v.E2 = amp * IceGains[2] * (0.7f + 0.6f * (1f - facet));
            v.E3 = amp * IceGains[3] * (1.2f - 0.5f * facet);
            v.AttackEnv = 1.0f;
            v.DecayRate = decay;
            v.PanL = MathF.Cos(ang);
            v.PanR = MathF.Sin(ang);
        }
    }

    private float Next01() {
        uint x = _rng;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rng = x;
        return (x & 0x00ff_ffffu) / 16777216.0f;
    }

    public int Read(float[] buffer, int offset, int count) {
        int frames = count / 2;
        double invSr = 1.0 / SampleRate;
        double twoPi = Math.PI * 2.0;

        double idleSec = (Stopwatch.GetTimestamp() - Volatile.Read(ref _lastFrameTick)) / (double)Stopwatch.Frequency;
        float targetGate = idleSec > 0.22 ? 0f : 1f;
        float master = _masterVolume;

        for (int i = 0; i < frames; i++) {
            _hostGate += (targetGate - _hostGate) * 0.0015f;
            _smoothGrowth += (_growthActivity - _smoothGrowth) * 0.0004f;
            _smoothBreath += (_breathLevel - _smoothBreath) * 0.0012f;

            if (_hostGate < 1e-4f || master < 1e-4f) {
                buffer[offset + i * 2] = 0f;
                buffer[offset + i * 2 + 1] = 0f;
                continue;
            }

            // Spontaneous micro-nucleation shimmer proportional to live crystal growth!
            if (_smoothGrowth > 0.02f) {
                _shimmerTimer -= invSr * (1.5 + 14.0 * _smoothGrowth);
                if (_shimmerTimer <= 0.0) {
                    _shimmerTimer = 0.28 + Next01() * 0.85;
                    float pan = (Next01() * 2f - 1f) * 0.68f;
                    TriggerCrystalChime(0.25f + Next01() * 0.70f, pan, 0.28f + 0.52f * _smoothGrowth);
                }
            }

            float dryL = 0f;
            float dryR = 0f;

            // Whisper-quiet crystalline F-Lydian harmonic halo ONLY while vapor is actively condensing!
            if (_smoothGrowth > 0.005f) {
                _padPhaseA += 349.23 * invSr; // F4
                _padPhaseB += 523.25 * invSr; // C5
                _padPhaseC += 659.25 * invSr; // E5
                if (_padPhaseA >= 1.0) _padPhaseA -= 1.0;
                if (_padPhaseB >= 1.0) _padPhaseB -= 1.0;
                if (_padPhaseC >= 1.0) _padPhaseC -= 1.0;

                float halo = (float)(
                    Math.Sin(_padPhaseA * twoPi) * 0.48 +
                    Math.Sin(_padPhaseB * twoPi) * 0.34 +
                    Math.Sin(_padPhaseC * twoPi) * 0.18) * (_smoothGrowth * 0.016f);
                dryL += halo;
                dryR += halo;
            }

            // Soft warm exhale breath when melting hoarfrost on the windowpane
            if (_smoothBreath > 0.002f) {
                float wn = Next01() * 2f - 1f;
                _breathLpA += (wn - _breathLpA) * 0.085f;
                _breathLpB += (_breathLpA - _breathLpB) * 0.045f;
                float air = (_breathLpA - _breathLpB) * (_smoothBreath * 0.095f);
                dryL += air;
                dryR += air;
            }

            lock (_lock) {
                for (int k = 0; k < MaxVoices; k++) {
                    ref ChimeVoice v = ref _voices[k];
                    if (!v.Active) {
                        continue;
                    }

                    v.P0 += v.BaseFreq * IceRatios[0] * invSr;
                    v.P1 += v.BaseFreq * IceRatios[1] * invSr;
                    v.P2 += v.BaseFreq * IceRatios[2] * invSr;
                    v.P3 += v.BaseFreq * IceRatios[3] * invSr;
                    if (v.P0 >= 1.0) v.P0 -= (int)v.P0;
                    if (v.P1 >= 1.0) v.P1 -= (int)v.P1;
                    if (v.P2 >= 1.0) v.P2 -= (int)v.P2;
                    if (v.P3 >= 1.0) v.P3 -= (int)v.P3;

                    float dt = (float)invSr;
                    v.AttackEnv *= MathF.Exp(-420f * dt); // Soft 2.4ms crystalline bell attack
                    float atk = 1f - v.AttackEnv;

                    v.E0 *= MathF.Exp(-v.DecayRate * IceDecays[0] * dt);
                    v.E1 *= MathF.Exp(-v.DecayRate * IceDecays[1] * dt);
                    v.E2 *= MathF.Exp(-v.DecayRate * IceDecays[2] * dt);
                    v.E3 *= MathF.Exp(-v.DecayRate * IceDecays[3] * dt);

                    if (v.E0 < 1e-5f) {
                        v.Active = false;
                        continue;
                    }

                    float sig = (
                        (float)Math.Sin(v.P0 * twoPi) * v.E0 +
                        (float)Math.Sin(v.P1 * twoPi) * v.E1 +
                        (float)Math.Sin(v.P2 * twoPi) * v.E2 +
                        (float)Math.Sin(v.P3 * twoPi) * v.E3) * atk;

                    dryL += sig * v.PanL;
                    dryR += sig * v.PanR;
                }
            }

            // 4-line Householder crystalline ice-room reverb
            float r0 = _d0[_i0];
            float r1 = _d1[_i1];
            float r2 = _d2[_i2];
            float r3 = _d3[_i3];

            _lp0 += (r0 - _lp0) * 0.42f;
            _lp1 += (r1 - _lp1) * 0.38f;
            _lp2 += (r2 - _lp2) * 0.35f;
            _lp3 += (r3 - _lp3) * 0.31f;

            float hSum = 0.5f * (_lp0 + _lp1 + _lp2 + _lp3);
            float fb = 0.84f;
            float monoIn = (dryL + dryR) * 0.34f;

            _d0[_i0] = monoIn + (hSum - _lp0) * fb;
            _d1[_i1] = monoIn + (hSum - _lp1) * fb;
            _d2[_i2] = monoIn + (hSum - _lp2) * fb;
            _d3[_i3] = monoIn + (hSum - _lp3) * fb;

            if (++_i0 >= _d0.Length) _i0 = 0;
            if (++_i1 >= _d1.Length) _i1 = 0;
            if (++_i2 >= _d2.Length) _i2 = 0;
            if (++_i3 >= _d3.Length) _i3 = 0;

            float wetL = (_lp0 + _lp2) * 0.32f;
            float wetR = (_lp1 + _lp3) * 0.32f;

            float outL = MathF.Tanh((dryL + wetL) * master * _hostGate * 1.55f);
            float outR = MathF.Tanh((dryR + wetR) * master * _hostGate * 1.55f);

            buffer[offset + i * 2] = outL;
            buffer[offset + i * 2 + 1] = outR;
        }

        return count;
    }
}

internal sealed class FrostAudioEngine : IDisposable {
    private WaveOutEvent? _waveOut;
    public FrostSynth Synth { get; } = new();

    public void Start() {
        try {
            _waveOut = new WaveOutEvent {
                DesiredLatency = 95,
                NumberOfBuffers = 3,
            };
            _waveOut.Init(Synth);
            _waveOut.Play();
        } catch {
            _waveOut?.Dispose();
            _waveOut = null;
        }
    }

    public void Dispose() {
        try {
            _waveOut?.Stop();
        } catch {
            // Ignore shutdown races
        }
        _waveOut?.Dispose();
        _waveOut = null;
    }
}
