using NAudio.Wave;

namespace Kallista.Exhibits.GpuLeeward;

/// <summary>
/// Real-time physical synthesis for Leeward (48 kHz stereo):
/// 1. Five tuned bronze wind-chime tubes synthesized via Euler-Bernoulli free-free beam
///    modes (1 : 2.756 : 5.404 overtone ratios + slight ovality beating + soft wooden
///    clapper transient), excited only when the 3-D pendulum clapper physically strikes a tube.
/// 2. An ultra-subtle atmospheric bed: resonator-filtered wind breath and delicate high-
///    frequency quartz-grain ticks proportional to active saltation &amp; scouring.
///
/// Decoupled from WaveOutEvent so headless --probe-audio can render directly to WAV.
/// </summary>
internal sealed class LeewardSynth : ISampleProvider
{
    public const int SampleRate = 48_000;
    public const int TubeCount = 5;

    // Open suspended pentatonic tuning (D5, E5, A5, B5, E6) — luminous, zero dissonance in any cluster
    private static readonly double[] TubeFundamentals = { 587.33, 659.26, 880.00, 987.77, 1318.51 };
    // Free-free Euler-Bernoulli transverse beam modal ratios
    private static readonly double[] BeamRatios = { 1.000, 1.0014, 2.756, 5.404 };
    private static readonly double[] ModeDecays = { 4.30,  4.15,   1.75,  0.52  };

    private struct StrikeEvent
    {
        public int Tube;
        public float Velocity;
        public float Pan;
    }

    private struct ModalVoice
    {
        public bool Active;
        public int Tube;
        public float PanL, PanR;
        public double Phase0, Phase1, Phase2, Phase3;
        public double Inc0, Inc1, Inc2, Inc3;
        public double Amp0, Amp1, Amp2, Amp3;
        public double Decay0, Decay1, Decay2, Decay3;
        public double WoodAmp, WoodPhase, WoodInc, WoodDecay;
    }

    // Lock-free SPSC ring buffer for strike events from simulation thread -> audio thread
    private const int QueueMask = 31;
    private readonly StrikeEvent[] _queue = new StrikeEvent[QueueMask + 1];
    private volatile int _writeHead;
    private volatile int _readHead;

    private readonly ModalVoice[] _voices = new ModalVoice[14];

    // Sympathetic aeolian tube drone pitches (D4, A4, B4, E5 — sub-octave & fifths of the hung bronze tubes)
    private static readonly double[] AeolianFreqs = { 293.665, 440.000, 493.883, 659.255 };
    private static readonly double[] AeolianLfoRates = { 0.113, 0.171, 0.237, 0.293 };
    private readonly double[] _aeolianPhases = new double[4];
    private readonly double[] _aeolianLfoPhases = { 0.0, 1.7, 3.1, 4.8 };

    // Atmospheric control targets (written by sim thread)
    private volatile float _windTarget;
    private volatile float _turbTarget;
    private volatile float _sandTarget;
    private volatile float _slipTarget;
    private volatile bool _chimePresent = true;
    private volatile bool _enabled = true;

    private double _windSmooth;
    private double _turbSmooth;
    private double _sandSmooth;
    private double _slipSmooth;
    private double _aeolianGateSmooth = 1.0;
    private double _masterSmooth;

    // State-variable bandpass filters for subtle wind breath (2 resonators), avalanche slip (1), + silica whisper (1)
    private double _lpAir1, _bpAir1;
    private double _lpAir2, _bpAir2;
    private double _lpSlip, _bpSlip;
    private double _slipFlutterPhase;
    private double _lpSand, _bpSand;
    private double _grainTickEnv;
    private uint _rngState = 0x9E3779B9u;

    // Subtle 4-line stereo feedback delay network for spacious gallery reverb on the chimes
    private readonly float[] _del0 = new float[1523]; // ~31.7 ms
    private readonly float[] _del1 = new float[1789]; // ~37.3 ms
    private readonly float[] _del2 = new float[2069]; // ~43.1 ms
    private readonly float[] _del3 = new float[2399]; // ~49.9 ms
    private int _di0, _di1, _di2, _di3;
    private float _dlp0, _dlp1, _dlp2, _dlp3;

