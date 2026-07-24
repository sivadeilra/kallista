using NAudio.Wave;

namespace Kallista.Exhibits.GpuChorus;

/// <summary>
/// The voice of Chorus. A detune-collapse drone: a bank of harmonic partials, each split
/// into a small cluster of copies whose detuning is proportional to (1 - r), where r is the
/// global Kuramoto coherence read back from the field. When the oscillators are incoherent
/// (r -> 0) the clusters spread and you hear beating and roughness; as they synchronize
/// (r -> 1) the clusters collapse to unison and the drone resolves into a pure harmonic
/// series. Synchronization, rendered as the sound of a choir coming into tune.
///
/// <para>The synth is deliberately decoupled from any audio device so the telemetry probe can
/// drive it headless (feeding scripted r values) and write the result to a WAV for analysis.</para>
/// </summary>
public sealed class DroneSynth : ISampleProvider
{
    private const int SR = 48000;
    private const int Harmonics = 8;
    private const int CopiesPerHarmonic = 3;      // -detune, 0, +detune
    private const double Root = 65.406;           // C2, a low warm root
    private const double MaxDetune = 0.03;         // 3% at full incoherence

    private readonly double[] _phase = new double[Harmonics * CopiesPerHarmonic];
    private double _rSmooth;
    private double _levelSmooth;
    private double _tremPhase;

    // Control targets, written by the control thread. float/bool reads are atomic on x64.
    private volatile float _rTarget;
    private volatile float _omegaTarget;
    private volatile bool _enabled;

    /// <summary>Master level (0..1), gentle by design.</summary>
    public float Level = 0.4f;

    /// <summary>Subtle amplitude breathing driven by the collective drift rate. Off for probes.</summary>
    public bool Tremolo = true;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SR, 2);

    /// <summary>Push the latest order-parameter signals from the simulation.</summary>
    public void SetControl(float coherence, float omega, bool enabled)
    {
        _rTarget = coherence;
        _omegaTarget = omega;
        _enabled = enabled;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int frames = count / 2;
        float rT = _rTarget;
        float omT = _omegaTarget;
        float levelT = _enabled ? Level : 0f;

        for (int f = 0; f < frames; f++)
        {
            // Per-sample smoothing kills zipper noise as control values step at frame rate.
            _rSmooth += (rT - _rSmooth) * 0.0008;       // ~26 ms
            _levelSmooth += (levelT - _levelSmooth) * 0.00005; // ~0.4 s fade in/out

            double detune = MaxDetune * (1.0 - _rSmooth);
            double bright = 0.4 + 0.6 * _rSmooth;       // sync brightens the upper partials

            double sample = 0.0, norm = 0.0;
            int oi = 0;
            for (int n = 1; n <= Harmonics; n++)
            {
                double baseF = Root * n;
                double amp = (n == 1) ? 1.0 : bright / n;
                for (int c = -1; c <= 1; c++)
                {
                    double fr = baseF * (1.0 + detune * c);
                    sample += amp * Math.Sin(_phase[oi]);
                    _phase[oi] += 2.0 * Math.PI * fr / SR;
                    if (_phase[oi] > 2.0 * Math.PI) _phase[oi] -= 2.0 * Math.PI;
                    norm += amp;
                    oi++;
                }
            }
            sample /= Math.Max(norm, 1e-6);

            double trem = 1.0;
            if (Tremolo)
            {
                double tr = 0.15 + 0.5 * Math.Min(Math.Abs(omT), 4.0); // Hz
                _tremPhase += 2.0 * Math.PI * tr / SR;
                if (_tremPhase > 2.0 * Math.PI) _tremPhase -= 2.0 * Math.PI;
                trem = 1.0 - 0.12 * (0.5 - 0.5 * Math.Cos(_tremPhase));
            }

            double outv = Math.Tanh(sample * _levelSmooth * trem * 1.2);
            buffer[offset + 2 * f] = (float)outv;
            buffer[offset + 2 * f + 1] = (float)outv;
        }
        return count;
    }
}

/// <summary>
/// Wraps the <see cref="DroneSynth"/> with a WaveOut device. Fails soft (Available = false)
/// if there is no audio endpoint, so the exhibit runs happily on machines without sound.
/// </summary>
public sealed class ChorusAudio : IDisposable
{
    private readonly DroneSynth _synth = new();
    private WaveOutEvent? _out;

    public bool Available { get; private set; }
    public DroneSynth Synth => _synth;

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

    public void SetControl(float coherence, float omega, bool enabled, float level)
    {
        _synth.Level = level;
        _synth.SetControl(coherence, omega, enabled);
    }

    public void Dispose()
    {
        try { _out?.Stop(); _out?.Dispose(); } catch { /* device teardown races are harmless */ }
        _out = null;
        Available = false;
    }
}
