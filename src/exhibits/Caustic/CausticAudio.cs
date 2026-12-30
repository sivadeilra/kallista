using NAudio.Wave;

/// <summary>
/// 48 kHz stereo Benjamin Franklin Glass Armonica synthesizer for Caustic:
///   - Six concentric wet-crystal bowls tuned in luminous open intervals
///     (D3, A3, E4, F#4, C#5, G#5 — stacked Lydian fifths, pure singing crystal!).
///   - Driven continuously by optical dispersion, focal intensity, and hand-rubbed
///     bowing energy when lenses and prisms are rotated or translated through the beam.
/// </summary>
internal sealed class CausticSynth : ISampleProvider {
    public const int SampleRate = 48_000;

    // Lydian stacked fifths & pure major third bowls (resonant crystal modes, zero percussive click)
    private static readonly double[] BowlFreqs = {
        146.83238, // D3
        220.24857, // A3
        330.37286, // E4
        367.08095, // F#4 (5:4 over D4)
        550.62143, // C#5
        825.93214, // G#5
    };

    private static readonly double[] BowlLfoRates = {
        0.047,
        0.071,
        0.103,
        0.137,
        0.173,
        0.211,
    };

    private readonly double[] _phaseFund = new double[6];
    private readonly double[] _phaseChorus = new double[6];
    private readonly double[] _phaseOver = new double[6];
    private readonly double[] _lfoPhases = {
        0.1,
        1.3,
        2.6,
        3.8,
        4.7,
        5.5,
    };

    // Hand-rubbed crystal glint voices triggered on touch / TIR alignment
    private struct GlintVoice {
        public bool Active;
        public double Phase;
        public double Inc;
        public double Phase2;
        public double Inc2;
        public double Attack;
        public double Env;
        public double DecayMul;
        public float PanL;
        public float PanR;
        public double Gain;
    }

    private readonly GlintVoice[] _glints = new GlintVoice[12];
    private int _nextGlint;
    private volatile int _qWrite;
    private volatile int _qRead;
    private readonly (int bowl, float pan, float vel)[] _glintQueue = new (int, float, float)[16];

    private volatile float _volumeTarget = 0.50f;
    private volatile float _dispersionTarget = 0.45f;
    private volatile float _focalTarget = 0.50f;
    private volatile float _rubEnergyTarget;
    private volatile bool _paused;
    private long _lastRenderTick = Environment.TickCount64;

    private double _volSmooth;
    private double _dispSmooth = 0.45;
    private double _focalSmooth = 0.50;
    private double _rubSmooth;

