using System.Numerics;

namespace Kallista.Exhibits.GpuLeeward;

internal enum WeatherRegime
{
    SandSquall = 0,   // Energetic, gusty wind bringing localized streamers & billows of new sand
    LaminarCalm = 1,  // Slow, smooth, nearly curl-free laminar flow; minimal incoming sand, gentle settling
    DryGale = 2,      // High-speed sand-free blasts from a shifted angle that scour & rearrange existing drifts
    ShearFront = 3,   // Heterogeneous half-box wind jets, strong eddies, and intermittent sand puffs
    Exhumation = 4,   // Rare macro-gale sweeping across a wide cross-arc to carve strata & uncover buried forms
}

internal struct WeatherSnapshot
{
    public Vector3 WindDir;
    public float EffectiveWindSpeed;
    public float Turbulence;        // 0 = pure laminar, 1 = strongly heterogeneous/eddy-rich
    public float ExternalSandMult;  // 0 during DryGale/Exhumation, ~0.04 during LaminarCalm, pulsing >1 in SandSquall
    public float ScourIntensity;    // boosts surface grain re-entrainment during DryGale, Exhumation & gusts
    public float VorticityScale;
    public float StormMineral;      // [0,1] mineral provenance of the current storm (builds geological strata)
    public float WindwardExposure;  // [0,1] cumulative windward blast exposure (drives rime frost / burnish)

    // Two moving 3-D gust jets on the inflow plane: (centerY, centerZ, radius, speedBoost)
    public Vector4 GustJet0;
    public Vector4 GustJet1;

    // Two drifting aeolian sand plumes: (centerY, centerZ, invRadiusY, invRadiusZ)
    public Vector4 SandPlume0;
    public Vector4 SandPlume1;
}

/// <summary>
/// Simulates an unseen external atmosphere outside the vitrine: non-repeating weather
/// episodes transitioning between laminar calms, heterogeneous sand-bearing squalls,
/// shear fronts, and high-speed dry gales that blow in no new sand but scour and
/// rearrange the drifts already inside the box.
/// </summary>
internal sealed class WeatherDirector
{
    private Random _rng = new(101);
    private WeatherRegime _regime = WeatherRegime.SandSquall;
    private int _completedSqualls;
    private int _squallsSinceExhumation;

    private float _regimeTimer;
    private float _regimeDuration = 7.5f;

    // Smoothed physical state
    private float _curWindMult = 1.0f;
    private float _curYaw = 0.08f;
    private float _curPitch = 0.0f;
    private float _curTurb = 0.45f;
    private float _curSandSupply = 1.0f;
    private float _curScour = 0.25f;
    private float _curMineral = 0.42f;
    private float _tgtMineral = 0.42f;
    private float _windwardExposure;

    // Episode targets
    private float _tgtWindMult = 1.05f;
    private float _tgtYaw = 0.12f;
    private float _tgtPitch = 0.0f;
    private float _tgtTurb = 0.55f;
    private float _tgtSandSupply = 1.15f;
    private float _tgtScour = 0.30f;

    // Passing gust-front pulse (fast attack, slower decay)
    private float _gustPulse;
    private float _nextPulseCooldown = 1.2f;
    private float _sandBurstPulse = 1.0f;

    // Drifting spatial centers for heterogeneous jets and sand streamers
    private float _jet0Y = 0.35f, _jet0Z = -0.30f, _jet0Vy = 0.08f, _jet0Vz = 0.22f, _jet0R = 0.42f, _jet0Amp = 0.5f;
    private float _jet1Y = 0.72f, _jet1Z =  0.38f, _jet1Vy = -0.06f, _jet1Vz = -0.18f, _jet1R = 0.36f, _jet1Amp = 0.4f;

    private float _plume0Y = 0.20f, _plume0Z = -0.25f, _plume0Vz = 0.19f;
    private float _plume1Y = 0.68f, _plume1Z =  0.32f, _plume1Vz = -0.15f;

    public WeatherRegime CurrentRegime => _regime;