    public float MasterLevel { get; set; } = 0.72f;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2);

    public void SetAtmosphere(float windSpeed, float turbulence, float sandActivity, float slipActivity, bool chimePresent, bool enabled)
    {
        _windTarget = windSpeed;
        _turbTarget = turbulence;
        _sandTarget = sandActivity;
        _slipTarget = slipActivity;
        _chimePresent = chimePresent;
        _enabled = enabled;
    }

    public void TriggerStrike(int tubeIndex, float impactSpeed, float pan = 0.15f)
    {
        if ((uint)tubeIndex >= TubeCount || impactSpeed <= 0.01f) return;
        int next = (_writeHead + 1) & QueueMask;
        if (next == _readHead) return; // queue full
        _queue[_writeHead] = new StrikeEvent
        {
            Tube = tubeIndex,
            Velocity = Math.Clamp(impactSpeed, 0.01f, 1.5f),
            Pan = Math.Clamp(pan, -0.8f, 0.8f),
        };
        _writeHead = next;
    }

    private void SpawnVoice(in StrikeEvent ev)
    {
        // Pick free voice or steal quietest
        int slot = 0;
        double minEnergy = double.MaxValue;
        for (int i = 0; i < _voices.Length; i++)
        {
            if (!_voices[i].Active) { slot = i; break; }
            double e = _voices[i].Amp0 + _voices[i].Amp2;
            if (e < minEnergy) { minEnergy = e; slot = i; }
        }

        double f0 = TubeFundamentals[ev.Tube];
        // Clear, delicate bell presence (~ -11 dBFS on energetic gale strikes, soft brush on light breezes)
        double vNorm = Math.Clamp(ev.Velocity / 0.55, 0.05, 1.35);
        double gain = 0.34 * Math.Pow(vNorm, 0.78);
        double brightness = Math.Pow(vNorm, 1.25);

        float angle = (ev.Pan + 1f) * 0.25f * MathF.PI;
        ref var v = ref _voices[slot];
        v.Active = true;
        v.Tube = ev.Tube;
        v.PanL = MathF.Cos(angle);
        v.PanR = MathF.Sin(angle);

        v.Phase0 = 0.0;
        v.Phase1 = 0.25; // slight quadrature offset on beat twin
        v.Phase2 = 0.0;
        v.Phase3 = 0.0;

        v.Inc0 = 2.0 * Math.PI * (f0 * BeamRatios[0]) / SampleRate;
        v.Inc1 = 2.0 * Math.PI * (f0 * BeamRatios[1]) / SampleRate;
        v.Inc2 = 2.0 * Math.PI * (f0 * BeamRatios[2]) / SampleRate;
        v.Inc3 = 2.0 * Math.PI * (f0 * BeamRatios[3]) / SampleRate;

        // Higher tubes decay slightly faster, just like real bronze chimes
        double lenScale = Math.Sqrt(TubeFundamentals[0] / f0);
        v.Decay0 = Math.Exp(-1.0 / (SampleRate * ModeDecays[0] * lenScale));
        v.Decay1 = Math.Exp(-1.0 / (SampleRate * ModeDecays[1] * lenScale));
        v.Decay2 = Math.Exp(-1.0 / (SampleRate * ModeDecays[2] * lenScale));
        v.Decay3 = Math.Exp(-1.0 / (SampleRate * ModeDecays[3] * lenScale));

        v.Amp0 = gain * 0.62;
        v.Amp1 = gain * 0.34;
        v.Amp2 = gain * 0.28 * brightness;
        v.Amp3 = gain * 0.11 * brightness * brightness;

        // Soft wooden striker contact transient (~3.5 ms)
        v.WoodAmp = gain * 0.24 * (0.4 + 0.6 * brightness);
        v.WoodPhase = 0.0;
        v.WoodInc = 2.0 * Math.PI * (1280.0 + ev.Tube * 110.0) / SampleRate;
        v.WoodDecay = Math.Exp(-1.0 / (SampleRate * 0.0034));
    }

    public int Read(float[] buffer, int offset, int count)
    {
        while (_readHead != _writeHead)
        {
            SpawnVoice(in _queue[_readHead]);
            _readHead = (_readHead + 1) & QueueMask;
        }

        int frames = count / 2;
        double wT = _windTarget;
        double tbT = _turbTarget;
        double sT = _sandTarget;
        double slT = _slipTarget;
        double cgT = _chimePresent ? 1.0 : 0.0;
        double mT = _enabled ? MasterLevel : 0.0;

        for (int f = 0; f < frames; f++)
        {
            _windSmooth        += (wT  - _windSmooth)        * 0.00012;
            _turbSmooth        += (tbT - _turbSmooth)        * 0.00012;
            _sandSmooth        += (sT  - _sandSmooth)        * 0.00015;
            _slipSmooth        += (slT - _slipSmooth)        * 0.00010;
            _aeolianGateSmooth += (cgT - _aeolianGateSmooth) * 0.00015;
            _masterSmooth      += (mT  - _masterSmooth)      * 0.00020;

            // 1. Sum active modal chime voices
            double chimeL = 0.0, chimeR = 0.0;
            for (int i = 0; i < _voices.Length; i++)
            {
                ref var v = ref _voices[i];
                if (!v.Active) continue;

                double sig = v.Amp0 * Math.Sin(v.Phase0)
                           + v.Amp1 * Math.Sin(v.Phase1)
                           + v.Amp2 * Math.Sin(v.Phase2)
                           + v.Amp3 * Math.Sin(v.Phase3)
                           + v.WoodAmp * Math.Sin(v.WoodPhase);

                v.Phase0 += v.Inc0; if (v.Phase0 > 6.283185307) v.Phase0 -= 6.283185307;
                v.Phase1 += v.Inc1; if (v.Phase1 > 6.283185307) v.Phase1 -= 6.283185307;
                v.Phase2 += v.Inc2; if (v.Phase2 > 6.283185307) v.Phase2 -= 6.283185307;
                v.Phase3 += v.Inc3; if (v.Phase3 > 6.283185307) v.Phase3 -= 6.283185307;
                v.WoodPhase += v.WoodInc;

                v.Amp0 *= v.Decay0;
                v.Amp1 *= v.Decay1;
                v.Amp2 *= v.Decay2;
                v.Amp3 *= v.Decay3;
                v.WoodAmp *= v.WoodDecay;

                if (v.Amp0 + v.Amp1 + v.Amp2 < 1e-5)
                    v.Active = false;

                chimeL += sig * v.PanL;
                chimeR += sig * v.PanR;
            }

            // 1b. Sympathetic aeolian resonance in the hung bronze tubes when sustained wind flows past them
            double aeolianDrive = Math.Clamp((_windSmooth - 0.85) / 2.6, 0.0, 1.25) * _aeolianGateSmooth;
            double aeoL = 0.0, aeoR = 0.0;
            if (aeolianDrive > 1e-4)
            {
                double aeoEnv = 0.0105 * Math.Pow(aeolianDrive, 1.35);
                for (int a = 0; a < 4; a++)
                {
                    _aeolianPhases[a] += 6.283185307 * AeolianFreqs[a] / SampleRate;
                    if (_aeolianPhases[a] > 6.283185307) _aeolianPhases[a] -= 6.283185307;

                    _aeolianLfoPhases[a] += 6.283185307 * AeolianLfoRates[a] / SampleRate;
                    if (_aeolianLfoPhases[a] > 6.283185307) _aeolianLfoPhases[a] -= 6.283185307;

                    double wander = 0.45 + 0.55 * Math.Sin(_aeolianLfoPhases[a]);
                    double voiceWeight = (a == 0 ? 0.40 : (a == 1 ? 0.30 : (a == 2 ? 0.17 : 0.13)));
                    double sAeo = Math.Sin(_aeolianPhases[a]) * wander * voiceWeight * aeoEnv;
                    if ((a & 1) == 0) { aeoL += sAeo * 1.12; aeoR += sAeo * 0.88; }
                    else              { aeoL += sAeo * 0.88; aeoR += sAeo * 1.12; }
                }
            }

            // 2. Subtle FDN gallery reverb around chime strikes & sympathetic tube resonance
            float d0 = _del0[_di0];
            float d1 = _del1[_di1];
            float d2 = _del2[_di2];
            float d3 = _del3[_di3];

            _dlp0 += 0.32f * (d0 - _dlp0);
            _dlp1 += 0.30f * (d1 - _dlp1);
            _dlp2 += 0.28f * (d2 - _dlp2);
            _dlp3 += 0.26f * (d3 - _dlp3);

            // Householder-style feedback matrix (gain 0.72 -> ~1.6s airy tail)
            float sumD = 0.36f * (_dlp0 + _dlp1 + _dlp2 + _dlp3);
            float inL = (float)(chimeL + aeoL * 0.45);
            float inR = (float)(chimeR + aeoR * 0.45);
            _del0[_di0] = inL + (sumD - _dlp0 * 0.72f);
            _del1[_di1] = inR + (sumD - _dlp1 * 0.72f);
            _del2[_di2] = inL * 0.7f + (sumD - _dlp2 * 0.72f);
            _del3[_di3] = inR * 0.7f + (sumD - _dlp3 * 0.72f);

            if (++_di0 >= _del0.Length) _di0 = 0;
            if (++_di1 >= _del1.Length) _di1 = 0;
            if (++_di2 >= _del2.Length) _di2 = 0;
            if (++_di3 >= _del3.Length) _di3 = 0;

            double revL = (d0 + d2) * 0.14;
            double revR = (d1 + d3) * 0.14;

            // 3. Ultra-subtle wind breath & silica-on-stone whisper (-36 dB .. -24 dB)
            double wn = NextWhite();
            double windNorm = Math.Clamp(_windSmooth / 3.4, 0.0, 1.25);
            double airGain = 0.0055 + 0.024 * Math.Pow(windNorm, 1.75) * (0.55 + 0.45 * Math.Clamp(_turbSmooth, 0.0, 1.0));

            // Resonator 1: warm low hollow air (~210..340 Hz)
            double fAir1 = 2.0 * Math.Sin(Math.PI * (205.0 + 130.0 * windNorm) / SampleRate);
            _lpAir1 += fAir1 * _bpAir1;
            double hp1 = wn - _lpAir1 - 0.28 * _bpAir1;
            _bpAir1 += fAir1 * hp1;

            // Resonator 2: soft edge whistle around stone facets (~520..920 Hz)
            double fAir2 = 2.0 * Math.Sin(Math.PI * (490.0 + 420.0 * windNorm) / SampleRate);
            _lpAir2 += fAir2 * _bpAir2;
            double hp2 = wn - _lpAir2 - 0.22 * _bpAir2;
            _bpAir2 += fAir2 * hp2;

            double breath = (_bpAir1 * 0.68 + _bpAir2 * 0.32) * airGain;

            // Delicate quartz sand micro-patter (high bandpass ~4.6 kHz + sparse grain ticks)
            double sandNorm = Math.Clamp(_sandSmooth, 0.0, 1.5);
            if (sandNorm > 0.04 && NextUnit() < 0.0018 * sandNorm * (0.4 + windNorm))
                _grainTickEnv = Math.Max(_grainTickEnv, (0.25 + 0.75 * NextUnit()) * 0.016 * sandNorm);
            _grainTickEnv *= 0.965; // ~0.7 ms crisp micro-grain tick

            double fSand = 2.0 * Math.Sin(Math.PI * 4600.0 / SampleRate);
            _lpSand += fSand * _bpSand;
            double hpS = (wn * (0.0035 * sandNorm) + wn * _grainTickEnv) - _lpSand - 0.35 * _bpSand;
            _bpSand += fSand * hpS;

            // Hushed granular avalanche & stone-dissolution slip (~1.25 kHz dry sliding cascade)
            double slipNorm = Math.Clamp(_slipSmooth, 0.0, 1.5);
            _slipFlutterPhase += 6.283185307 * 3.4 / SampleRate;
            if (_slipFlutterPhase > 6.283185307) _slipFlutterPhase -= 6.283185307;
            double slipMod = 0.78 + 0.22 * Math.Sin(_slipFlutterPhase);
            double fSlip = 2.0 * Math.Sin(Math.PI * (1180.0 + 240.0 * slipNorm) / SampleRate);
            _lpSlip += fSlip * _bpSlip;
            double hpSl = (wn * 0.013 * slipNorm * slipMod) - _lpSlip - 0.42 * _bpSlip;
            _bpSlip += fSlip * hpSl;

            double outL = (chimeL + aeoL + revL + breath * 0.95 + _bpSand * 0.90 + _bpSlip * 0.94) * _masterSmooth;
            double outR = (chimeR + aeoR + revR + breath * 1.05 + _bpSand * 1.10 + _bpSlip * 1.06) * _masterSmooth;

            buffer[offset + 2 * f]     = (float)Math.Tanh(outL);
            buffer[offset + 2 * f + 1] = (float)Math.Tanh(outR);
        }

        return count;
    }

    private double NextUnit()
    {
        _rngState ^= _rngState << 13;
        _rngState ^= _rngState >> 17;
        _rngState ^= _rngState << 5;
        return (_rngState & 0x00FFFFFFu) / 16777216.0;
    }

    private double NextWhite() => NextUnit() * 2.0 - 1.0;
}

internal sealed class LeewardAudioOutput : IDisposable
{
    private WaveOutEvent? _waveOut;

    public LeewardSynth Synth { get; } = new();

    public void StartLive()
    {
        try
        {
            _waveOut = new WaveOutEvent { DesiredLatency = 90, NumberOfBuffers = 3 };
            _waveOut.Init(Synth);
            _waveOut.Play();
        }
        catch
        {
            // Clean headless / no-soundcard fallback
            _waveOut?.Dispose();
            _waveOut = null;
        }
    }

    public void Dispose()
    {
        try { _waveOut?.Stop(); } catch { }
        _waveOut?.Dispose();
        _waveOut = null;
    }
}
