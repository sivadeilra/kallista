using NAudio.Wave;

/// <summary>
/// 48 kHz stereo just-intonation glass &amp; soap-bell synthesizer for SoapBubble.
///
/// Every prime factor p maps directly to its pure harmonic ratio p / 2^floor(log2(p)):
///   p = 2 -> 1:1 (octave C)
///   p = 3 -> 3:2 (pure fifth G)
///   p = 5 -> 5:4 (pure major third E)
///   p = 7 -> 7:4 (harmonic seventh Bb)
///   p = 11 -> 11:8 (undecimal fourth F#)
///   p = 13 -> 13:8 (tridecimal sixth Ab)
///
/// When composite N = p_1^a_1 * ... * p_k^a_k snaps a new bubble arch into place,
/// its prime factors sound together as a pure just-intonation glass bell chord.
/// </summary>
internal sealed class SoapBubbleSynth : ISampleProvider {
    public const int SampleRate = 48_000;
    private const double RootC3 = 130.81278;

    private struct ChordEvent {
        public int FactorCount;
        public int P0;
        public int E0;
        public int P1;
        public int E1;
        public int P2;
        public int E2;
        public int P3;
        public int E3;
        public float Pan;
        public float Velocity;
    }

    private struct GlassVoice {
        public bool Active;
        public float PanL;
        public float PanR;
        public double Env;
        public double AttackEnv;
        public double DecayMul;
        public double ShimmerEnv;
        public double ShimmerDecayMul;
        public double PhaseFund;
        public double PhaseOct;
        public double PhaseShimmer;
        public double IncFund;
        public double IncOct;
        public double IncShimmer;
        public double Gain;
    }

    private struct PopVoice {
        public bool Active;
        public float PanL;
        public float PanR;
        public double Phase;
        public double Freq;
        public double TargetFreq;
        public double FreqGlide;
        public double Env;
        public double DecayMul;
        public double Gain;
    }

    private const int QueueMask = 63;
    private readonly ChordEvent[] _queue = new ChordEvent[QueueMask + 1];
    private volatile int _writeHead;
    private volatile int _readHead;

    private readonly GlassVoice[] _voices = new GlassVoice[32];
    private int _nextVoice;

    private readonly PopVoice[] _popVoices = new PopVoice[8];
    private int _nextPopVoice;
    private volatile int _popWriteHead;
    private volatile int _popReadHead;
    private readonly (float pan, float scale)[] _popQueue = new (float pan, float scale)[16];

    // Quiet iridescent harmonic bed: C2 (1:1), G2 (3:2), E3 (5:4), Bb3 (7:4)
    private static readonly double[] BedFreqs = {
        65.40639,
        98.10959,
        163.51598,
        228.92237,
    };
    private static readonly double[] BedLfoRates = {
        0.053,
        0.089,
        0.127,
        0.163,
    };
    private readonly double[] _bedPhases = new double[4];
    private readonly double[] _bedLfoPhases = {
        0.3,
        1.7,
        3.4,
        4.9,
    };

    private volatile float _volumeTarget = 0.50f;
    private volatile float _foamEnergyTarget = 0.25f;
    private volatile bool _paused;
    private long _lastRenderTick = Environment.TickCount64;

    private double _volumeSmooth;
    private double _foamSmooth = 0.25;

    // 4-line stereo feedback delay network for airy glass-cathedral decay
    private readonly float[] _del0 = new float[1789];
    private readonly float[] _del1 = new float[2143];
    private readonly float[] _del2 = new float[2539];
    private readonly float[] _del3 = new float[2963];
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

    public void SetFoamEnergy(float energy) {
        _foamEnergyTarget = Math.Clamp(energy, 0f, 1f);
    }

    public void NotifyFrameRendered() {
        Volatile.Write(ref _lastRenderTick, Environment.TickCount64);
    }

