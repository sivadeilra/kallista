using System.Diagnostics;
using NAudio.Wave;

/// <summary>
/// Synthesizes the crystalline "singing porcelain" (kai pian 開片) pings heard when a
/// newly fired celadon vessel cools out of the kiln: each crack nucleation and 90-degree
/// T-junction arrest excites high-Q inharmonic ceramic bowl modes (1.00 : 2.27 : 3.86 : 5.63)
/// whose fundamental pitch rises as uncracked glaze islands subdivide smaller and smaller,
/// settling into earned silence once kiln stress falls below fracture toughness.
/// </summary>
internal sealed class FractureSynth : ISampleProvider {
    private const int SampleRate = 48_000;
    private const int MaxPingVoices = 16;

    // Authentic thin-walled porcelain vessel modal ratios (Rossing, Acoustics of Bells & Bowls)
    private static readonly double[] CeramicRatios = {
        1.000,
        2.274,
        3.862,
        5.631,
    };

    private static readonly double[] CeramicGains = {
        1.00,
        0.52,
        0.26,
        0.12,
    };

    private static readonly double[] CeramicDecays = {
        1.00,
        1.65,
        2.50,
        3.80,
    };

    // Pentatonic Song-celadon modal scale degrees (Hz around C5..D7) so overlapping pings harmonize!
    private static readonly double[] ScaleSemitones = {
        0.0,
        2.0,
        4.0,
        7.0,
        9.0,
        12.0,
        14.0,
        16.0,
        19.0,
        21.0,
        24.0,
        26.0,
    };

    private struct PingVoice {
        public bool Active;
        public double BaseFreq;
        public double Phase0;
        public double Phase1;
        public double Phase2;
        public double Phase3;
        public float Env0;
        public float Env1;
        public float Env2;
        public float Env3;
        public float ClickEnv;
        public float DecayBase;
        public float PanL;
        public float PanR;
    }

    private readonly object _voiceLock = new();
    private readonly PingVoice[] _voices = new PingVoice[MaxPingVoices];
    private int _nextSlot;
    private uint _noiseState = 0x7391_A54Du;

    private volatile float _masterVolume = 0.52f;
    private volatile float _tensionHum;
    private volatile int _materialMode; // 0=Celadon, 1=Kintsugi, 2=Basalt, 3=MoonIvory
    private double _humPhaseA;
    private double _humPhaseB;

    // 4-line Householder kiln-chamber reverb
    private readonly float[] _rev0 = new float[2089];
    private readonly float[] _rev1 = new float[2677];
    private readonly float[] _rev2 = new float[3323];
    private readonly float[] _rev3 = new float[4099];
    private int _rIdx0;
    private int _rIdx1;
    private int _rIdx2;
    private int _rIdx3;
    private float _lp0;
    private float _lp1;
    private float _lp2;
    private float _lp3;

