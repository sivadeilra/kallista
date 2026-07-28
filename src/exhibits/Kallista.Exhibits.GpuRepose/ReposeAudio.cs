using System.Collections.Concurrent;
using NAudio.Wave;

namespace Kallista.Exhibits.GpuRepose;

/// <summary>
/// The voice of Repose — the sound of sand, made the same way its bell is made: from the
/// physics itself. The sim sums the per-grain contact "jerk" (the sudden change in a grain's
/// acceleration when it strikes a pin, the pile, a wall or its neighbours) into a few audio
/// features each frame. Here those features become sound:
/// <list type="bullet">
/// <item>a <b>hiss bed</b> — bright band-limited noise whose level tracks the total contact
/// activity. Thousands of micro-impacts become one macroscopic rustle of sand; it swells on the
/// pour, narrows as the bell forms, thins as motion decays, and — crucially — falls to genuine
/// <b>silence</b> at repose, because a resting pile has no changing contacts.</item>
/// <item><b>clicks</b> — short filtered-noise transients fired by the strongest single impacts
/// (a grain cracking against a pin), panned to where they happen; the patter that gives the
/// flow its grain.</item>
/// </list>
/// No tone, no readback of a scalar: the sound is the collisions.
/// </summary>
public sealed class SandSynth : ISampleProvider
{
    private const int SR = 48000;
    private const int MaxClicks = 48;

    private struct ClickVoice
    {
        public bool Active;
        public double Age;      // seconds since fired
        public double Decay;    // amplitude decay time (s)
        public double Amp;
        public double Pan;      // -1 left .. +1 right
        public double F;        // SVF tuning coefficient
        public double Low, Band;
        public uint Rng;
    }

    private readonly ClickVoice[] _clicks = new ClickVoice[MaxClicks];
    private readonly ConcurrentQueue<(float amp, float pan, float bright)> _pending = new();

    // Hiss-bed state (two decorrelated noise streams for a stereo field).
    private uint _rng = 0x51 ^ 0xA3C59AC3u;
    private double _levelSmooth, _panSmooth, _widthSmooth, _masterSmooth;
    private double _hpL, _lpL, _hpR, _lpR;

    private volatile float _levelTarget;
    private volatile float _panTarget;
    private volatile float _widthTarget;
    private volatile bool _enabled;

