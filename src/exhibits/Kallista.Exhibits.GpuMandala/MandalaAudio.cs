using System.Collections.Concurrent;
using NAudio.Wave;

namespace Kallista.Exhibits.GpuMandala;

/// <summary>
/// The voice of Mandala. Where Chorus is a continuous drone, this is discrete and
/// event-driven, and it falls silent when the figure is complete. Two layers:
/// <list type="bullet">
/// <item>a <b>grain bed</b> — soft band-limited noise (the hiss of sand) whose level tracks
/// the current avalanche activity;</item>
/// <item><b>bowls</b> — struck inharmonic resonators (singing bowls) fired by discrete
/// avalanches, deeper and longer for larger cascades, pitched from a pentatonic set so
/// overlapping strikes stay consonant.</item>
/// </list>
/// Because avalanche sizes are power-law distributed (self-organized criticality), the
/// rhythm is organically sparse — mostly a faint patter, rarely a deep resonant bloom.
/// </summary>
public sealed class GrainBowlSynth : ISampleProvider
{
    private const int SR = 48000;

    // A low pentatonic (A minor), low index = deep. Larger avalanches ring the deeper bowls.
    private static readonly double[] Pitches = { 82.41, 98.00, 110.00, 130.81, 146.83, 164.81 };
    // Inharmonic partial ratios and relative gains of a struck bowl.
    private static readonly double[] Ratio = { 1.0, 2.74, 5.36, 8.93 };
    private static readonly double[] PartialGain = { 1.0, 0.55, 0.35, 0.22 };

    private const int MaxVoices = 12;

    private struct Bowl
    {
        public bool Active;
        public double F0;
        public double Amp;
        public double Age;        // seconds since strike
        public double Decay;      // fundamental decay time (s)
        public double Pan;        // -1 left .. +1 right
        public double P0, P1, P2, P3;
    }

    private readonly Bowl[] _bowls = new Bowl[MaxVoices];
    private readonly ConcurrentQueue<(float size, double pitch, float pan)> _strikes = new();

    // Grain bed state (two decorrelated noise streams for a stereo field).
    private uint _rng = 0x1234567u;
    private double _grainSmooth, _panSmooth, _widthSmooth;
    private double _hpL, _lpL, _hpR, _lpR;
    private double _levelSmooth;

    private volatile float _grainTarget;
    private volatile float _panTarget;
    private volatile float _widthTarget;
    private volatile bool _enabled;