    public void TriggerPop(float pan, float areaScale = 1.0f) {
        int next = (_popWriteHead + 1) & 15;
        if (next == _popReadHead) {
            return;
        }
        _popQueue[next] = (Math.Clamp(pan, -0.8f, 0.8f), Math.Clamp(areaScale, 0.4f, 2.2f));
        _popWriteHead = next;
    }

    private void SpawnPopVoice(float pan, float areaScale) {
        double angle = (pan + 1.0) * (Math.PI * 0.25);
        float panL = (float)Math.Cos(angle);
        float panR = (float)Math.Sin(angle);

        // Minnaert soap-bubble pop: fast upward Helmholtz cavity chirp + soft water-droplet blip!
        ref PopVoice p = ref _popVoices[_nextPopVoice];
        _nextPopVoice = (_nextPopVoice + 1) % _popVoices.Length;

        double sizePitch = 1.0 / Math.Sqrt(Math.Max(0.35, areaScale));
        p.Active = true;
        p.PanL = panL;
        p.PanR = panR;
        p.Phase = 0.0;
        p.Freq = Math.Clamp(420.0 * sizePitch, 220.0, 900.0);
        p.TargetFreq = Math.Clamp(1680.0 * sizePitch, 880.0, 3100.0);
        p.FreqGlide = Math.Exp(-1.0 / (SampleRate * 0.011));
        p.Env = 1.0;
        p.DecayMul = Math.Exp(-1.0 / (SampleRate * 0.032));
        p.Gain = 0.095;
    }

    public void TriggerComposite(ReadOnlySpan<PrimePowerFactor> factors, float pan, float velocity = 1.0f) {
        if (factors.Length == 0) {
            return;
        }
        int next = (_writeHead + 1) & QueueMask;
        if (next == _readHead) {
            return;
        }

        ChordEvent ev = default;
        ev.FactorCount = Math.Min(4, factors.Length);
        ev.Pan = Math.Clamp(pan, -0.78f, 0.78f);
        ev.Velocity = Math.Clamp(velocity, 0.1f, 1.4f);

        ev.P0 = factors[0].Prime;
        ev.E0 = factors[0].Exponent;
        if (ev.FactorCount >= 2) {
            ev.P1 = factors[1].Prime;
            ev.E1 = factors[1].Exponent;
        }
        if (ev.FactorCount >= 3) {
            ev.P2 = factors[2].Prime;
            ev.E2 = factors[2].Exponent;
        }
        if (ev.FactorCount >= 4) {
            ev.P3 = factors[3].Prime;
            ev.E3 = factors[3].Exponent;
        }

        _queue[next] = ev;
        _writeHead = next;
    }

    private void SpawnPartial(int prime, int exponent, float pan, double chordScale) {
        double lg2 = Math.Log2(Math.Max(2, prime));
        double pitchClass = lg2 - Math.Floor(lg2);

        // Smaller primes anchor warm mid-register; higher primes & higher exponents sparkle higher.
        double octaveLift = Math.Min(2.4, 0.32 * Math.Log2(Math.Max(2, prime)) * 0.42 + 0.28 * (exponent - 1));
        double octave = Math.Floor(octaveLift) + pitchClass;
        double freq = RootC3 * Math.Pow(2.0, octave);
        while (freq > 1760.0) {
            freq *= 0.5;
        }
        while (freq < 110.0) {
            freq *= 2.0;
        }

        double angle = (pan + 1.0) * (Math.PI * 0.25);
        float panL = (float)Math.Cos(angle);
        float panR = (float)Math.Sin(angle);

        ref GlassVoice v = ref _voices[_nextVoice];
        _nextVoice = (_nextVoice + 1) % _voices.Length;

        double decaySec = 0.85 + 0.35 / (1.0 + 0.15 * exponent);
        v.Active = true;
        v.PanL = panL;
        v.PanR = panR;
        v.Env = 1.0;
        v.AttackEnv = 0.0;
        v.DecayMul = Math.Exp(-1.0 / (SampleRate * decaySec));
        v.ShimmerEnv = 1.0;
        v.ShimmerDecayMul = Math.Exp(-1.0 / (SampleRate * 0.14));
        v.IncFund = freq / SampleRate;
        v.IncOct = (freq * 2.0) / SampleRate;
        // Thin-film glass mode at 2.756x gives delicate blown-glass bell attack without harshness.
        v.IncShimmer = Math.Min(0.42, (freq * 2.756) / SampleRate);
        v.Gain = 0.046 * chordScale;
    }