    // 4-line stereo Householder FDN reverb for darkened optical hall acoustics
    private readonly float[] _del0 = new float[1907];
    private readonly float[] _del1 = new float[2293];
    private readonly float[] _del2 = new float[2711];
    private readonly float[] _del3 = new float[3163];
    private int _dIdx0;
    private int _dIdx1;
    private int _dIdx2;
    private int _dIdx3;
    private float _lp0;
    private float _lp1;
    private float _lp2;
    private float _lp3;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2);

    public void SetVolume(float volume) {
        _volumeTarget = Math.Clamp(volume, 0f, 1f);
    }

    public void SetPaused(bool paused) {
        _paused = paused;
    }

    public void NotifyFrameRendered() {
        Volatile.Write(ref _lastRenderTick, Environment.TickCount64);
    }

    public void UpdateOptics(float dispersion, float focalIntensity, float rubEnergy) {
        _dispersionTarget = Math.Clamp(dispersion, 0f, 1.2f);
        _focalTarget = Math.Clamp(focalIntensity, 0f, 1.2f);
        _rubEnergyTarget = Math.Clamp(rubEnergy, 0f, 1.5f);
    }

    public void TriggerGlassGlint(int bowlSlot, float pan, float velocity) {
        int next = (_qWrite + 1) & 15;
        if (next == _qRead) {
            return;
        }
        _glintQueue[next] = (Math.Abs(bowlSlot) % BowlFreqs.Length, Math.Clamp(pan, -0.78f, 0.78f), Math.Clamp(velocity, 0.1f, 1.2f));
        _qWrite = next;
    }

    private void SpawnGlint(int bowl, float pan, float velocity) {
        ref GlintVoice g = ref _glints[_nextGlint];
        _nextGlint = (_nextGlint + 1) % _glints.Length;

        double baseFreq = BowlFreqs[bowl] * 2.0;
        double angle = (pan + 1.0) * (Math.PI * 0.25);

        g.Active = true;
        g.Phase = 0.0;
        g.Phase2 = 0.0;
        g.Inc = baseFreq / SampleRate;
        // Wineglass (2,0) -> (3,0) bell partial at ~2.32x gives unmistakable rubbed crystal!
        g.Inc2 = Math.Min(0.42, (baseFreq * 2.32) / SampleRate);
        g.Attack = 0.0;
        g.Env = 1.0;
        g.DecayMul = Math.Exp(-1.0 / (SampleRate * 1.45));
        g.PanL = (float)Math.Cos(angle);
        g.PanR = (float)Math.Sin(angle);
        g.Gain = 0.032 * velocity;
    }

    public int Read(float[] buffer, int offset, int count) {
        int frames = count / 2;
        bool hostIdle = (Environment.TickCount64 - Volatile.Read(ref _lastRenderTick)) > 250;
        bool isPaused = _paused || hostIdle;
        double volT = isPaused ? 0.0 : _volumeTarget;

        while (_qRead != _qWrite) {
            int next = (_qRead + 1) & 15;
            (int bowl, float pan, float vel) ev = _glintQueue[next];
            _qRead = next;
            if (!isPaused && volT > 0.001) {
                SpawnGlint(ev.bowl, ev.pan, ev.vel);
            }
        }

        const double twoPi = Math.PI * 2.0;

        for (int f = 0; f < frames; f++) {
            _volSmooth += (volT - _volSmooth) * 0.0004;
            _dispSmooth += (_dispersionTarget - _dispSmooth) * 0.0002;
            _focalSmooth += (_focalTarget - _focalSmooth) * 0.0002;
            _rubSmooth += (_rubEnergyTarget - _rubSmooth) * 0.0005;

            if (_volSmooth < 1e-5) {
                buffer[offset + f * 2] = 0f;
                buffer[offset + f * 2 + 1] = 0f;
                continue;
            }

            double dryL = 0.0;
            double dryR = 0.0;

            // 1. Singing rubbed-crystal armonica bowls:
            //    Higher dispersion widens the spectral detuning shimmer; higher focal cusp awakens upper bowls!
            double detuneCents = 0.0006 + 0.0028 * _dispSmooth;
            double baseGain = 0.015 * (0.65 + 0.45 * _focalSmooth + 0.55 * _rubSmooth);

            for (int b = 0; b < 6; b++) {
                _lfoPhases[b] += BowlLfoRates[b] / SampleRate;
                if (_lfoPhases[b] >= 1.0) {
                    _lfoPhases[b] -= 1.0;
                }
                double swell = 0.50 + 0.50 * Math.Sin(twoPi * _lfoPhases[b]);

                // Upper crystal bowls bloom when focal intensity or hand rubbing rises
                double registerWeight = b <= 2
                    ? 1.0 / (1.0 + 0.25 * b)
                    : (0.28 + 0.72 * Math.Clamp(_focalSmooth + _rubSmooth * 0.6, 0.0, 1.2)) / (1.0 + 0.35 * b);

                double freq = BowlFreqs[b];
                _phaseFund[b] += freq / SampleRate;
                if (_phaseFund[b] >= 1.0) {
                    _phaseFund[b] -= 1.0;
                }

                _phaseChorus[b] += (freq * (1.0 + detuneCents * (b % 2 == 0 ? 1.0 : -1.0))) / SampleRate;
                if (_phaseChorus[b] >= 1.0) {
                    _phaseChorus[b] -= 1.0;
                }

                _phaseOver[b] += (freq * 2.0) / SampleRate;
                if (_phaseOver[b] >= 1.0) {
                    _phaseOver[b] -= 1.0;
                }

                double sigA = Math.Sin(twoPi * _phaseFund[b]) * 0.62 + Math.Sin(twoPi * _phaseOver[b]) * 0.12;
                double sigB = Math.Sin(twoPi * _phaseChorus[b]) * 0.58;
                double amp = baseGain * swell * registerWeight;

                if ((b & 1) == 0) {
                    dryL += sigA * amp * 0.85 + sigB * amp * 0.35;
                    dryR += sigA * amp * 0.35 + sigB * amp * 0.85;
                } else {
                    dryL += sigB * amp * 0.85 + sigA * amp * 0.35;
                    dryR += sigB * amp * 0.35 + sigA * amp * 0.85;
                }
            }

            // 2. Soft slow-attack crystal glints when optical elements are touched/rotated
            for (int i = 0; i < _glints.Length; i++) {
                ref GlintVoice g = ref _glints[i];
                if (!g.Active) {
                    continue;
                }
                // Soft 35ms bowed attack (never a sharp click—pure rubbed glass!)
                g.Attack += (1.0 - g.Attack) * 0.0012;
                g.Env *= g.DecayMul;
                if (g.Env < 0.0003) {
                    g.Active = false;
                    continue;
                }
                g.Phase += g.Inc;
                if (g.Phase >= 1.0) {
                    g.Phase -= 1.0;
                }
                g.Phase2 += g.Inc2;
                if (g.Phase2 >= 1.0) {
                    g.Phase2 -= 1.0;
                }

                double s = (Math.Sin(twoPi * g.Phase) * 0.78 + Math.Sin(twoPi * g.Phase2) * 0.22 * g.Env) * g.Gain * g.Attack * g.Env;
                dryL += s * g.PanL;
                dryR += s * g.PanR;
            }

            // 3. 4-line Householder FDN reverberation
            float fDryL = (float)dryL;
            float fDryR = (float)dryR;

            float r0 = _del0[_dIdx0];
            float r1 = _del1[_dIdx1];
            float r2 = _del2[_dIdx2];
            float r3 = _del3[_dIdx3];

            _lp0 += (r0 - _lp0) * 0.26f;
            _lp1 += (r1 - _lp1) * 0.24f;
            _lp2 += (r2 - _lp2) * 0.22f;
            _lp3 += (r3 - _lp3) * 0.20f;

            float sum = 0.5f * (_lp0 + _lp1 + _lp2 + _lp3);
            const float fb = 0.82f;

            _del0[_dIdx0] = fDryL + (sum - _lp0) * fb;
            _del1[_dIdx1] = fDryR + (sum - _lp1) * fb;
            _del2[_dIdx2] = fDryL * 0.72f + (sum - _lp2) * fb;
            _del3[_dIdx3] = fDryR * 0.72f + (sum - _lp3) * fb;

            if (++_dIdx0 >= _del0.Length) {
                _dIdx0 = 0;
            }
            if (++_dIdx1 >= _del1.Length) {
                _dIdx1 = 0;
            }
            if (++_dIdx2 >= _del2.Length) {
                _dIdx2 = 0;
            }
            if (++_dIdx3 >= _del3.Length) {
                _dIdx3 = 0;
            }

            float wetL = (_lp0 + _lp2) * 0.30f;
            float wetR = (_lp1 + _lp3) * 0.30f;

            buffer[offset + f * 2] = (float)Math.Tanh((fDryL + wetL) * _volSmooth * 1.45);
            buffer[offset + f * 2 + 1] = (float)Math.Tanh((fDryR + wetR) * _volSmooth * 1.45);
        }

        _rubEnergyTarget *= 0.92f;
        return count;
    }
}

internal sealed class CausticAudioEngine : IDisposable {
    public CausticSynth Synth { get; } = new();
    private WasapiOut? _output;

    public void Start() {
        if (_output is not null) {
            return;
        }
        try {
            _output = new WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, 45);
            _output.Init(Synth);
            _output.Play();
        } catch {
            _output?.Dispose();
            _output = null;
        }
    }

    public void Dispose() {
        try {
            _output?.Stop();
        } catch {
        }
        try {
            _output?.Dispose();
        } catch {
        }
        _output = null;
    }
}