    public void Reset(int seed)
    {
        _rng = new Random(seed * 48611 + 9173);
        _completedSqualls = 0;
        _squallsSinceExhumation = 0;
        _windwardExposure = 0f;

        // Begin in a brief laminar opening that swells into the first sand squall
        _regime = WeatherRegime.SandSquall;
        _regimeTimer = 0f;
        _regimeDuration = 7.5f + NextFloat(0f, 3.0f);

        _curMineral = 0.38f + NextFloat(-0.08f, 0.08f);
        _tgtMineral = _curMineral;

        _curYaw = NextFloat(-0.26f, 0.26f);
        _tgtYaw = _curYaw;
        _curPitch = 0f;
        _tgtPitch = -0.03f;
        _curWindMult = 0.78f;
        _tgtWindMult = 1.12f;
        _curTurb = 0.28f;
        _tgtTurb = 0.62f;
        _curSandSupply = 1.0f;
        _tgtSandSupply = 1.20f;
        _curScour = 0.20f;
        _tgtScour = 0.30f;
        _gustPulse = 0.15f;
        _sandBurstPulse = 1.0f;
        _nextPulseCooldown = 0.9f;
    }

    public WeatherSnapshot Step(float dt, double simTime, float baseWindSpeed, float gustinessSlider, int weatherMode)
    {
        // Mode 3: classic steady tunnel if user explicitly chooses it
        if (weatherMode == 3 || gustinessSlider <= 0.02f)
        {
            _windwardExposure = Math.Clamp(_windwardExposure + dt * 0.025f * (baseWindSpeed / 1.95f), 0f, 1f);
            return new WeatherSnapshot
            {
                WindDir = Vector3.UnitX,
                EffectiveWindSpeed = baseWindSpeed,
                Turbulence = 0.08f * gustinessSlider,
                ExternalSandMult = 1.0f,
                ScourIntensity = 0.15f,
                VorticityScale = 2.0f,
                StormMineral = 0.45f,
                WindwardExposure = _windwardExposure,
                GustJet0 = new Vector4(0.4f, 0f, 1.5f, 0f),
                GustJet1 = new Vector4(0.7f, 0f, 1.5f, 0f),
                SandPlume0 = new Vector4(0.35f, 0f, 0.4f, 0.3f),
                SandPlume1 = new Vector4(0.75f, 0f, 0.4f, 0.3f),
            };
        }

        _regimeTimer += dt;
        if (_regimeTimer >= _regimeDuration)
            AdvanceRegime(gustinessSlider, weatherMode);

        // Discrete atmospheric gust surges during active regimes (sharp onset, exponential tail)
        _nextPulseCooldown -= dt;
        if (_regime != WeatherRegime.LaminarCalm && _nextPulseCooldown <= 0f)
        {
            float intensity = (_regime == WeatherRegime.DryGale || _regime == WeatherRegime.Exhumation)
                ? NextFloat(0.65f, 1.15f)
                : NextFloat(0.30f, 0.80f);
            _gustPulse = MathF.Max(_gustPulse, intensity * gustinessSlider);

            // Re-aim one of the spatial gust jets so blasts strike different parts of the vitrine
            if (_rng.NextDouble() < 0.65)
            {
                _jet0Y = NextFloat(0.10f, 0.88f);
                _jet0Z = NextFloat(-0.78f, 0.78f);
                _jet0R = NextFloat(0.26f, 0.58f);
                _jet0Vz = NextFloat(-0.32f, 0.32f);
            }
            else
            {
                _jet1Y = NextFloat(0.16f, 1.00f);
                _jet1Z = NextFloat(-0.78f, 0.78f);
                _jet1R = NextFloat(0.24f, 0.52f);
                _jet1Vz = NextFloat(-0.28f, 0.28f);
            }

            // In SandSquall / ShearFront, some gusts carry a dense sand billow while others blow cleaner!
            if (_regime == WeatherRegime.SandSquall)
                _sandBurstPulse = NextFloat(0.55f, 1.65f);
            else if (_regime == WeatherRegime.ShearFront)
                _sandBurstPulse = _rng.NextDouble() < 0.45 ? NextFloat(0.75f, 1.45f) : NextFloat(0.0f, 0.15f);
            else
                _sandBurstPulse = 0.0f;

            _nextPulseCooldown = NextFloat(1.1f, 3.1f);
        }
        else
        {
            _gustPulse *= MathF.Exp(-dt * 1.45f);
            if (_regime == WeatherRegime.LaminarCalm)
                _sandBurstPulse = SmoothTowards(_sandBurstPulse, 0.18f, dt * 1.5f);
        }

        // During Exhumation, slowly sweep the gale angle across a wide cyclonic arc to peel strata from all sides!
        if (_regime == WeatherRegime.Exhumation)
            _tgtYaw += MathF.Cos((float)(simTime * 0.45)) * dt * 0.32f;

        // Smoothly slew macroscopic weather variables (faster attack during gales, calmer decay into hush)
        float slew = _regime == WeatherRegime.LaminarCalm ? 0.85f : 1.55f;
        _curWindMult   = SmoothTowards(_curWindMult,   _tgtWindMult,   dt * slew);
        _curYaw        = SmoothTowards(_curYaw,        _tgtYaw,        dt * 0.75f);
        _curPitch      = SmoothTowards(_curPitch,      _tgtPitch,      dt * 0.90f);
        _curTurb       = SmoothTowards(_curTurb,       _tgtTurb,       dt * 1.25f);
        _curSandSupply = SmoothTowards(_curSandSupply, _tgtSandSupply, dt * 1.65f);
        _curScour      = SmoothTowards(_curScour,      _tgtScour,      dt * 1.50f);
        _curMineral    = SmoothTowards(_curMineral,    _tgtMineral,    dt * 2.20f);

        // Drift spatial jet cores & sand plumes across the entrance window
        StepWander(ref _jet0Y, ref _jet0Vy, 0.08f, 1.02f, dt);
        StepWander(ref _jet0Z, ref _jet0Vz, -0.82f, 0.82f, dt);
        StepWander(ref _jet1Y, ref _jet1Vy, 0.12f, 1.05f, dt);
        StepWander(ref _jet1Z, ref _jet1Vz, -0.82f, 0.82f, dt);

        _plume0Z += _plume0Vz * dt;
        if (_plume0Z < -0.78f || _plume0Z > 0.78f) _plume0Vz = -_plume0Vz;
        _plume0Y = 0.22f + 0.14f * MathF.Sin((float)(simTime * 0.43));

        _plume1Z += _plume1Vz * dt;
        if (_plume1Z < -0.78f || _plume1Z > 0.78f) _plume1Vz = -_plume1Vz;
        _plume1Y = 0.68f + 0.22f * MathF.Sin((float)(simTime * 0.31 + 1.9));

        float dynStrength = Math.Clamp(gustinessSlider, 0f, 1f);
        float windMult = MathF.Max(0.28f, _curWindMult + _gustPulse * 0.62f);
        float effSpeed = baseWindSpeed * (1f - dynStrength + dynStrength * windMult);

        float yaw = _curYaw * dynStrength
                  + MathF.Sin((float)(simTime * 0.37)) * 0.09f * _curTurb * dynStrength;
        float pitch = _curPitch * dynStrength;

        float cp = MathF.Cos(pitch);
        Vector3 windDir = Vector3.Normalize(new Vector3(cp * MathF.Cos(yaw), MathF.Sin(pitch), cp * MathF.Sin(yaw)));

        float turb = Math.Clamp(_curTurb * dynStrength + _gustPulse * 0.35f, 0.02f, 1.25f);
        float sandOut = Math.Clamp(_curSandSupply * (0.45f + 0.55f * _sandBurstPulse), 0f, 2.2f);
        if ((_regime == WeatherRegime.DryGale || _regime == WeatherRegime.Exhumation) && _curSandSupply < 0.08f)
            sandOut = 0f; // Crisp zero-inflow scouring blows!

        // Accumulate progressive windward surface exposure (rime frost in Snow / burnish in Sand)
        float expRate = (effSpeed / 1.95f) * (0.20f + 0.80f * sandOut) * 0.020f;
        if (_regime == WeatherRegime.Exhumation) expRate = -0.012f; // deep exhumation strips a little rime back
        _windwardExposure = Math.Clamp(_windwardExposure + dt * expRate, 0f, 1f);

        float jetBoost0 = (_jet0Amp + _gustPulse * 0.85f) * turb;
        float jetBoost1 = (_jet1Amp + _gustPulse * 0.55f) * turb;

        // Narrower localized plumes during squalls; broad subtle sheet if calm
        float p0InvRy = lerp(1.2f, 3.4f, turb);
        float p0InvRz = lerp(0.9f, 2.8f, turb);
        float p1InvRy = lerp(1.2f, 2.9f, turb);
        float p1InvRz = lerp(0.9f, 2.5f, turb);

        return new WeatherSnapshot
        {
            WindDir = windDir,
            EffectiveWindSpeed = effSpeed,
            Turbulence = turb,
            ExternalSandMult = sandOut,
            ScourIntensity = Math.Clamp(_curScour + _gustPulse * 0.55f, 0f, 1.85f),
            VorticityScale = lerp(1.05f, 4.4f, saturate(turb)),
            StormMineral = Math.Clamp(_curMineral, 0f, 1f),
            WindwardExposure = _windwardExposure,
            GustJet0 = new Vector4(_jet0Y, _jet0Z, _jet0R, jetBoost0),
            GustJet1 = new Vector4(_jet1Y, _jet1Z, _jet1R, jetBoost1),
            SandPlume0 = new Vector4(_plume0Y, _plume0Z, p0InvRy, p0InvRz),
            SandPlume1 = new Vector4(_plume1Y, _plume1Z, p1InvRy, p1InvRz),
        };
    }