    private void SpawnChord(in ChordEvent ev) {
        double scale = ev.Velocity / Math.Sqrt(Math.Max(1, ev.FactorCount));
        if (ev.FactorCount >= 1) {
            SpawnPartial(ev.P0, ev.E0, ev.Pan - 0.10f, scale);
        }
        if (ev.FactorCount >= 2) {
            SpawnPartial(ev.P1, ev.E1, ev.Pan + 0.10f, scale);
        }
        if (ev.FactorCount >= 3) {
            SpawnPartial(ev.P2, ev.E2, ev.Pan * 0.4f, scale * 1.12);
        }
        if (ev.FactorCount >= 4) {
            SpawnPartial(ev.P3, ev.E3, -ev.Pan * 0.4f, scale * 1.08);
        }
    }

    public int Read(float[] buffer, int offset, int count) {
        int frames = count / 2;
        bool hostIdle = (Environment.TickCount64 - Volatile.Read(ref _lastRenderTick)) > 250;
        bool isPaused = _paused || hostIdle;
        double volTarget = isPaused ? 0.0 : _volumeTarget;
        double foamTarget = _foamEnergyTarget;

        while (_readHead != _writeHead) {
            int next = (_readHead + 1) & QueueMask;
            ChordEvent ev = _queue[next];
            _readHead = next;
            if (!isPaused && volTarget > 0.001) {
                SpawnChord(in ev);
            }
        }

        while (_popReadHead != _popWriteHead) {
            int next = (_popReadHead + 1) & 15;
            (float pan, float scale) pev = _popQueue[next];
            _popReadHead = next;
            if (!isPaused && volTarget > 0.001) {
                SpawnPopVoice(pev.pan, pev.scale);
            }
        }

        const double twoPi = Math.PI * 2.0;

        for (int f = 0; f < frames; f++) {
            _volumeSmooth += (volTarget - _volumeSmooth) * 0.0005;
            _foamSmooth += (foamTarget - _foamSmooth) * 0.00025;

            if (_volumeSmooth < 1e-5) {
                buffer[offset + f * 2] = 0f;
                buffer[offset + f * 2 + 1] = 0f;
                continue;
            }

            // 1. Soft overtone bed (4:6:5:7 just-intonation aura)
            double bedL = 0.0;
            double bedR = 0.0;
            double bedAmp = 0.011 * (0.40 + 0.60 * _foamSmooth);
            for (int d = 0; d < 4; d++) {
                _bedLfoPhases[d] += BedLfoRates[d] / SampleRate;
                if (_bedLfoPhases[d] >= 1.0) {
                    _bedLfoPhases[d] -= 1.0;
                }
                double breathe = 0.58 + 0.42 * Math.Sin(twoPi * _bedLfoPhases[d]);

                _bedPhases[d] += BedFreqs[d] / SampleRate;
                if (_bedPhases[d] >= 1.0) {
                    _bedPhases[d] -= 1.0;
                }
                double sig = Math.Sin(twoPi * _bedPhases[d]) * breathe * bedAmp / (1.0 + 0.35 * d);
                if ((d & 1) == 0) {
                    bedL += sig * 0.80;
                    bedR += sig * 0.48;
                } else {
                    bedL += sig * 0.48;
                    bedR += sig * 0.80;
                }
            }

            // 2. Polyphonic prime-factor glass bells
            double voiceL = 0.0;
            double voiceR = 0.0;
            for (int i = 0; i < _voices.Length; i++) {
                ref GlassVoice v = ref _voices[i];
                if (!v.Active) {
                    continue;
                }

                v.AttackEnv += (1.0 - v.AttackEnv) * 0.014;
                v.Env *= v.DecayMul;
                v.ShimmerEnv *= v.ShimmerDecayMul;
                if (v.Env < 0.00025) {
                    v.Active = false;
                    continue;
                }

                v.PhaseFund += v.IncFund;
                if (v.PhaseFund >= 1.0) {
                    v.PhaseFund -= 1.0;
                }
                v.PhaseOct += v.IncOct;
                if (v.PhaseOct >= 1.0) {
                    v.PhaseOct -= 1.0;
                }
                v.PhaseShimmer += v.IncShimmer;
                if (v.PhaseShimmer >= 1.0) {
                    v.PhaseShimmer -= 1.0;
                }

                double s =
                    Math.Sin(twoPi * v.PhaseFund) * 0.76 +
                    Math.Sin(twoPi * v.PhaseOct) * 0.18 +
                    Math.Sin(twoPi * v.PhaseShimmer) * (0.14 * v.ShimmerEnv);

                double sample = s * v.Gain * v.Env * v.AttackEnv;
                voiceL += sample * v.PanL;
                voiceR += sample * v.PanR;
            }

            // 2b. Crisp Minnaert bubble-pop transients
            for (int i = 0; i < _popVoices.Length; i++) {
                ref PopVoice pv = ref _popVoices[i];
                if (!pv.Active) {
                    continue;
                }
                pv.Env *= pv.DecayMul;
                if (pv.Env < 0.0004) {
                    pv.Active = false;
                    continue;
                }
                pv.Freq = pv.TargetFreq + (pv.Freq - pv.TargetFreq) * pv.FreqGlide;
                pv.Phase += pv.Freq / SampleRate;
                if (pv.Phase >= 1.0) {
                    pv.Phase -= 1.0;
                }
                double popSample = Math.Sin(twoPi * pv.Phase) * pv.Gain * pv.Env;
                voiceL += popSample * pv.PanL;
                voiceR += popSample * pv.PanR;
            }

            float dryL = (float)(bedL + voiceL);
            float dryR = (float)(bedR + voiceR);

            // 3. 4-line Householder FDN reverb
            float r0 = _del0[_dIdx0];
            float r1 = _del1[_dIdx1];
            float r2 = _del2[_dIdx2];
            float r3 = _del3[_dIdx3];

            _lp0 += (r0 - _lp0) * 0.28f;
            _lp1 += (r1 - _lp1) * 0.26f;
            _lp2 += (r2 - _lp2) * 0.24f;
            _lp3 += (r3 - _lp3) * 0.22f;

            float sum = 0.5f * (_lp0 + _lp1 + _lp2 + _lp3);
            const float fb = 0.78f;

            _del0[_dIdx0] = dryL + (sum - _lp0) * fb;
            _del1[_dIdx1] = dryR + (sum - _lp1) * fb;
            _del2[_dIdx2] = dryL * 0.7f + (sum - _lp2) * fb;
            _del3[_dIdx3] = dryR * 0.7f + (sum - _lp3) * fb;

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

            float wetL = (_lp0 + _lp2) * 0.26f;
            float wetR = (_lp1 + _lp3) * 0.26f;

            float outL = (float)Math.Tanh((dryL + wetL) * _volumeSmooth * 1.45);
            float outR = (float)Math.Tanh((dryR + wetR) * _volumeSmooth * 1.45);

            buffer[offset + f * 2] = outL;
            buffer[offset + f * 2 + 1] = outR;
        }

        return count;
    }
}

internal sealed class SoapBubbleAudioEngine : IDisposable {
    public SoapBubbleSynth Synth { get; } = new();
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
