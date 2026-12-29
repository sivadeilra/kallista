using NAudio.Wave;

/// <summary>
/// Real-time 48 kHz stereo synthesis for Hailstone:
/// Maps Collatz arithmetic directly into Pythagorean acoustics:
///   - Division by 2 (n -> n/2) is an exact 2:1 octave descent (pitch class invariant).
///   - Multiplication by 3 + 1 (n -> 3n+1) is a 3:2 Pythagorean fifth ascent plus the
///     microscopic +1 comma log2(1 + 1/(3n)) that vanishes at high altitude and bends
///     into pure consonance as trajectories fall home to 1.
/// </summary>
internal sealed class HailstoneSynth : ISampleProvider {
    public const int SampleRate = 48_000;
    private const double RootD3 = 146.83238;

    private struct StepEvent {
        public double Log2Value;
        public bool IsOddSurge;
        public bool IsRootArrival;
        public float Pan;
    }

    private struct ShepardVoice {
        public bool Active;
        public float PanL;
        public float PanR;
        public double Env;
        public double AttackEnv;
        public double DecayMul;
        public double Phase0;
        public double Phase1;
        public double Phase2;
        public double Phase3;
        public double Inc0;
        public double Inc1;
        public double Inc2;
        public double Inc3;
        public double Gain0;
        public double Gain1;
        public double Gain2;
        public double Gain3;
    }

    private const int QueueMask = 63;
    private readonly StepEvent[] _queue = new StepEvent[QueueMask + 1];
    private volatile int _writeHead;
    private volatile int _readHead;

    private readonly ShepardVoice[] _voices = new ShepardVoice[20];
    private int _nextVoice;

    // Stacked 3:2 Pythagorean fifths (D3, A3, E4, B4) — the eigen-chord of x3 and /2.
    private static readonly double[] DroneFreqs = {
        146.83238,
        220.24857,
        330.37286,
        495.55928,
    };
    private static readonly double[] DroneLfoRates = {
        0.071,
        0.113,
        0.149,
        0.193,
    };
    private readonly double[] _dronePhases = new double[4];
    private readonly double[] _droneLfoPhases = {
        0.2,
        1.9,
        3.6,
        5.1,
    };

    // Root cadence voice (D2 + A2 + D3 + A3) triggered when a hailstone reaches 1.
    private double _cadenceEnv;
    private double _cadenceAttack;
    private double _cadPhase0;
    private double _cadPhase1;
    private double _cadPhase2;
    private double _cadPhase3;

    private volatile float _volumeTarget = 0.55f;
    private volatile float _stormEnergyTarget = 0.35f;
    private volatile bool _paused;

    private double _volumeSmooth;
    private double _stormSmooth = 0.35;

    // 4-line stereo feedback delay network for warm museum reverberation.
    private readonly float[] _del0 = new float[1607];
    private readonly float[] _del1 = new float[1931];
    private readonly float[] _del2 = new float[2267];
    private readonly float[] _del3 = new float[2657];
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

    public void SetStormEnergy(float energy) {
        _stormEnergyTarget = Math.Clamp(energy, 0f, 1f);
    }

    public void TriggerStep(ulong value, bool isOddSurge, float pan) {
        int next = (_writeHead + 1) & QueueMask;
        if (next == _readHead) {
            return;
        }
        double lg2 = Math.Log2(Math.Max(1UL, value));
        _queue[next] = new StepEvent {
            Log2Value = lg2,
            IsOddSurge = isOddSurge,
            IsRootArrival = value == 1UL,
            Pan = Math.Clamp(pan, -0.75f, 0.75f),
        };
        _writeHead = next;
    }