    // Host-pause / TourGuide watchdog
    private long _lastFrameTick = Stopwatch.GetTimestamp();
    private float _activityGain = 1f;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2);

    public void NotifyFrameRendered() {
        Volatile.Write(ref _lastFrameTick, Stopwatch.GetTimestamp());
    }

    public void SetVolume(float volume) {
        _masterVolume = Math.Clamp(volume, 0f, 1f);
    }

    public void SetMaterialMode(int mode) {
        _materialMode = Math.Clamp(mode, 0, 3);
    }

    public void SetActiveTension(float activeTipStress) {
        _tensionHum = Math.Clamp(activeTipStress, 0f, 1f);
    }

    /// <summary>
    /// Excites a porcelain ping! <paramref name="shardScale"/> in [0..1] (1 = large early crack,
    /// 0 = tiny late filigree craze) maps large early cracks to warm mid-register vessel tones
    /// and late hair-fine cracks to crystalline high harmonics.
    /// </summary>
    public void TriggerCrackPing(float shardScale, float pan, float intensity) {
        if (_masterVolume <= 0.001f || intensity <= 0.01f) {
            return;
        }

        int mat = _materialMode;
        float size = Math.Clamp(shardScale, 0f, 1f);
        int maxIdx = ScaleSemitones.Length - 1;
        float rawIdx = (1f - size) * maxIdx;
        int idx = Math.Clamp((int)MathF.Round(rawIdx), 0, maxIdx);

        double rootHz = mat == 2 ? 196.0 : 523.25;
        double semi = ScaleSemitones[idx];
        double jitter = (NextNoise01() - 0.5f) * 0.08;
        double freq = rootHz * Math.Pow(2.0, (semi + jitter) / 12.0);

        float amp = Math.Clamp(intensity, 0.05f, 1.25f) * (0.11f + 0.09f * size);
        float p = Math.Clamp(pan, -0.82f, 0.82f);
        float angle = (p + 1f) * (MathF.PI * 0.25f);
        float decay = mat == 2
            ? (3.6f + (1f - size) * 4.5f)
            : (1.25f + (1f - size) * 2.8f);

        lock (_voiceLock) {
            ref PingVoice v = ref _voices[_nextSlot];
            _nextSlot = (_nextSlot + 1) % MaxPingVoices;
            v.Active = true;
            v.BaseFreq = freq;
            v.Phase0 = 0.0;
            v.Phase1 = 0.0;
            v.Phase2 = 0.0;
            v.Phase3 = 0.0;
            v.Env0 = amp * (float)CeramicGains[0];
            v.Env1 = amp * (float)CeramicGains[1];
            v.Env2 = amp * (float)CeramicGains[2];
            v.Env3 = amp * (float)CeramicGains[3];
            v.ClickEnv = amp * (mat == 2 ? 0.85f : 0.48f);
            v.DecayBase = decay;
            v.PanL = MathF.Cos(angle);
            v.PanR = MathF.Sin(angle);
        }
    }

    private float NextNoise01() {
        uint x = _noiseState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _noiseState = x;
        return (x & 0x00ff_ffffu) / 16777216.0f;
    }

    public int Read(float[] buffer, int offset, int count) {
        int frames = count / 2;
        double invSr = 1.0 / SampleRate;
        double twoPi = Math.PI * 2.0;

        double idleSec = (Stopwatch.GetTimestamp() - Volatile.Read(ref _lastFrameTick)) / (double)Stopwatch.Frequency;
        float targetAct = idleSec > 0.22 ? 0f : 1f;
        float master = _masterVolume;
        float humTarget = _tensionHum * 0.014f;

        for (int i = 0; i < frames; i++) {
            _activityGain += (targetAct - _activityGain) * 0.0015f;
            if (_activityGain < 1e-4f || master < 1e-4f) {
                buffer[offset + i * 2] = 0f;
                buffer[offset + i * 2 + 1] = 0f;
                continue;
            }

            float dryL = 0f;
            float dryR = 0f;

            if (humTarget > 1e-4f) {
                _humPhaseA += 130.81 * invSr;
                _humPhaseB += 196.00 * invSr;
                if (_humPhaseA >= 1.0) {
                    _humPhaseA -= 1.0;
                }
                if (_humPhaseB >= 1.0) {
                    _humPhaseB -= 1.0;
                }
                float hum = (float)(Math.Sin(_humPhaseA * twoPi) * 0.6 + Math.Sin(_humPhaseB * twoPi) * 0.4) * humTarget;
                dryL += hum;
                dryR += hum;
            }

            float white = NextNoise01() * 2f - 1f;

            lock (_voiceLock) {
                for (int k = 0; k < MaxPingVoices; k++) {
                    ref PingVoice v = ref _voices[k];
                    if (!v.Active) {
                        continue;
                    }

                    v.Phase0 += v.BaseFreq * CeramicRatios[0] * invSr;
                    v.Phase1 += v.BaseFreq * CeramicRatios[1] * invSr;
                    v.Phase2 += v.BaseFreq * CeramicRatios[2] * invSr;
                    v.Phase3 += v.BaseFreq * CeramicRatios[3] * invSr;
                    if (v.Phase0 >= 1.0) v.Phase0 -= (int)v.Phase0;
                    if (v.Phase1 >= 1.0) v.Phase1 -= (int)v.Phase1;
                    if (v.Phase2 >= 1.0) v.Phase2 -= (int)v.Phase2;
                    if (v.Phase3 >= 1.0) v.Phase3 -= (int)v.Phase3;

                    float dt = (float)invSr;
                    v.Env0 *= MathF.Exp(-v.DecayBase * (float)CeramicDecays[0] * dt);
                    v.Env1 *= MathF.Exp(-v.DecayBase * (float)CeramicDecays[1] * dt);
                    v.Env2 *= MathF.Exp(-v.DecayBase * (float)CeramicDecays[2] * dt);
                    v.Env3 *= MathF.Exp(-v.DecayBase * (float)CeramicDecays[3] * dt);
                    v.ClickEnv *= MathF.Exp(-2200f * dt);

                    if (v.Env0 < 1e-5f && v.ClickEnv < 1e-5f) {
                        v.Active = false;
                        continue;
                    }

                    float modal =
                        (float)Math.Sin(v.Phase0 * twoPi) * v.Env0 +
                        (float)Math.Sin(v.Phase1 * twoPi) * v.Env1 +
                        (float)Math.Sin(v.Phase2 * twoPi) * v.Env2 +
                        (float)Math.Sin(v.Phase3 * twoPi) * v.Env3 +
                        white * v.ClickEnv;

                    dryL += modal * v.PanL;
                    dryR += modal * v.PanR;
                }
            }

            float r0 = _rev0[_rIdx0];
            float r1 = _rev1[_rIdx1];
            float r2 = _rev2[_rIdx2];
            float r3 = _rev3[_rIdx3];

            _lp0 += (r0 - _lp0) * 0.34f;
            _lp1 += (r1 - _lp1) * 0.31f;
            _lp2 += (r2 - _lp2) * 0.28f;
            _lp3 += (r3 - _lp3) * 0.25f;

            float hSum = 0.5f * (_lp0 + _lp1 + _lp2 + _lp3);
            float fb = 0.80f;
            float inMono = (dryL + dryR) * 0.32f;

            _rev0[_rIdx0] = inMono + (hSum - _lp0) * fb;
            _rev1[_rIdx1] = inMono + (hSum - _lp1) * fb;
            _rev2[_rIdx2] = inMono + (hSum - _lp2) * fb;
            _rev3[_rIdx3] = inMono + (hSum - _lp3) * fb;

            if (++_rIdx0 >= _rev0.Length) _rIdx0 = 0;
            if (++_rIdx1 >= _rev1.Length) _rIdx1 = 0;
            if (++_rIdx2 >= _rev2.Length) _rIdx2 = 0;
            if (++_rIdx3 >= _rev3.Length) _rIdx3 = 0;

            float wetL = (_lp0 + _lp2) * 0.28f;
            float wetR = (_lp1 + _lp3) * 0.28f;

            float outL = MathF.Tanh((dryL + wetL) * master * _activityGain * 1.45f);
            float outR = MathF.Tanh((dryR + wetR) * master * _activityGain * 1.45f);

            buffer[offset + i * 2] = outL;
            buffer[offset + i * 2 + 1] = outR;
        }

        return count;
    }
}

internal sealed class FractureAudioEngine : IDisposable {
    private WaveOutEvent? _waveOut;
    public FractureSynth Synth { get; } = new();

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
