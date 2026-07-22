using Kallista.Canvas;
using SkiaSharp;

namespace Kallista.Exhibits.FlowField;

/// <summary>
/// A generative flow field: thousands of particles drift through an invisible
/// vector field defined by evolving Perlin noise, tracing luminous, silk-like
/// currents that never quite repeat. Trails accumulate and slowly fade, so the
/// image is always both dissolving and being reborn.
/// </summary>
public sealed class FlowFieldSketch : Sketch
{
    // --- Tunable character of the piece ---------------------------------
    private const double NoiseScale = 0.0016;   // spatial frequency of the field
    private const double FieldEvolution = 0.05; // how fast the field morphs over time
    private const double SwirlStrength = 3.0;   // how many turns the angle can sweep
    private const float ParticleSpeed = 46f;    // pixels per second
    private const float MinLife = 2.0f;         // seconds before a particle is reborn
    private const float MaxLife = 7.0f;
    private const byte TrailFade = 12;          // per-frame fade toward black (0-255)
    private const float StrokeWidth = 1.25f;
    private const float HueDriftPerSecond = 5f; // slow global color cycle
    // --------------------------------------------------------------------

    private readonly Random _rng = new();
    private Noise _noise = new();

    private Particle[] _particles = Array.Empty<Particle>();
    private int _width;
    private int _height;
    private bool _needsClear = true;
    private float _hueBase;

    private readonly SKPaint _fadePaint = new()
    {
        Color = new SKColor(6, 7, 10, TrailFade),
        Style = SKPaintStyle.Fill,
        BlendMode = SKBlendMode.SrcOver,
    };

    private readonly SKPaint _strokePaint = new()
    {
        Style = SKPaintStyle.Stroke,
        StrokeWidth = StrokeWidth,
        StrokeCap = SKStrokeCap.Round,
        IsAntialias = true,
        BlendMode = SKBlendMode.Plus, // additive: overlapping currents glow brighter
    };

    public override string Title => "Kallista · Flow Field";

    public override void Initialize(FrameInfo frame)
    {
        _noise = new Noise(_rng.Next());
        _hueBase = _rng.Next(0, 360);
        Rebuild(frame.Width, frame.Height);
    }

    public override void Resize(FrameInfo frame)
    {
        Rebuild(frame.Width, frame.Height);
    }

    private void Rebuild(int width, int height)
    {
        _width = Math.Max(1, width);
        _height = Math.Max(1, height);

        // Particle count scales with the canvas area, kept within sane bounds.
        int count = Math.Clamp(_width * _height / 220, 2000, 12000);
        _particles = new Particle[count];
        for (int i = 0; i < _particles.Length; i++)
            _particles[i] = SpawnParticle();

        _needsClear = true;
    }

    private Particle SpawnParticle()
    {
        return new Particle
        {
            X = (float)(_rng.NextDouble() * _width),
            Y = (float)(_rng.NextDouble() * _height),
            Life = 0f,
            MaxLife = MinLife + (float)_rng.NextDouble() * (MaxLife - MinLife),
        };
    }

    public override void Render(SKCanvas canvas, FrameInfo frame)
    {
        if (_needsClear)
        {
            canvas.Clear(new SKColor(6, 7, 10));
            _needsClear = false;
        }

        // Gently fade the previous frame so trails have a finite memory.
        canvas.DrawRect(0, 0, _width, _height, _fadePaint);

        float dt = (float)Math.Clamp(frame.DeltaSeconds, 0, 1.0 / 20); // guard against long stalls
        _hueBase = (_hueBase + HueDriftPerSecond * dt) % 360f;
        double z = frame.TotalSeconds * FieldEvolution;

        for (int i = 0; i < _particles.Length; i++)
        {
            ref Particle p = ref _particles[i];

            double n = _noise.Fractal(p.X * NoiseScale, p.Y * NoiseScale, z, octaves: 2);
            double angle = n * Math.PI * SwirlStrength;

            float px = p.X;
            float py = p.Y;
            p.X += (float)Math.Cos(angle) * ParticleSpeed * dt;
            p.Y += (float)Math.Sin(angle) * ParticleSpeed * dt;
            p.Life += dt;

            bool offscreen = p.X < 0 || p.X >= _width || p.Y < 0 || p.Y >= _height;
            if (offscreen || p.Life >= p.MaxLife)
            {
                p = SpawnParticle();
                continue; // don't streak across the canvas on respawn
            }

            // Color: a drifting hue modulated by the field and vertical position,
            // brighter above (aspiration) and deeper below (its shadow).
            float hue = (float)((_hueBase + n * 45.0 + 220.0) % 360.0);
            float verticalLight = 46f + (1f - p.Y / _height) * 18f;
            byte alpha = 60;
            _strokePaint.Color = SKColor.FromHsl(hue, 78f, verticalLight, alpha);

            canvas.DrawLine(px, py, p.X, p.Y, _strokePaint);
        }
    }

    private struct Particle
    {
        public float X;
        public float Y;
        public float Life;
        public float MaxLife;
    }
}
