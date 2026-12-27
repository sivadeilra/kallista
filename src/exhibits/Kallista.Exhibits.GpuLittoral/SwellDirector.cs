using System.Numerics;

namespace Kallista.Exhibits.GpuLittoral;

internal enum TideRegime
{
    SwashSet,
    NeapCalm,
    CrossSwell,
    UndertowDrawdown,
}

internal struct SwellSnapshot
{
    public float SeaLevel;           // offshore mean water surface elevation at x = BoxMin.x
    public Vector4 WaveTrain0;       // (amp, freqRad, angleRad, phase)
    public Vector4 WaveTrain1;       // secondary crossing / group beat wave train
    public float GroupEnvelope;      // [0..1.35] grouped 4-5 wave set envelope!
    public Vector3 BreezeDir;        // coastal onshore/offshore breeze driving chimes, pennant & spray
    public float BreezeSpeed;
    public float BreezeTurbulence;
    public float ScourBoost;
}

/// <summary>
/// Directs irregular ocean wave sets, neap calms, cross-swells, and undertow drawdowns
/// arriving at the seaward (-X) face of the vitrine, paired with a breathing coastal breeze.
/// </summary>
internal sealed class SwellDirector
{
    private TideRegime _regime = TideRegime.SwashSet;
    private TideRegime _prevRegime = TideRegime.NeapCalm;
    private float _regimeTimer;
    private float _regimeDuration = 19f;
    private float _blend = 1f;
    private Random _rng = new(101);

    private float _phase0;
    private float _phase1;
    private float _groupPhase;
    private float _angle0 = 0.08f;
    private float _angle1 = -0.16f;

    public TideRegime CurrentRegime => _regime;

    public void Reset(int seed)
    {
        _rng = new Random(seed * 65537 + 29);
        _regime = TideRegime.SwashSet;
        _prevRegime = TideRegime.NeapCalm;
        _regimeTimer = 0f;
        _regimeDuration = 16f + (float)_rng.NextDouble() * 6f;
        _blend = 0.5f;
        _phase0 = 0f;
        _phase1 = 1.4f;
        _groupPhase = 0.35f;
        _angle0 = ((float)_rng.NextDouble() * 2f - 1f) * 0.16f;
        _angle1 = -_angle0 + ((float)_rng.NextDouble() * 2f - 1f) * 0.18f;
    }

    public SwellSnapshot Step(float dt, double simTime, float waveHeightSlider, float setIntensitySlider, int climateMode)
    {
        _regimeTimer += dt;
        _blend = Math.Clamp(_blend + dt / 3.2f, 0f, 1f);

        if (climateMode == 3) // Steady Surf mode
        {
            _regime = TideRegime.SwashSet;
            _blend = 1f;
        }
        else if (_regimeTimer >= _regimeDuration)
        {
            AdvanceRegime(climateMode);
        }

        GetRegimeTargets(_prevRegime, out float seaA, out float ampA, out float freqA, out float breezeA, out float scourA);
        GetRegimeTargets(_regime,     out float seaB, out float ampB, out float freqB, out float breezeB, out float scourB);

        float s = _blend * _blend * (3f - 2f * _blend);
        float baseSea  = float.Lerp(seaA, seaB, s);
        float baseAmp  = float.Lerp(ampA, ampB, s) * (waveHeightSlider / 1.0f);
        float baseFreq = float.Lerp(freqA, freqB, s);
        float breeze   = float.Lerp(breezeA, breezeB, s);
        float scour    = float.Lerp(scourA, scourB, s);

        // Advance wave phases & natural 4-to-5-wave ocean set beat envelope!
        _phase0 += dt * baseFreq;
        _phase1 += dt * (baseFreq * 0.79f);
        _groupPhase += dt * (baseFreq * 0.21f); // ~4.8 waves per ocean set!

        float rawBeat = 0.5f + 0.5f * MathF.Sin(_groupPhase);
        float setEnv = climateMode == 3
            ? 1.0f
            : float.Lerp(1.0f, 0.30f + 0.98f * MathF.Pow(rawBeat, 1.45f), setIntensitySlider);

        // Subtle wave-set setup (surf beat): big wave sets slightly raise nearshore mean water level
        float surfBeat = 0.014f * (setEnv - 0.65f) * (waveHeightSlider / 1.0f);

        float crossWeight = _regime == TideRegime.CrossSwell ? 0.68f : 0.26f;
        float breezeYaw = MathF.Sin((float)(simTime * 0.14)) * 0.26f + _angle0 * 0.7f;
        // During UndertowDrawdown, a brief cool offshore land-breeze pulls seaward; otherwise onshore sea-breeze!
        float onshoreSign = (_regime == TideRegime.UndertowDrawdown && s > 0.5f) ? 0.35f : 1.0f;
        Vector3 bDir = Vector3.Normalize(new Vector3(
            MathF.Cos(breezeYaw) * onshoreSign + 0.25f,
            -0.02f + 0.04f * MathF.Sin((float)(simTime * 0.31)),
            MathF.Sin(breezeYaw)));

        float gustPulse = 0.78f + 0.36f * MathF.Sin((float)(simTime * 0.53)) * MathF.Sin((float)(simTime * 0.23 + 0.9));

        return new SwellSnapshot
        {
            SeaLevel = Math.Clamp(baseSea + surfBeat, 0.075f, 0.32f),
            WaveTrain0 = new Vector4(baseAmp * setEnv, baseFreq, _angle0, _phase0),
            WaveTrain1 = new Vector4(baseAmp * crossWeight * (0.55f + 0.45f * setEnv), baseFreq * 0.79f, _angle1, _phase1),
            GroupEnvelope = setEnv,
            BreezeDir = bDir,
            BreezeSpeed = breeze * gustPulse,
            BreezeTurbulence = Math.Clamp(0.18f + 0.55f * setEnv * setIntensitySlider, 0.10f, 0.95f),
            ScourBoost = scour,
        };
    }

