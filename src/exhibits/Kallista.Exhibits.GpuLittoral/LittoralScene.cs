using System.Numerics;
using Kallista.Exhibits.GpuLeeward;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuLittoral;

internal sealed unsafe class GpuModel : IDisposable
{
    public required MeshAsset Asset { get; init; }
    public ComPtr<ID3D11Buffer> VertexBuffer;
    public ComPtr<ID3D11Buffer> IndexBuffer;
    public ComPtr<ID3D11Texture3D> SdfTex;
    public ComPtr<ID3D11ShaderResourceView> SdfSrv;
    public int IndexCount;

    public float HorizontalRadius
    {
        get
        {
            float rx = MathF.Max(MathF.Abs(Asset.BoundsMin.X), MathF.Abs(Asset.BoundsMax.X));
            float rz = MathF.Max(MathF.Abs(Asset.BoundsMin.Z), MathF.Abs(Asset.BoundsMax.Z));
            return MathF.Sqrt(rx * rx + rz * rz);
        }
    }

    public void Dispose()
    {
        SdfSrv.Dispose();
        SdfTex.Dispose();
        IndexBuffer.Dispose();
        VertexBuffer.Dispose();
    }
}

internal sealed class PlacedInstance
{
    public required GpuModel Model { get; init; }
    public Vector3 Position;
    public float Scale;
    public float Yaw;
    public float MaterialKind; // 0 = marble, 1 = dark basalt, 2 = warm travertine
    public Matrix4x4 World;
    public Matrix4x4 InvWorld;
}

internal sealed unsafe class LittoralScene : IDisposable
{
    public const int MaxPlaced = 6;

    // Vitrine bounds: 2.70 x 1.25 x 2.10 (-X = seaward surf entry, +X = upper foreshore berm)
    public static readonly Vector3 BoxMin = new(-1.35f, 0.00f, -1.05f);
    public static readonly Vector3 BoxMax = new( 1.35f, 1.25f,  1.05f);
    public static readonly Vector3 BoxSpan = BoxMax - BoxMin;

    private readonly List<GpuModel> _platonics = new();
    private readonly List<GpuModel> _sculptures = new();
    private readonly List<PlacedInstance> _placed = new();
    private ComPtr<ID3D11Texture3D> _dummySdfTex;
    private ComPtr<ID3D11ShaderResourceView> _dummySdfSrv;

    public IReadOnlyList<PlacedInstance> Placed => _placed;
    public ComPtr<ID3D11ShaderResourceView> DummySdfSrv => _dummySdfSrv;

    public static readonly string[] EnsembleNames =
    {
        "Mixed Shore",
        "Caesar & Solids",
        "Thinker & Polyhedra",
        "Eagle & Monoliths",
        "Sunken Forum",
        "Sculpture Shore",
    };

    /// <summary>
    /// Natural sloped foreshore profile matching InitForeshoreCS:
    /// rises from y ~ 0.030 m at the seaward (-X) edge up to y ~ 0.345 m on the upper (+X) berm,
    /// with gentle rhythmic beach cusps along Z.
    /// </summary>
    public static float BaselineBedHeight(float wx, float wz, int seed = 1)
    {
        float u = Math.Clamp((wx - BoxMin.X) / BoxSpan.X, 0f, 1f);
        // Submerged seaward trough (u < 0.34) rising into a broad intertidal swash slope & dry upper beach berm!
        float profile = 0.020f + 0.335f * MathF.Pow(u, 1.18f) + 0.095f * SmoothStep(0.32f, 0.96f, u);
        float cusp = MathF.Sin(wz * 3.2f + seed * 0.7f) * 0.011f * SmoothStep(0.20f, 0.78f, u);
        return profile + cusp;
    }