    private void SpawnVoice(in StepEvent ev) {
        if (ev.IsRootArrival) {
            _cadenceEnv = 1.0;
            _cadenceAttack = 0.0;
        }

        double lg2 = ev.Log2Value;
        double pitchClass = lg2 - Math.Floor(lg2);

        // Shepard bell center rises gently with numeric altitude log2(n).
        double centerOctave = 1.15 + 0.95 * Math.Tanh(lg2 / 18.0);
        double baseAmp = ev.IsOddSurge ? 0.068 : 0.042;
        double decaySeconds = ev.IsOddSurge ? 0.85 : 0.55;

        double angle = (ev.Pan + 1.0) * (Math.PI * 0.25);
        float panL = (float)Math.Cos(angle);
        float panR = (float)Math.Sin(angle);

        ref ShepardVoice v = ref _voices[_nextVoice];
        _nextVoice = (_nextVoice + 1) % _voices.Length;

        v.Active = true;
        v.PanL = panL;
        v.PanR = panR;
        v.Env = 1.0;
        v.AttackEnv = 0.0;
        v.DecayMul = Math.Exp(-1.0 / (SampleRate * decaySeconds));

        for (int m = 0; m < 4; m++) {
            double oct = m + pitchClass;
            double freq = RootD3 * Math.Pow(2.0, oct);
            double dist = (oct - centerOctave) / 1.18;
            double weight = Math.Exp(-0.5 * dist * dist) * baseAmp;
            if (ev.IsOddSurge && m >= 2) {
                weight *= 1.28;
            }
            double inc = Math.Tau * freq / SampleRate;

            switch (m) {
                case 0:
                    v.Inc0 = inc;
                    v.Gain0 = weight;
                    break;
                case 1:
                    v.Inc1 = inc;
                    v.Gain1 = weight;
                    break;
                case 2:
                    v.Inc2 = inc;
                    v.Gain2 = weight;
                    break;
                case 3:
                    v.Inc3 = inc;
                    v.Gain3 = weight;
                    break;
            }
        }
    }

