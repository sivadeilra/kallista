using NAudio.Wave;

namespace Kallista.Exhibits.GpuLittoral;

/// <summary>
/// Real-time 48 kHz stereo shoreline &amp; witness synthesis for Littoral:
/// 1. Deeper sea-bronze modal chimes (A4–B4–E5–F#5–B5) + subtle sympathetic aeolian fifths.
/// 2. Advancing surf bore roar (95–280 Hz ocean body + 650–1900 Hz breaking whitewater wash),
///    driven directly by live GPU breaking-roller energy and panning seaward-to-shoreward.
/// 3. Retreating backwash effervescent foam fizz (3.2–6.8 kHz bubble crackle) + wet-sand /
///    shingle drawdown whisper (~1.35 kHz) driven by live GPU backwash momentum &amp; foam.
/// </summary>
internal sealed class LittoralSynth : ISampleProvider
{
    public const int SampleRate = 48_000;
    public const int TubeCount = 5;

    // Deeper suspended pentatonic tuning (A4, B4, E5, F#5, B5)
    private static readonly double[] TubeFundamentals = { 440.00, 493.88, 659.26, 739.99, 987.77 };
    private static readonly double[] BeamRatios = { 1.000, 1.0013, 2.756, 5.404 };
    private static readonly double[] ModeDecays = { 4.80,  4.65,   1.95,  0.58  };

    private static readonly double[] AeolianFreqs = { 220.00, 329.63, 440.00, 493.88 };
    private static readonly double[] AeolianLfoRates = { 0.097, 0.149, 0.211, 0.263 };
    private readonly double[] _aeolianPhases = new double[4];
    private readonly double[] _aeolianLfoPhases = { 0.0, 1.8, 3.3, 4.9 };

    private struct StrikeEvent
    {
        public int Tube;
        public float Velocity;
        public float Pan;
    }

    private struct ModalVoice
    {
        public bool Active;
        public float PanL, PanR;
        public double Phase0, Phase1, Phase2, Phase3;
        public double Inc0, Inc1, Inc2, Inc3;
        public double Amp0, Amp1, Amp2, Amp3;
        public double Decay0, Decay1, Decay2, Decay3;
        public double WoodAmp, WoodPhase, WoodInc, WoodDecay;
    }

    private const int QueueMask = 31;
    private readonly StrikeEvent[] _queue = new StrikeEvent[QueueMask + 1];
    private volatile int _writeHead;
    private volatile int _readHead;
    private readonly ModalVoice[] _voices = new ModalVoice[14];

    // Live hydrodynamic & coastal control targets
    private volatile float _surfBreakTarget;    // [0..1.5] advancing breaking-bore energy
    private volatile float _backwashTarget;     // [0..1.5] retreating gravity backwash + shingle hiss
    private volatile float _foamFizzTarget;     // [0..1.5] stranded/receding seafoam bubble fizz
    private volatile float _surfPanTarget;      // [-0.6..+0.6] seaward (-X) to shoreward (+X) bore position
    private volatile float _breezeTarget;
    private volatile bool _chimePresent = true;
    private volatile bool _enabled = true;

    private double _surfSmooth;
    private double _backwashSmooth;
    private double _foamSmooth;
    private double _panSmooth;
    private double _breezeSmooth;
    private double _chimeGateSmooth = 1.0;
    private double _masterSmooth;

    // State-variable resonators: low swell body, breaking crest wash, receding shingle, high foam fizz
    private double _lpSwell, _bpSwell;
    private double _lpCrest, _bpCrest;
    private double _lpDraw,  _bpDraw;
    private double _lpFizz,  _bpFizz;
    private double _bubblePopEnv;
    private uint _rngState = 0x85EBCA6Bu;

    // 4-line stereo FDN reverb
    private readonly float[] _del0 = new float[1607];
    private readonly float[] _del1 = new float[1879];
    private readonly float[] _del2 = new float[2153];
    private readonly float[] _del3 = new float[2477];
    private int _di0, _di1, _di2, _di3;
    private float _dlp0, _dlp1, _dlp2, _dlp3;