    private void AdvanceRegime(int climateMode)
    {
        _prevRegime = _regime;
        _regimeTimer = 0f;
        _blend = 0f;

        if (climateMode == 2) // Gentle Tide
        {
            _regime = _regime == TideRegime.NeapCalm ? TideRegime.SwashSet : TideRegime.NeapCalm;
            _regimeDuration = _regime == TideRegime.NeapCalm ? 15f : 14f;
        }
        else if (climateMode == 1) // Heavy Swell & Undertow
        {
            _regime = _regime switch
            {
                TideRegime.SwashSet => TideRegime.CrossSwell,
                TideRegime.CrossSwell => TideRegime.UndertowDrawdown,
                _ => TideRegime.SwashSet,
            };
            _regimeDuration = _regime == TideRegime.UndertowDrawdown ? 10f : 16f;
        }
        else // 0: Living Shore (sets, calms, cross-swells & drawdowns)
        {
            _regime = _regime switch
            {
                TideRegime.SwashSet => _rng.NextDouble() < 0.55 ? TideRegime.NeapCalm : TideRegime.CrossSwell,
                TideRegime.CrossSwell => TideRegime.UndertowDrawdown,
                TideRegime.UndertowDrawdown => TideRegime.SwashSet,
                _ => TideRegime.SwashSet,
            };
            _regimeDuration = _regime switch
            {
                TideRegime.NeapCalm => 12f + (float)_rng.NextDouble() * 5f,
                TideRegime.UndertowDrawdown => 9f + (float)_rng.NextDouble() * 3f,
                _ => 16f + (float)_rng.NextDouble() * 6f,
            };
        }

        _angle0 = ((float)_rng.NextDouble() * 2f - 1f) * 0.20f;
        _angle1 = -_angle0 + ((float)_rng.NextDouble() * 2f - 1f) * 0.22f;
    }

    private static void GetRegimeTargets(
        TideRegime r,
        out float seaLevel, out float amp, out float freqRad, out float breezeSpd, out float scour)
    {
        switch (r)
        {
            case TideRegime.NeapCalm:
                seaLevel = 0.125f; amp = 0.015f; freqRad = 1.55f; breezeSpd = 1.15f; scour = 0.25f;
                break;
            case TideRegime.CrossSwell:
                seaLevel = 0.142f; amp = 0.032f; freqRad = 1.95f; breezeSpd = 2.10f; scour = 0.85f;
                break;
            case TideRegime.UndertowDrawdown:
                seaLevel = 0.108f; amp = 0.028f; freqRad = 1.75f; breezeSpd = 1.75f; scour = 1.00f;
                break;
            default: // SwashSet — graceful thin swash sheets advancing & retreating across the wet beach!
                seaLevel = 0.136f; amp = 0.029f; freqRad = 1.85f; breezeSpd = 1.85f; scour = 0.70f;
                break;
        }
    }
}