    /// <summary>Master level (0..1).</summary>
    public float Level = 0.6f;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SR, 2);

    /// <summary>Continuous grain controls: activity level, stereo pan (-1..1) and width (0..1).</summary>
    public void SetGrain(float level, bool enabled, float pan, float width)
    {
        _grainTarget = level;
        _panTarget = Math.Clamp(pan, -1f, 1f);
        _widthTarget = Math.Clamp(width, 0f, 1f);
        _enabled = enabled;
    }

    /// <summary>Strike a bowl for a discrete avalanche. size -> depth/length/loudness; pan -> L/R.</summary>
    public void Strike(float size, float pan)
    {
        size = Math.Clamp(size, 0f, 1f);
        int idx = (int)Math.Round((1.0 - size) * (Pitches.Length - 1));
        idx = Math.Clamp(idx, 0, Pitches.Length - 1);
        double pitch = Pitches[idx] * (1.0 + (NextFloat() - 0.5) * 0.01); // tiny natural spread
        _strikes.Enqueue((size, pitch, Math.Clamp(pan, -1f, 1f)));
    }

    private float NextFloat()
    {
        _rng ^= _rng << 13; _rng ^= _rng >> 17; _rng ^= _rng << 5;
        return (_rng & 0xFFFFFF) / (float)0x1000000;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        // Assign any pending strikes to free (or oldest) voices.
        while (_strikes.TryDequeue(out var s))
            TriggerBowl(s.size, s.pitch, s.pan);

        int frames = count / 2;
        float grainT = _enabled ? _grainTarget : 0f;
        float levelT = _enabled ? Level : 0f;
        float panT = _panTarget;
        float widthT = _widthTarget;

        for (int f = 0; f < frames; f++)
        {
            _grainSmooth += (grainT - _grainSmooth) * 0.0006;
            _levelSmooth += (levelT - _levelSmooth) * 0.00004;
            _panSmooth += (panT - _panSmooth) * 0.0006;
            _widthSmooth += (widthT - _widthSmooth) * 0.0006;

            // Two decorrelated "sand" noise streams, band-limited.
            double wl = NextFloat() * 2.0 - 1.0;
            _hpL += (wl - _hpL) * 0.10; double bl = wl - _hpL; _lpL += (bl - _lpL) * 0.45;
            double wr = NextFloat() * 2.0 - 1.0;
            _hpR += (wr - _hpR) * 0.10; double br = wr - _hpR; _lpR += (br - _lpR) * 0.45;

            // Width: blend from mono (correlated) to fully decorrelated stereo.
            double mid = (_lpL + _lpR) * 0.5;
            double gL = mid + (_lpL - mid) * _widthSmooth;
            double gR = mid + (_lpR - mid) * _widthSmooth;

            // Equal-power pan from the avalanche centroid.
            double th = (_panSmooth + 1.0) * 0.78539816;   // (pan+1) * pi/4
            double pgL = Math.Cos(th), pgR = Math.Sin(th);
            double grainL = gL * _grainSmooth * 0.7 * pgL;
            double grainR = gR * _grainSmooth * 0.7 * pgR;

            // Bowls, each panned to where its avalanche happened.
            double bowlsL = 0.0, bowlsR = 0.0;
            for (int v = 0; v < MaxVoices; v++)
            {
                if (!_bowls[v].Active) continue;
                ref Bowl b = ref _bowls[v];
                double env0 = Math.Exp(-b.Age / b.Decay);
                if (env0 < 1e-4) { b.Active = false; continue; }
                double s0 = Math.Sin(b.P0) * PartialGain[0] * env0;
                double s1 = Math.Sin(b.P1) * PartialGain[1] * Math.Exp(-b.Age / (b.Decay * 0.6));
                double s2 = Math.Sin(b.P2) * PartialGain[2] * Math.Exp(-b.Age / (b.Decay * 0.4));
                double s3 = Math.Sin(b.P3) * PartialGain[3] * Math.Exp(-b.Age / (b.Decay * 0.28));
                double bs = b.Amp * (s0 + s1 + s2 + s3);
                double bth = (b.Pan + 1.0) * 0.78539816;
                bowlsL += bs * Math.Cos(bth);
                bowlsR += bs * Math.Sin(bth);
                b.P0 += 2.0 * Math.PI * b.F0 * Ratio[0] / SR;
                b.P1 += 2.0 * Math.PI * b.F0 * Ratio[1] / SR;
                b.P2 += 2.0 * Math.PI * b.F0 * Ratio[2] / SR;
                b.P3 += 2.0 * Math.PI * b.F0 * Ratio[3] / SR;
                b.Age += 1.0 / SR;
            }

            double outL = Math.Tanh((grainL + bowlsL * 0.5) * _levelSmooth * 1.1);
            double outR = Math.Tanh((grainR + bowlsR * 0.5) * _levelSmooth * 1.1);
            buffer[offset + 2 * f] = (float)outL;
            buffer[offset + 2 * f + 1] = (float)outR;
        }
        return count;
    }

    private void TriggerBowl(float size, double pitch, float pan)
    {
        int slot = -1;
        double oldest = -1;
        for (int v = 0; v < MaxVoices; v++)
        {
            if (!_bowls[v].Active) { slot = v; break; }
            if (_bowls[v].Age > oldest) { oldest = _bowls[v].Age; slot = v; }
        }
        _bowls[slot] = new Bowl
        {
            Active = true,
            F0 = pitch,
            Amp = 0.25 + 0.55 * size,
            Age = 0,
            Decay = 1.8 + 4.5 * size,
            Pan = pan,
            P0 = 0, P1 = 0, P2 = 0, P3 = 0,
        };
    }
}

/// <summary>
/// Wraps the <see cref="GrainBowlSynth"/> with a WaveOut device; fails soft with no endpoint.
/// </summary>
public sealed class MandalaAudio : IDisposable
{
    private readonly GrainBowlSynth _synth = new();
    private WaveOutEvent? _out;

    public bool Available { get; private set; }
    public GrainBowlSynth Synth => _synth;

    public void Start()
    {
        try
        {
            _out = new WaveOutEvent { DesiredLatency = 150 };
            _out.Init(_synth);
            _out.Play();
            Available = true;
        }
        catch
        {
            Available = false;
        }
    }

    public void SetGrain(float level, bool enabled, float master, float pan, float width)
    {
        _synth.Level = master;
        _synth.SetGrain(level, enabled, pan, width);
    }

    public void Strike(float size, float pan) => _synth.Strike(size, pan);

    public void Dispose()
    {
        try { _out?.Stop(); _out?.Dispose(); } catch { /* teardown races are harmless */ }
        _out = null;
        Available = false;
    }
}