    public int Read(float[] buffer, int offset, int count) {
        while (_readHead != _writeHead) {
            int r = (_readHead + 1) & QueueMask;
            StepEvent ev = _queue[r];
            _readHead = r;
            if (!_paused && _volumeTarget > 0.001f) {
                SpawnVoice(in ev);
            }
        }

        double targetVol = _paused ? 0.0 : _volumeTarget;
        int frames = count / 2;
        const double invSr = 1.0 / SampleRate;
        const double cadInc0 = Math.Tau * 73.41619 / SampleRate;
        const double cadInc1 = Math.Tau * 110.12429 / SampleRate;
        const double cadInc2 = Math.Tau * 146.83238 / SampleRate;
        const double cadInc3 = Math.Tau * 220.24857 / SampleRate;
        double cadDecay = Math.Exp(-1.0 / (SampleRate * 2.35));

        for (int i = 0; i < frames; i++) {
            _volumeSmooth += (targetVol - _volumeSmooth) * 0.0008;
            _stormSmooth += (_stormEnergyTarget - _stormSmooth) * 0.0004;

            double dryL = 0.0;
            double dryR = 0.0;

            // 1. Active Shepard-Pythagorean hailstone step voices
            for (int vIdx = 0; vIdx < _voices.Length; vIdx++) {
                ref ShepardVoice v = ref _voices[vIdx];
                if (!v.Active) {
                    continue;
                }

                v.AttackEnv += (1.0 - v.AttackEnv) * 0.012;
                v.Env *= v.DecayMul;
                if (v.Env < 0.00025) {
                    v.Active = false;
                    continue;
                }

                v.Phase0 += v.Inc0;
                if (v.Phase0 >= Math.Tau) v.Phase0 -= Math.Tau;
                v.Phase1 += v.Inc1;
                if (v.Phase1 >= Math.Tau) v.Phase1 -= Math.Tau;
                v.Phase2 += v.Inc2;
                if (v.Phase2 >= Math.Tau) v.Phase2 -= Math.Tau;
                v.Phase3 += v.Inc3;
                if (v.Phase3 >= Math.Tau) v.Phase3 -= Math.Tau;

                double sig =
                    Math.Sin(v.Phase0) * v.Gain0 +
                    Math.Sin(v.Phase1) * v.Gain1 +
                    Math.Sin(v.Phase2) * v.Gain2 +
                    Math.Sin(v.Phase3) * v.Gain3;

                double env = v.AttackEnv * v.Env;
                double sample = sig * env;
                dryL += sample * v.PanL;
                dryR += sample * v.PanR;
            }

            // 2. Warm root-arrival cadence (1 <- 2 <- 4 <- 8 <- 16)
            if (_cadenceEnv > 0.0002) {
                _cadenceAttack += (1.0 - _cadenceAttack) * 0.0025;
                _cadenceEnv *= cadDecay;
                _cadPhase0 += cadInc0;
                if (_cadPhase0 >= Math.Tau) _cadPhase0 -= Math.Tau;
                _cadPhase1 += cadInc1;
                if (_cadPhase1 >= Math.Tau) _cadPhase1 -= Math.Tau;
                _cadPhase2 += cadInc2;
                if (_cadPhase2 >= Math.Tau) _cadPhase2 -= Math.Tau;
                _cadPhase3 += cadInc3;
                if (_cadPhase3 >= Math.Tau) _cadPhase3 -= Math.Tau;

                double cad =
                    Math.Sin(_cadPhase0) * 0.052 +
                    Math.Sin(_cadPhase1) * 0.034 +
                    Math.Sin(_cadPhase2) * 0.028 +
                    Math.Sin(_cadPhase3) * 0.016;
                double cSample = cad * _cadenceAttack * _cadenceEnv;
                dryL += cSample;
                dryR += cSample;
            }

            // 3. Whisper-quiet stacked-fifths sympathetic canopy bed
            double droneGain = 0.011 * (0.55 + 0.45 * _stormSmooth);
            for (int d = 0; d < 4; d++) {
                _dronePhases[d] += Math.Tau * DroneFreqs[d] * invSr;
                if (_dronePhases[d] >= Math.Tau) _dronePhases[d] -= Math.Tau;
                _droneLfoPhases[d] += Math.Tau * DroneLfoRates[d] * invSr;
                if (_droneLfoPhases[d] >= Math.Tau) _droneLfoPhases[d] -= Math.Tau;

                double lfo = 0.55 + 0.45 * Math.Sin(_droneLfoPhases[d]);
                double s = Math.Sin(_dronePhases[d]) * droneGain * lfo / (1.0 + 0.45 * d);
                if ((d & 1) == 0) {
                    dryL += s * 0.85;
                    dryR += s * 0.55;
                } else {
                    dryL += s * 0.55;
                    dryR += s * 0.85;
                }
            }

            // 4. 4-line Hadamard stereo feedback delay network (spacious nocturnal hall)
            float r0 = _del0[_dIdx0];
            float r1 = _del1[_dIdx1];
            float r2 = _del2[_dIdx2];
            float r3 = _del3[_dIdx3];

            _lp0 += 0.28f * (r0 - _lp0);
            _lp1 += 0.28f * (r1 - _lp1);
            _lp2 += 0.25f * (r2 - _lp2);
            _lp3 += 0.25f * (r3 - _lp3);

            const float fb = 0.41f;
            float sSum = _lp0 + _lp1 + _lp2 + _lp3;
            float inL = (float)dryL * 0.42f;
            float inR = (float)dryR * 0.42f;

            _del0[_dIdx0] = inL + fb * (0.5f * sSum - _lp0);
            _del1[_dIdx1] = inR + fb * (0.5f * sSum - _lp1);
            _del2[_dIdx2] = inL + fb * (0.5f * sSum - _lp2);
            _del3[_dIdx3] = inR + fb * (0.5f * sSum - _lp3);

            if (++_dIdx0 >= _del0.Length) _dIdx0 = 0;
            if (++_dIdx1 >= _del1.Length) _dIdx1 = 0;
            if (++_dIdx2 >= _del2.Length) _dIdx2 = 0;
            if (++_dIdx3 >= _del3.Length) _dIdx3 = 0;

            double outL = (dryL + 0.48 * (_lp0 + _lp2)) * _volumeSmooth;
            double outR = (dryR + 0.48 * (_lp1 + _lp3)) * _volumeSmooth;

            buffer[offset + i * 2] = (float)Math.Tanh(outL);
            buffer[offset + i * 2 + 1] = (float)Math.Tanh(outR);
        }

        return count;
    }
}

internal sealed class HailstoneAudio : IDisposable {
    private readonly HailstoneSynth _synth = new();
    private WaveOutEvent? _waveOut;

    public HailstoneSynth Synth => _synth;

    public void Start() {
        try {
            _waveOut = new WaveOutEvent {
                DesiredLatency = 90,
                NumberOfBuffers = 3,
            };
            _waveOut.Init(_synth);
            _waveOut.Play();
        } catch {
            _waveOut?.Dispose();
            _waveOut = null;
        }
    }

    public void Dispose() {
        try {
            _waveOut?.Stop();
            _waveOut?.Dispose();
        } catch {
        }
        _waveOut = null;
    }
}