    private static float SmoothStep(float a, float b, float x)
    {
        float t = Math.Clamp((x - a) / (b - a), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    public void Initialize(ComPtr<ID3D11Device> device)
    {
        foreach (var pa in PlatonicSolids.CreateAll())
            _platonics.Add(UploadAsset(device, pa));

        string assetsDir = Path.Combine(AppContext.BaseDirectory, "Assets");
        if (Directory.Exists(assetsDir))
        {
            foreach (string file in Directory.GetFiles(assetsDir, "*.kmesh").OrderBy(f => f))
            {
                try
                {
                    var asset = MeshAsset.Load(file);
                    _sculptures.Add(UploadAsset(device, asset));
                }
                catch
                {
                    // Skip unreadable asset cleanly
                }
            }
        }

        Half fill = (Half)10.0f;
        var desc = new Texture3DDesc
        {
            Width = 4, Height = 4, Depth = 4, MipLevels = 1,
            Format = Format.FormatR16Float,
            Usage = Usage.Immutable,
            BindFlags = (uint)BindFlag.ShaderResource,
        };
        Half* buf = stackalloc Half[64];
        for (int i = 0; i < 64; i++) buf[i] = fill;
        var init = new SubresourceData { PSysMem = buf, SysMemPitch = 4 * 2, SysMemSlicePitch = 16 * 2 };
        SilkMarshal.ThrowHResult(device.CreateTexture3D(&desc, &init, _dummySdfTex.GetAddressOf()));
        SilkMarshal.ThrowHResult(device.CreateShaderResourceView((ID3D11Resource*)_dummySdfTex.Handle, (ShaderResourceViewDesc*)null, _dummySdfSrv.GetAddressOf()));
    }

    private static GpuModel UploadAsset(ComPtr<ID3D11Device> device, MeshAsset asset)
    {
        var model = new GpuModel { Asset = asset, IndexCount = asset.Indices.Length };

        fixed (GpuMeshVertex* pv = asset.Vertices)
        {
            var vbDesc = new BufferDesc
            {
                ByteWidth = (uint)(asset.Vertices.Length * sizeof(GpuMeshVertex)),
                Usage = Usage.Immutable,
                BindFlags = (uint)BindFlag.VertexBuffer,
            };
            var sub = new SubresourceData { PSysMem = pv };
            SilkMarshal.ThrowHResult(device.CreateBuffer(&vbDesc, &sub, model.VertexBuffer.GetAddressOf()));
        }

        fixed (uint* pi = asset.Indices)
        {
            var ibDesc = new BufferDesc
            {
                ByteWidth = (uint)(asset.Indices.Length * sizeof(uint)),
                Usage = Usage.Immutable,
                BindFlags = (uint)BindFlag.IndexBuffer,
            };
            var sub = new SubresourceData { PSysMem = pi };
            SilkMarshal.ThrowHResult(device.CreateBuffer(&ibDesc, &sub, model.IndexBuffer.GetAddressOf()));
        }

        int r = asset.SdfRes;
        fixed (Half* ps = asset.Sdf)
        {
            var td = new Texture3DDesc
            {
                Width = (uint)r, Height = (uint)r, Depth = (uint)r,
                MipLevels = 1,
                Format = Format.FormatR16Float,
                Usage = Usage.Immutable,
                BindFlags = (uint)BindFlag.ShaderResource,
            };
            var sub = new SubresourceData
            {
                PSysMem = ps,
                SysMemPitch = (uint)(r * sizeof(Half)),
                SysMemSlicePitch = (uint)(r * r * sizeof(Half)),
            };
            SilkMarshal.ThrowHResult(device.CreateTexture3D(&td, &sub, model.SdfTex.GetAddressOf()));
            SilkMarshal.ThrowHResult(device.CreateShaderResourceView((ID3D11Resource*)model.SdfTex.Handle, (ShaderResourceViewDesc*)null, model.SdfSrv.GetAddressOf()));
        }

        return model;
    }

    public void Compose(int ensembleIndex, int seed, Vector2 starXZ)
    {
        _placed.Clear();
        var rng = new Random(seed * 7919 + ensembleIndex * 104729 + 23);

        GpuModel? FindSculpture(string partial) =>
            _sculptures.FirstOrDefault(s => s.Asset.Name.Contains(partial, StringComparison.OrdinalIgnoreCase));
        GpuModel? FindPlatonic(string partial) =>
            _platonics.FirstOrDefault(p => p.Asset.Name.Contains(partial, StringComparison.OrdinalIgnoreCase));

        switch (ensembleIndex)
        {
            case 1: // Caesar & Solids — Caesar stands mid-swash facing 15 deg off-center straight into incoming surf; foreground-left lane open for Starfish!
                PlaceOnShore(FindSculpture("Caesar"),     new Vector2( 0.08f, -0.06f), 0.78f, CaesarIntoSurfYaw(), 0f, seed, starXZ);
                PlaceOnShore(FindPlatonic("Octahedron"),  new Vector2(-0.54f,  0.34f), 0.39f, RandYaw(rng),        1f, seed, starXZ);
                PlaceOnShore(FindPlatonic("Icosahedron"), new Vector2( 0.50f,  0.38f), 0.34f, RandYaw(rng),        1f, seed, starXZ);
                PlaceOnShore(FindPlatonic("Cube"),        new Vector2( 0.44f, -0.56f), 0.29f, RandYaw(rng),        1f, seed, starXZ);
                break;

            case 2: // Thinker & Polyhedra — Rodin's Thinker contemplating the advancing surf
                PlaceOnShore(FindSculpture("Thinker"),     new Vector2( 0.08f,  0.04f), 0.80f, YawIntoSurf(rng, 0.38f), 0f, seed, starXZ);
                PlaceOnShore(FindPlatonic("Dodecahedron"), new Vector2(-0.56f, -0.32f), 0.36f, RandYaw(rng),            1f, seed, starXZ);
                PlaceOnShore(FindPlatonic("Tetrahedron"),  new Vector2( 0.50f, -0.38f), 0.40f, RandYaw(rng),            1f, seed, starXZ);
                PlaceOnShore(FindPlatonic("Octahedron"),   new Vector2(-0.22f,  0.54f), 0.30f, RandYaw(rng),            1f, seed, starXZ);
                break;

            case 3: // Eagle & Monoliths
                PlaceOnShore(FindSculpture("Eagle"),       new Vector2( 0.02f, -0.06f), 0.80f, YawIntoSurf(rng, 0.35f), 0f, seed, starXZ);
                PlaceOnShore(FindPlatonic("Cube"),         new Vector2(-0.58f,  0.34f), 0.37f, RandYaw(rng),            1f, seed, starXZ);
                PlaceOnShore(FindPlatonic("Icosahedron"),  new Vector2( 0.48f,  0.28f), 0.35f, RandYaw(rng),            1f, seed, starXZ);
                PlaceOnShore(FindPlatonic("Tetrahedron"),  new Vector2(-0.34f, -0.52f), 0.33f, RandYaw(rng),            1f, seed, starXZ);
                break;

            case 4: // Sunken Forum
                PlaceOnShore(FindSculpture("Caesar"),     new Vector2(-0.26f, -0.30f), 0.72f, CaesarIntoSurfYaw(),     0f, seed, starXZ);
                PlaceOnShore(FindSculpture("Socrates"),   new Vector2( 0.24f,  0.28f), 0.66f, RandYaw(rng),            2f, seed, starXZ);
                PlaceOnShore(FindSculpture("Napoleon"),   new Vector2( 0.46f, -0.36f), 0.66f, YawIntoSurf(rng, 0.50f), 0f, seed, starXZ);
                PlaceOnShore(FindPlatonic("Octahedron"),  new Vector2(-0.62f,  0.34f), 0.34f, RandYaw(rng),            1f, seed, starXZ);
                break;

            case 5: // Sculpture Shore
                PlaceOnShore(FindSculpture("Caesar"),   new Vector2(-0.48f, -0.44f), 0.66f, CaesarIntoSurfYaw(), 0f, seed, starXZ);
                PlaceOnShore(FindSculpture("Thinker"),  new Vector2(-0.04f,  0.02f), 0.76f, 0.35f,               0f, seed, starXZ);
                PlaceOnShore(FindSculpture("Eagle"),    new Vector2( 0.48f, -0.38f), 0.72f, -0.5f,               2f, seed, starXZ);
                PlaceOnShore(FindSculpture("Socrates"), new Vector2(-0.46f,  0.48f), 0.60f, 0.4f,                2f, seed, starXZ);
                PlaceOnShore(FindSculpture("Napoleon"), new Vector2( 0.50f,  0.44f), 0.64f, -0.35f,              0f, seed, starXZ);
                break;

            default: // 0: Mixed Shore
                if (_sculptures.Count > 0)
                {
                    var scPool = _sculptures.OrderBy(_ => rng.Next()).Take(Math.Min(2, _sculptures.Count)).ToList();
                    for (int i = 0; i < scPool.Count; i++)
                    {
                        float h = 0.65f + (float)rng.NextDouble() * 0.17f;
                        PlaceRandomNonOverlapping(rng, scPool[i], h, i == 0 ? 0f : 2f, preferMidSwash: i == 0, seed, starXZ);
                    }
                }
                int platCount = 2 + rng.Next(2);
                var plPool = _platonics.OrderBy(_ => rng.Next()).Take(platCount).ToList();
                foreach (var pl in plPool)
                {
                    float h = 0.28f + (float)rng.NextDouble() * 0.18f;
                    PlaceRandomNonOverlapping(rng, pl, h, 1f, preferMidSwash: false, seed, starXZ);
                }
                break;
        }
    }

    private void PlaceOnShore(GpuModel? model, Vector2 xz, float scale, float yaw, float matKind, int seed, Vector2 starXZ)
    {
        if (model is null || _placed.Count >= MaxPlaced) return;

        // If the persistent starfish happens to sit right at this curated coordinate, nudge placement gently clear
        float minStarSep = model.HorizontalRadius * scale + 0.15f;
        Vector2 d = xz - starXZ;
        if (d.Length() < minStarSep)
        {
            Vector2 pushDir = d.LengthSquared() > 1e-5f ? Vector2.Normalize(d) : new Vector2(0f, -1f);
            xz = starXZ + pushDir * minStarSep;
        }

        // Seat deep enough for full horizontal radius on the sloped beach, and tilt polyhedra onto the local beach grade!
        float horizR = model.HorizontalRadius * scale;
        float embed = (model.Asset.Category == "Platonic") ? (0.022f + horizR * 0.14f) : (0.032f + horizR * 0.16f);
        float bedY = BaselineBedHeight(xz.X, xz.Y, seed) - embed;
        bool tiltToBeach = model.Asset.Category == "Platonic";
        AddInstance(model, new Vector3(xz.X, bedY, xz.Y), scale, yaw, matKind, tiltToBeach, seed);
    }

    private void PlaceRandomNonOverlapping(Random rng, GpuModel model, float scale, float matKind, bool preferMidSwash, int seed, Vector2 starXZ)
    {
        if (_placed.Count >= MaxPlaced) return;
        float r = model.HorizontalRadius * scale;

        for (int attempt = 0; attempt < 80; attempt++)
        {
            float xMin = preferMidSwash ? -0.32f : -0.68f;
            float xMax = preferMidSwash ?  0.34f :  0.58f;
            float zSpan = preferMidSwash ? 0.42f : 0.64f;

            float x = xMin + (float)rng.NextDouble() * (xMax - xMin);
            float z = ((float)rng.NextDouble() * 2f - 1f) * zSpan;

            if (Vector2.Distance(new Vector2(x, z), starXZ) < r + 0.16f)
                continue;

            bool ok = true;
            foreach (var other in _placed)
            {
                float minSep = r + other.Model.HorizontalRadius * other.Scale + 0.14f;
                float dx = x - other.Position.X, dz = z - other.Position.Z;
                if (dx * dx + dz * dz < minSep * minSep) { ok = false; break; }
            }

            if (ok)
            {
                float yaw = model.Asset.Name.Contains("Caesar", StringComparison.OrdinalIgnoreCase)
                    ? CaesarIntoSurfYaw((float)((rng.NextDouble() * 2.0 - 1.0) * 0.06))
                    : (model.Asset.Category == "Sculpture" ? YawIntoSurf(rng, 0.75f) : RandYaw(rng));
                float horizR = model.HorizontalRadius * scale;
                bool tiltToBeach = model.Asset.Category == "Platonic";
                float embed = tiltToBeach ? (0.022f + horizR * 0.14f) : (0.032f + horizR * 0.16f);
                float bedY = BaselineBedHeight(x, z, seed) - embed;
                AddInstance(model, new Vector3(x, bedY, z), scale, yaw, matKind, tiltToBeach, seed);
                return;
            }
        }
    }

    private void AddInstance(GpuModel model, Vector3 pos, float scale, float yaw, float matKind, bool tiltToBeach, int seed)
    {
        Matrix4x4 orient = Matrix4x4.CreateRotationY(yaw);
        if (tiltToBeach)
        {
            const float e = 0.05f;
            float hx0 = BaselineBedHeight(pos.X - e, pos.Z, seed);
            float hx1 = BaselineBedHeight(pos.X + e, pos.Z, seed);
            float hz0 = BaselineBedHeight(pos.X, pos.Z - e, seed);
            float hz1 = BaselineBedHeight(pos.X, pos.Z + e, seed);
            Vector3 beachUp = Vector3.Normalize(new Vector3(hx0 - hx1, 2f * e, hz0 - hz1));
            Vector3 axis = Vector3.Cross(Vector3.UnitY, beachUp);
            float sinA = axis.Length();
            if (sinA > 1e-4f)
                orient *= Matrix4x4.CreateFromAxisAngle(axis / sinA, MathF.Asin(Math.Clamp(sinA, -1f, 1f)));
        }

        Matrix4x4 world = Matrix4x4.CreateScale(scale) * orient * Matrix4x4.CreateTranslation(pos);
        Matrix4x4.Invert(world, out Matrix4x4 invWorld);

        _placed.Add(new PlacedInstance
        {
            Model = model,
            Position = pos,
            Scale = scale,
            Yaw = yaw,
            MaterialKind = matKind,
            World = world,
            InvWorld = invWorld,
        });
    }

    private static float RandYaw(Random rng) => (float)(rng.NextDouble() * Math.PI * 2.0);

    private static float CaesarIntoSurfYaw(float jitter = 0f) => 1.7132f + jitter;

    private static float YawIntoSurf(Random rng, float spread)
    {
        float baseYaw = -MathF.PI * 0.35f;
        return baseYaw + ((float)rng.NextDouble() * 2f - 1f) * spread;
    }

    public void Dispose()
    {
        _dummySdfSrv.Dispose();
        _dummySdfTex.Dispose();
        foreach (var m in _platonics) m.Dispose();
        foreach (var m in _sculptures) m.Dispose();
        _platonics.Clear();
        _sculptures.Clear();
        _placed.Clear();
    }
}