    /// <summary>Master level (0..1).</summary>
    public float Level = 0.7f;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SR, 2);

    /// <summary>Continuous hiss controls: activity level (0..1), stereo pan (-1..1), width (0..1).</summary>
    public void SetHiss(float level, bool enabled, float pan, float width)
    {
        _levelTarget = Math.Clamp(level, 0f, 1f);
        _panTarget = Math.Clamp(pan, -1f, 1f);
        _widthTarget = Math.Clamp(width, 0f, 1f);
        _enabled = enabled;
    }

    /// <summary>Fire a click for a strong impact. amp -> loudness, pan -> L/R, bright -> tone (0..1).</summary>
    public void Click(float amp, float pan, float bright)
    {
        _pending.Enqueue((Math.Clamp(amp, 0f, 1f), Math.Clamp(pan, -1f, 1f), Math.Clamp(bright, 0f, 1f)));
    }

    private float NextFloat()
    {
        _rng ^= _rng << 13; _rng ^= _rng >> 17; _rng ^= _rng << 5;
        return (_rng & 0xFFFFFF) / (float)0x1000000;
    }

    private static float ClickNoise(ref uint rng)
    {
        rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5;
        return ((rng & 0xFFFFFF) / (float)0x1000000) * 2f - 1f;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        while (_pending.TryDequeue(out var c))
            TriggerClick(c.amp, c.pan, c.bright);

        int frames = count / 2;
        float levelT = _enabled ? _levelTarget : 0f;
        float masterT = _enabled ? Level : 0f;
        float panT = _panTarget;
        float widthT = _widthTarget;

        for (int f = 0; f < frames; f++)
        {
            _levelSmooth += (levelT - _levelSmooth) * 0.0009;      // ~a few ms
            _masterSmooth += (masterT - _masterSmooth) * 0.00005;
            _panSmooth += (panT - _panSmooth) * 0.0008;
            _widthSmooth += (widthT - _widthSmooth) * 0.0008;

            // Two decorrelated bright "sand" noise streams (band-limited, tilted high).
            double wl = NextFloat() * 2.0 - 1.0;
            _hpL += (wl - _hpL) * 0.14; double bl = wl - _hpL; _lpL += (bl - _lpL) * 0.80;
            double wr = NextFloat() * 2.0 - 1.0;
            _hpR += (wr - _hpR) * 0.14; double br = wr - _hpR; _lpR += (br - _lpR) * 0.80;

            // Width: blend from mono (correlated) to fully decorrelated stereo.
            double mid = (_lpL + _lpR) * 0.5;
            double gL = mid + (_lpL - mid) * _widthSmooth;
            double gR = mid + (_lpR - mid) * _widthSmooth;

            // Equal-power pan from the impact centroid.
            double th = (_panSmooth + 1.0) * 0.78539816;   // (pan+1) * pi/4
            double pgL = Math.Cos(th), pgR = Math.Sin(th);
            double hiss = _levelSmooth * 0.55;
            double outL = gL * hiss * pgL;
            double outR = gR * hiss * pgR;

            // Clicks — decaying band-passed noise transients, each panned to its impact.
            for (int v = 0; v < MaxClicks; v++)
            {
                if (!_clicks[v].Active) continue;
                ref ClickVoice cl = ref _clicks[v];
                double env = Math.Exp(-cl.Age / cl.Decay);
                if (env < 1e-3) { cl.Active = false; continue; }
                double input = ClickNoise(ref cl.Rng);
                // 1-pole-pair state-variable band-pass for a woody/sandy tick.
                cl.Low += cl.F * cl.Band;
                double high = input - cl.Low - 0.6 * cl.Band;
                cl.Band += cl.F * high;
                double s = cl.Band * env * cl.Amp;
                double cth = (cl.Pan + 1.0) * 0.78539816;
                outL += s * Math.Cos(cth);
                outR += s * Math.Sin(cth);
                cl.Age += 1.0 / SR;
            }

            double m = _masterSmooth;
            float l = (float)Math.Tanh(outL * m * 1.6);
            float r = (float)Math.Tanh(outR * m * 1.6);
            buffer[offset + f * 2] = l;
            buffer[offset + f * 2 + 1] = r;
        }
        return count;
    }

    private void TriggerClick(float amp, float pan, float bright)
    {
        int idx = -1; double oldest = -1;
        for (int v = 0; v < MaxClicks; v++)
        {
            if (!_clicks[v].Active) { idx = v; break; }
            if (_clicks[v].Age > oldest) { oldest = _clicks[v].Age; idx = v; }
        }
        double fc = 1200.0 + bright * 4200.0 + NextFloat() * 500.0;   // 1.2–5.9 kHz
        _clicks[idx] = new ClickVoice
        {
            Active = true,
            Age = 0,
            Decay = 0.003 + NextFloat() * 0.006,   // 3–9 ms tick
            Amp = amp * (0.6 + 0.4 * NextFloat()),
            Pan = pan,
            F = 2.0 * Math.Sin(Math.PI * fc / SR),
            Low = 0,
            Band = 0,
            Rng = 0x9E3779B9u ^ (uint)(idx * 2654435761u) ^ _rng,
        };
    }
}

/// <summary>Wraps the <see cref="SandSynth"/> with a WaveOut device; fails soft with no endpoint.</summary>
public sealed class ReposeAudio : IDisposable
{
    private readonly SandSynth _synth = new();
    private WaveOutEvent? _out;

    public bool Available { get; private set; }
    public SandSynth Synth => _synth;

    public void Start()
    {
        try
        {
            _out = new WaveOutEvent { DesiredLatency = 140 };
            _out.Init(_synth);
            _out.Play();
            Available = true;
        }
        catch { Available = false; }
    }

    public void SetHiss(float level, bool enabled, float master, float pan, float width)
    {
        _synth.Level = master;
        _synth.SetHiss(level, enabled, pan, width);
    }

    public void Click(float amp, float pan, float bright) => _synth.Click(amp, pan, bright);

    public void Dispose()
    {
        try { _out?.Stop(); _out?.Dispose(); } catch { /* teardown races are harmless */ }
        _out = null;
        Available = false;
    }
}