    private float NextContrastingMineral()
    {
        // Four distinct desert mineral provenances: 0.06 bleached quartz, 0.40 golden silica,
        // 0.74 red-ochre iron silt, 0.95 dark magnetite/basalt ash — always jump to a contrasting band!
        ReadOnlySpan<float> bands = stackalloc float[] { 0.06f, 0.40f, 0.74f, 0.95f };
        int pick = _rng.Next(bands.Length);
        if (MathF.Abs(bands[pick] - _tgtMineral) < 0.24f)
            pick = (pick + 2) % bands.Length;
        return Math.Clamp(bands[pick] + NextFloat(-0.04f, 0.04f), 0.02f, 0.98f);
    }

    private void AdvanceRegime(float gustiness, int weatherMode)
    {
        _regimeTimer = 0f;
        if (_regime == WeatherRegime.SandSquall)
        {
            _completedSqualls++;
            _squallsSinceExhumation++;
        }

        // Choose next distinct atmospheric state with contrast rules + periodic Exhumation macro-arc
        WeatherRegime next;
        if (_regime == WeatherRegime.Exhumation)
        {
            // Exhumation ALWAYS resolves into a long, contemplative LaminarCalm!
            next = WeatherRegime.LaminarCalm;
        }
        else if (_squallsSinceExhumation >= 3 && _regime != WeatherRegime.LaminarCalm && weatherMode != 2)
        {
            // Trigger the Exhumation macro-gale after 3+ burial squalls so long runs breathe between burial & uncovering!
            next = WeatherRegime.Exhumation;
            _squallsSinceExhumation = 0;
        }
        else if (weatherMode == 1) // "Squall & Scour"
        {
            next = _regime == WeatherRegime.SandSquall ? WeatherRegime.DryGale
                 : (_regime == WeatherRegime.DryGale ? WeatherRegime.LaminarCalm : WeatherRegime.SandSquall);
        }
        else if (weatherMode == 2) // "Calm & Gusts"
        {
            next = _regime == WeatherRegime.LaminarCalm
                ? (_rng.NextDouble() < 0.6 ? WeatherRegime.SandSquall : WeatherRegime.ShearFront)
                : WeatherRegime.LaminarCalm;
        }
        else // 0: "Living World"
        {
            double r = _rng.NextDouble();
            switch (_regime)
            {
                case WeatherRegime.SandSquall:
                    if (r < 0.38) next = WeatherRegime.LaminarCalm;
                    else if (r < 0.76 && _completedSqualls >= 1) next = WeatherRegime.DryGale;
                    else next = WeatherRegime.ShearFront;
                    break;

                case WeatherRegime.LaminarCalm:
                    if (r < 0.54 || _completedSqualls == 0) next = WeatherRegime.SandSquall;
                    else if (r < 0.80) next = WeatherRegime.DryGale;
                    else next = WeatherRegime.ShearFront;
                    break;

                case WeatherRegime.DryGale:
                    next = r < 0.55 ? WeatherRegime.LaminarCalm : WeatherRegime.SandSquall;
                    break;

                default: // ShearFront
                    if (r < 0.42) next = WeatherRegime.LaminarCalm;
                    else if (r < 0.78) next = WeatherRegime.SandSquall;
                    else next = WeatherRegime.DryGale;
                    break;
            }
        }

        WeatherRegime prev = _regime;
        _regime = next;

        switch (next)
        {
            case WeatherRegime.LaminarCalm:
                // Longer hush after Exhumation so the freshly carved strata can be admired in stillness
                _regimeDuration = prev == WeatherRegime.Exhumation ? NextFloat(6.8f, 10.0f) : NextFloat(4.8f, 8.2f);
                _tgtWindMult = NextFloat(0.40f, 0.58f);
                _tgtYaw = _curYaw * 0.45f + NextFloat(-0.12f, 0.12f);
                _tgtPitch = 0.0f;
                _tgtTurb = 0.03f;
                _tgtSandSupply = NextFloat(0.02f, 0.06f);
                _tgtScour = 0.0f;
                _jet0Amp = 0.04f;
                _jet1Amp = 0.02f;
                break;

            case WeatherRegime.SandSquall:
                // Energetic sand-bearing wind bringing a NEW mineral stratum from a new bearing!
                _regimeDuration = NextFloat(6.0f, 10.5f);
                _tgtWindMult = NextFloat(0.95f, 1.38f);
                _tgtYaw = NextFloat(-0.56f, 0.56f);
                _tgtPitch = NextFloat(-0.08f, 0.02f);
                _tgtTurb = NextFloat(0.55f, 0.88f);
                _tgtSandSupply = NextFloat(1.05f, 1.55f);
                _tgtScour = NextFloat(0.22f, 0.45f);
                _tgtMineral = NextContrastingMineral();
                _jet0Amp = NextFloat(0.45f, 0.85f);
                _jet1Amp = NextFloat(0.35f, 0.70f);
                break;

            case WeatherRegime.DryGale:
                _regimeDuration = NextFloat(4.2f, 7.2f);
                _tgtWindMult = NextFloat(1.48f, 1.98f);
                float sign = _curYaw >= 0f ? -1f : 1f;
                _tgtYaw = sign * NextFloat(0.28f, 0.62f);
                _tgtPitch = NextFloat(-0.12f, -0.02f);
                _tgtTurb = NextFloat(0.80f, 1.10f);
                _tgtSandSupply = 0.0f;
                _tgtScour = NextFloat(0.90f, 1.25f);
                _jet0Amp = NextFloat(0.75f, 1.15f);
                _jet1Amp = NextFloat(0.55f, 0.95f);
                break;

            case WeatherRegime.Exhumation:
                // Sustained deep cross-gale with zero external sand: carves stratified yardangs & uncovers buried bases!
                _regimeDuration = NextFloat(8.0f, 12.0f);
                _tgtWindMult = NextFloat(1.80f, 2.25f);
                float exSign = _curYaw >= 0f ? -1f : 1f;
                _tgtYaw = exSign * NextFloat(0.68f, 1.05f); // bold 39..60 deg cross-quadrant attack!
                _tgtPitch = NextFloat(-0.15f, -0.04f);
                _tgtTurb = NextFloat(0.95f, 1.20f);
                _tgtSandSupply = 0.0f;
                _tgtScour = 1.65f;
                _jet0Amp = 1.25f;
                _jet1Amp = 1.05f;
                break;

            case WeatherRegime.ShearFront:
                _regimeDuration = NextFloat(4.5f, 7.8f);
                _tgtWindMult = NextFloat(0.85f, 1.30f);
                _tgtYaw = NextFloat(-0.52f, 0.52f);
                _tgtPitch = NextFloat(-0.07f, 0.04f);
                _tgtTurb = NextFloat(0.75f, 1.05f);
                _tgtSandSupply = NextFloat(0.30f, 0.72f);
                _tgtScour = NextFloat(0.45f, 0.80f);
                _tgtMineral = NextContrastingMineral();
                _jet0Amp = NextFloat(0.95f, 1.35f);
                _jet1Amp = NextFloat(-0.35f, 0.10f);
                break;
        }
    }

    private float NextFloat(float min, float max) => min + (float)_rng.NextDouble() * (max - min);

    private static float SmoothTowards(float cur, float tgt, float step) =>
        cur + (tgt - cur) * (1f - MathF.Exp(-step));

    private static void StepWander(ref float pos, ref float vel, float min, float max, float dt)
    {
        pos += vel * dt;
        if (pos < min) { pos = min; vel = MathF.Abs(vel); }
        else if (pos > max) { pos = max; vel = -MathF.Abs(vel); }
    }

    private static float saturate(float x) => Math.Clamp(x, 0f, 1f);
    private static float lerp(float a, float b, float t) => a + (b - a) * t;
}