    public float MasterLevel { get; set; } = 0.74f;
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2);

    public void SetShoreState(
        float surfBreak,
        float backwashFlow,
        float foamFizz,
        float surfPan,
        float breezeSpeed,
        bool chimePresent,
        bool enabled)
    {
        _surfBreakTarget = surfBreak;
        _backwashTarget = backwashFlow;
        _foamFizzTarget = foamFizz;
        _surfPanTarget = Math.Clamp(surfPan, -0.65f, 0.65f);
        _breezeTarget = breezeSpeed;
        _chimePresent = chimePresent;
        _enabled = enabled;
    }

    public void TriggerStrike(int tubeIndex, float impactSpeed, float pan = -0.25f)
    {
        if ((uint)tubeIndex >= TubeCount || impactSpeed <= 0.01f) return;
        int next = (_writeHead + 1) & QueueMask;
        if (next == _readHead) return;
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
        int slot = 0;
        double minEnergy = double.MaxValue;
        for (int i = 0; i < _voices.Length; i++)
        {
            if (!_voices[i].Active) { slot = i; break; }
            double e = _voices[i].Amp0 + _voices[i].Amp2;
            if (e < minEnergy) { minEnergy = e; slot = i; }
        }

        double f0 = TubeFundamentals[ev.Tube];
        double vNorm = Math.Clamp(ev.Velocity / 0.55, 0.05, 1.35);
        double gain = 0.30 * Math.Pow(vNorm, 0.78);
        double brightness = Math.Pow(vNorm, 1.25);

        float angle = (ev.Pan + 1f) * 0.25f * MathF.PI;
        ref var v = ref _voices[slot];
        v.Active = true;
        v.PanL = MathF.Cos(angle);
        v.PanR = MathF.Sin(angle);
        v.Phase0 = 0.0; v.Phase1 = 0.25; v.Phase2 = 0.0; v.Phase3 = 0.0;

        v.Inc0 = 2.0 * Math.PI * (f0 * BeamRatios[0]) / SampleRate;
        v.Inc1 = 2.0 * Math.PI * (f0 * BeamRatios[1]) / SampleRate;
        v.Inc2 = 2.0 * Math.PI * (f0 * BeamRatios[2]) / SampleRate;
        v.Inc3 = 2.0 * Math.PI * (f0 * BeamRatios[3]) / SampleRate;

        double lenScale = Math.Sqrt(TubeFundamentals[0] / f0);
        v.Decay0 = Math.Exp(-1.0 / (SampleRate * ModeDecays[0] * lenScale));
        v.Decay1 = Math.Exp(-1.0 / (SampleRate * ModeDecays[1] * lenScale));
        v.Decay2 = Math.Exp(-1.0 / (SampleRate * ModeDecays[2] * lenScale));
        v.Decay3 = Math.Exp(-1.0 / (SampleRate * ModeDecays[3] * lenScale));

        v.Amp0 = gain * 0.62;
        v.Amp1 = gain * 0.34;
        v.Amp2 = gain * 0.26 * brightness;
        v.Amp3 = gain * 0.10 * brightness * brightness;

        v.WoodAmp = gain * 0.22 * (0.4 + 0.6 * brightness);
        v.WoodPhase = 0.0;
        v.WoodInc = 2.0 * Math.PI * (1120.0 + ev.Tube * 95.0) / SampleRate;
        v.WoodDecay = Math.Exp(-1.0 / (SampleRate * 0.0036));
    }

    public int Read(float[] buffer, int offset, int count)
    {
        while (_readHead != _writeHead)
        {
            SpawnVoice(in _queue[_readHead]);
            _readHead = (_readHead + 1) & QueueMask;
        }

        int frames = count / 2;
        double sT  = _surfBreakTarget;
        double bwT = _backwashTarget;
        double fmT = _foamFizzTarget;
        double pT  = _surfPanTarget;
        double brT = _breezeTarget;
        double cgT = _chimePresent ? 1.0 : 0.0;
        double mT  = _enabled ? MasterLevel : 0.0;

        for (int f = 0; f < frames; f++)
        {
            _surfSmooth      += (sT  - _surfSmooth)      * 0.00010;
            _backwashSmooth  += (bwT - _backwashSmooth)  * 0.00010;
            _foamSmooth      += (fmT - _foamSmooth)      * 0.00012;
            _panSmooth       += (pT  - _panSmooth)       * 0.00008;
            _breezeSmooth    += (brT - _breezeSmooth)    * 0.00012;
            _chimeGateSmooth += (cgT - _chimeGateSmooth) * 0.00015;
            _masterSmooth    += (mT  - _masterSmooth)    * 0.00020;

            // 1. Sea-bronze chime voices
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

                v.Amp0 *= v.Decay0; v.Amp1 *= v.Decay1; v.Amp2 *= v.Decay2; v.Amp3 *= v.Decay3;
                v.WoodAmp *= v.WoodDecay;
                if (v.Amp0 + v.Amp1 + v.Amp2 < 1e-5) v.Active = false;

                chimeL += sig * v.PanL;
                chimeR += sig * v.PanR;
            }

            // 1b. Sympathetic sea-breeze tube hum
            double aeoDrive = Math.Clamp((_breezeSmooth - 0.80) / 2.5, 0.0, 1.2) * _chimeGateSmooth;
            double aeoL = 0.0, aeoR = 0.0;
            if (aeoDrive > 1e-4)
            {
                double aeoEnv = 0.0085 * Math.Pow(aeoDrive, 1.35);
                for (int a = 0; a < 4; a++)
                {
                    _aeolianPhases[a] += 6.283185307 * AeolianFreqs[a] / SampleRate;
                    if (_aeolianPhases[a] > 6.283185307) _aeolianPhases[a] -= 6.283185307;
                    _aeolianLfoPhases[a] += 6.283185307 * AeolianLfoRates[a] / SampleRate;
                    if (_aeolianLfoPhases[a] > 6.283185307) _aeolianLfoPhases[a] -= 6.283185307;

                    double wander = 0.45 + 0.55 * Math.Sin(_aeolianLfoPhases[a]);
                    double wVoice = (a == 0 ? 0.42 : (a == 1 ? 0.28 : (a == 2 ? 0.18 : 0.12)));
                    double sAeo = Math.Sin(_aeolianPhases[a]) * wander * wVoice * aeoEnv;
                    if ((a & 1) == 0) { aeoL += sAeo * 1.1; aeoR += sAeo * 0.9; }
                    else              { aeoL += sAeo * 0.9; aeoR += sAeo * 1.1; }
                }
            }

            // 2. Gallery FDN reverb
            float d0 = _del0[_di0], d1 = _del1[_di1], d2 = _del2[_di2], d3 = _del3[_di3];
            _dlp0 += 0.30f * (d0 - _dlp0); _dlp1 += 0.28f * (d1 - _dlp1);
            _dlp2 += 0.26f * (d2 - _dlp2); _dlp3 += 0.24f * (d3 - _dlp3);
            float sumD = 0.36f * (_dlp0 + _dlp1 + _dlp2 + _dlp3);
            float inL = (float)(chimeL + aeoL * 0.5), inR = (float)(chimeR + aeoR * 0.5);
            _del0[_di0] = inL + (sumD - _dlp0 * 0.72f);
            _del1[_di1] = inR + (sumD - _dlp1 * 0.72f);
            _del2[_di2] = inL * 0.7f + (sumD - _dlp2 * 0.72f);
            _del3[_di3] = inR * 0.7f + (sumD - _dlp3 * 0.72f);
            if (++_di0 >= _del0.Length) _di0 = 0;
            if (++_di1 >= _del1.Length) _di1 = 0;
            if (++_di2 >= _del2.Length) _di2 = 0;
            if (++_di3 >= _del3.Length) _di3 = 0;
            double revL = (d0 + d2) * 0.14, revR = (d1 + d3) * 0.14;

            // 3. Advancing Surf Bore & Retreating Backwash / Foam Synthesis
            double wn = NextWhite();
            double surf = Math.Clamp(_surfSmooth, 0.0, 1.5);
            double backwash = Math.Clamp(_backwashSmooth, 0.0, 1.5);
            double foam = Math.Clamp(_foamSmooth, 0.0, 1.5);

            // Low ocean swell body (135..260 Hz)
            double fSwell = 2.0 * Math.Sin(Math.PI * (135.0 + 115.0 * surf) / SampleRate);
            _lpSwell += fSwell * _bpSwell;
            _bpSwell += fSwell * (wn - _lpSwell - 0.36 * _bpSwell);
            double swellSig = _lpSwell * (0.016 + 0.055 * surf);

            // Breaking whitewater crest wash (680..1550 Hz)
            double fCrest = 2.0 * Math.Sin(Math.PI * (680.0 + 780.0 * surf) / SampleRate);
            _lpCrest += fCrest * _bpCrest;
            _bpCrest += fCrest * (wn - _lpCrest - 0.52 * _bpCrest);
            double crestSig = _bpCrest * (0.048 * Math.Pow(surf, 1.20));

            // Retreating wet-sand / shingle drawdown whisper (~1320 Hz)
            double fDraw = 2.0 * Math.Sin(Math.PI * (1180.0 + 340.0 * backwash) / SampleRate);
            _lpDraw += fDraw * _bpDraw;
            _bpDraw += fDraw * (wn - _lpDraw - 0.45 * _bpDraw);
            double drawSig = _bpDraw * (0.038 * backwash);

            // Effervescent receding seafoam bubble fizz (~4.8 kHz + sparse micro-bubble pops)
            if (foam > 0.03 && NextUnit() < 0.0032 * foam)
                _bubblePopEnv = Math.Max(_bubblePopEnv, (0.3 + 0.7 * NextUnit()) * 0.015 * foam);
            _bubblePopEnv *= 0.960;

            double fFizz = 2.0 * Math.Sin(Math.PI * 4850.0 / SampleRate);
            _lpFizz += fFizz * _bpFizz;
            _bpFizz += fFizz * ((wn * (0.0045 * foam) + wn * _bubblePopEnv) - _lpFizz - 0.40 * _bpFizz);

            double panAngle = (_panSmooth * 0.65 + 1.0) * 0.25 * Math.PI;
            double surfPanL = Math.Cos(panAngle), surfPanR = Math.Sin(panAngle);

            double waterL = (swellSig + crestSig) * surfPanL + drawSig * 1.06 + _bpFizz * 0.94;
            double waterR = (swellSig + crestSig) * surfPanR + drawSig * 0.94 + _bpFizz * 1.06;

            double outL = (chimeL + aeoL + revL + waterL) * _masterSmooth;
            double outR = (chimeR + aeoR + revR + waterR) * _masterSmooth;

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

internal sealed class LittoralAudioOutput : IDisposable
{
    private WaveOutEvent? _waveOut;
    public LittoralSynth Synth { get; } = new();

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
