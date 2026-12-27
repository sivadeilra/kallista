using System.Numerics;
using System.Runtime.InteropServices;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;

namespace Kallista.Exhibits.GpuLeeward;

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
            var mn = Asset.BoundsMin;
            var mx = Asset.BoundsMax;
            float rx = MathF.Max(MathF.Abs(mn.X), MathF.Abs(mx.X));
            float rz = MathF.Max(MathF.Abs(mn.Z), MathF.Abs(mx.Z));
            return MathF.Sqrt(rx * rx + rz * rz);
        }
    }

    public void Dispose()
    {
        SdfSrv.Dispose(); SdfSrv = default;
        SdfTex.Dispose(); SdfTex = default;
        IndexBuffer.Dispose(); IndexBuffer = default;
        VertexBuffer.Dispose(); VertexBuffer = default;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct PlacedObjectGpu
{
    public Matrix4x4 World;
    public Matrix4x4 InvWorld;
    public Vector4 SdfMinAndScale; // xyz = SdfMin, w = uniformScale
    public Vector4 SdfInvSpanAndMat; // xyz = 1 / (SdfMax - SdfMin), w = materialKind (0=marble, 1=basalt/platonic, 2=travertine)
}

internal sealed class PlacedInstance
{
    public required GpuModel Model { get; init; }
    public required Vector3 Position { get; init; }
    public required float Scale { get; init; }
    public required float Yaw { get; init; }
    public required float MaterialKind { get; init; }
    public required Matrix4x4 World { get; init; }
    public required Matrix4x4 InvWorld { get; init; }
}

internal sealed unsafe class LeewardScene : IDisposable
{
    public const int MaxPlaced = 6;

    // Bounding volume: 2.50 x 1.25 x 2.00 (exact 160 x 80 x 128 isotropic 1/64 cubic voxels)
    public static readonly Vector3 BoxMin = new(-1.25f, 0.00f, -1.00f);
    public static readonly Vector3 BoxMax = new( 1.25f, 1.25f,  1.00f);

    private readonly List<GpuModel> _sculptures = new();
    private readonly List<GpuModel> _platonics = new();
    private readonly List<PlacedInstance> _placed = new();

    private ComPtr<ID3D11Texture3D> _dummySdfTex;
    private ComPtr<ID3D11ShaderResourceView> _dummySdfSrv;

    public IReadOnlyList<PlacedInstance> Placed => _placed;
    public ComPtr<ID3D11ShaderResourceView> DummySdfSrv => _dummySdfSrv;

    public static readonly string[] EnsembleNames =
    {
        "Mixed Vitrine",
        "Caesar & Solids",
        "Thinker & Polyhedra",
        "Eagle & Monoliths",
        "Classical Forum",
        "Sculpture Study",
    };

    public void Initialize(ComPtr<ID3D11Device> device)
    {
        foreach (var solid in PlatonicSolids.CreateAll())
            _platonics.Add(UploadModel(device, solid));

        string assetsDir = FindAssetsDirectory();
        string[] order = { "caesar.kmesh", "thinker.kmesh", "eagle.kmesh", "seneca.kmesh", "napoleon.kmesh" };
        foreach (string file in order)
        {
            string full = Path.Combine(assetsDir, file);
            if (File.Exists(full))
                _sculptures.Add(UploadModel(device, MeshAsset.Load(full)));
        }

        // Create a tiny 4^3 fallback SDF filled with +10 so unused slots contribute nothing
        const int D = 4;
        var fill = new Half[D * D * D];
        Array.Fill(fill, (Half)10f);
        var desc = new Texture3DDesc
        {
            Width = D, Height = D, Depth = D,
            MipLevels = 1,
            Format = Format.FormatR16Float,
            Usage = Usage.Immutable,
            BindFlags = (uint)BindFlag.ShaderResource,
        };
        fixed (Half* p = fill)
        {
            var init = new SubresourceData
            {
                PSysMem = p,
                SysMemPitch = D * 2,
                SysMemSlicePitch = D * D * 2,
            };
            SilkMarshal.ThrowHResult(device.CreateTexture3D(&desc, &init, _dummySdfTex.GetAddressOf()));
        }
        SilkMarshal.ThrowHResult(device.CreateShaderResourceView((ID3D11Resource*)_dummySdfTex.Handle, (ShaderResourceViewDesc*)null, _dummySdfSrv.GetAddressOf()));
    }

    public void Compose(int ensembleIndex, int seed, Vector2? avoidWitnessXZ = null)
    {
        _placed.Clear();
        var rng = new Random(seed * 7919 + ensembleIndex * 104729 + 17);

        GpuModel? FindSculpture(string partial) =>
            _sculptures.FirstOrDefault(s => s.Asset.Name.Contains(partial, StringComparison.OrdinalIgnoreCase));
        GpuModel? FindPlatonic(string partial) =>
            _platonics.FirstOrDefault(p => p.Asset.Name.Contains(partial, StringComparison.OrdinalIgnoreCase));

        switch (ensembleIndex)
        {
            case 1: // Caesar & Solids — Caesar faces straight into the oncoming -X wind, 15 deg off-center toward viewer
                TryPlaceSpecific(FindSculpture("Caesar"), new Vector3(0.06f, 0f, -0.08f), 0.78f, CaesarIntoWindYaw(), 0f);
                TryPlaceSpecific(FindPlatonic("Octahedron"), new Vector3(-0.62f, 0f, 0.28f), 0.40f, RandYaw(rng), 1f);
                TryPlaceSpecific(FindPlatonic("Icosahedron"), new Vector3(0.48f, 0f, 0.36f), 0.34f, RandYaw(rng), 1f);
                TryPlaceSpecific(FindPlatonic("Cube"), new Vector3(-0.48f, 0f, -0.46f), 0.28f, RandYaw(rng), 1f);
                break;

            case 2: // Thinker & Polyhedra
                TryPlaceSpecific(FindSculpture("Thinker"), new Vector3(-0.05f, 0f, 0.04f), 0.80f, YawFacingWind(rng, 0.45f), 0f);
                TryPlaceSpecific(FindPlatonic("Dodecahedron"), new Vector3(-0.64f, 0f, -0.28f), 0.36f, RandYaw(rng), 1f);
                TryPlaceSpecific(FindPlatonic("Tetrahedron"), new Vector3(0.45f, 0f, -0.36f), 0.42f, RandYaw(rng), 1f);
                TryPlaceSpecific(FindPlatonic("Octahedron"), new Vector3(0.32f, 0f, 0.48f), 0.30f, RandYaw(rng), 1f);
                break;

            case 3: // Eagle & Monoliths
                TryPlaceSpecific(FindSculpture("Eagle"), new Vector3(-0.10f, 0f, -0.04f), 0.80f, YawFacingWind(rng, 0.4f), 0f);
                TryPlaceSpecific(FindPlatonic("Cube"), new Vector3(-0.66f, 0f, 0.34f), 0.38f, RandYaw(rng), 1f);
                TryPlaceSpecific(FindPlatonic("Icosahedron"), new Vector3(0.44f, 0f, 0.30f), 0.36f, RandYaw(rng), 1f);
                TryPlaceSpecific(FindPlatonic("Tetrahedron"), new Vector3(-0.42f, 0f, -0.52f), 0.33f, RandYaw(rng), 1f);
                break;

            case 4: // Classical Forum
                TryPlaceSpecific(FindSculpture("Caesar"), new Vector3(-0.36f, 0f, -0.30f), 0.72f, CaesarIntoWindYaw(), 0f);
                TryPlaceSpecific(FindSculpture("Socrates"), new Vector3(0.18f, 0f, 0.30f), 0.66f, RandYaw(rng), 2f);
                TryPlaceSpecific(FindSculpture("Napoleon"), new Vector3(0.38f, 0f, -0.36f), 0.66f, YawFacingWind(rng, 0.6f), 0f);
                TryPlaceSpecific(FindPlatonic("Octahedron"), new Vector3(-0.68f, 0f, 0.36f), 0.34f, RandYaw(rng), 1f);
                break;

            case 5: // Sculpture Study (all 5 museum pieces arranged cleanly)
                TryPlaceSpecific(FindSculpture("Caesar"), new Vector3(-0.64f, 0f, -0.42f), 0.66f, CaesarIntoWindYaw(), 0f);
                TryPlaceSpecific(FindSculpture("Thinker"), new Vector3(-0.14f, 0f, 0.04f), 0.76f, 0.35f, 0f);
                TryPlaceSpecific(FindSculpture("Eagle"), new Vector3(0.46f, 0f, -0.38f), 0.72f, -0.5f, 2f);
                TryPlaceSpecific(FindSculpture("Socrates"), new Vector3(-0.62f, 0f, 0.46f), 0.60f, 0.4f, 2f);
                TryPlaceSpecific(FindSculpture("Napoleon"), new Vector3(0.45f, 0f, 0.44f), 0.64f, -0.35f, 0f);
                break;

            default: // 0: Mixed Vitrine — random selection of 2 sculptures + 2–3 Platonic solids
                if (_sculptures.Count > 0)
                {
                    var scPool = _sculptures.OrderBy(_ => rng.Next()).Take(Math.Min(2, _sculptures.Count)).ToList();
                    for (int i = 0; i < scPool.Count; i++)
                    {
                        float h = 0.64f + (float)rng.NextDouble() * 0.18f;
                        PlaceNonOverlapping(rng, scPool[i], h, i == 0 ? 0f : 2f, preferCenter: i == 0, avoidWitnessXZ);
                    }
                }
                int platCount = 2 + rng.Next(2); // 2 or 3 solids
                var plPool = _platonics.OrderBy(_ => rng.Next()).Take(platCount).ToList();
                foreach (var pl in plPool)
                {
                    float h = 0.27f + (float)rng.NextDouble() * 0.20f;
                    PlaceNonOverlapping(rng, pl, h, 1f, preferCenter: false, avoidWitnessXZ);
                }
                break;
        }
    }

    private void TryPlaceSpecific(GpuModel? model, Vector3 pos, float scale, float yaw, float matKind)
    {
        if (model is null || _placed.Count >= MaxPlaced) return;
        AddInstance(model, pos, scale, yaw, matKind);
    }

    private void PlaceNonOverlapping(Random rng, GpuModel model, float scale, float matKind, bool preferCenter, Vector2? avoidWitnessXZ)
    {
        if (_placed.Count >= MaxPlaced) return;
        float r = model.HorizontalRadius * scale;

        for (int attempt = 0; attempt < 80; attempt++)
        {
            float xRangeMin = preferCenter ? -0.45f : -0.82f;
            float xRangeMax = preferCenter ?  0.22f :  0.52f;
            float zRange = preferCenter ? 0.42f : 0.62f;

            float x = xRangeMin + (float)rng.NextDouble() * (xRangeMax - xRangeMin);
            float z = ((float)rng.NextDouble() * 2f - 1f) * zRange;

            bool ok = true;
            if (avoidWitnessXZ is Vector2 wit)
            {
                float minWitSep = r + 0.20f;
                float wx = x - wit.X, wz = z - wit.Y;
                if (wx * wx + wz * wz < minWitSep * minWitSep)
                    ok = false;
            }
            foreach (var other in _placed)
            {
                if (!ok) break;
                float minSep = r + other.Model.HorizontalRadius * other.Scale + 0.13f;
                float dx = x - other.Position.X, dz = z - other.Position.Z;
                if (dx * dx + dz * dz < minSep * minSep)
                {
                    ok = false;
                    break;
                }
            }

            if (ok)
            {
                float yaw = model.Asset.Name.Contains("Caesar", StringComparison.OrdinalIgnoreCase)
                    ? CaesarIntoWindYaw((float)((rng.NextDouble() * 2.0 - 1.0) * 0.06))
                    : (model.Asset.Category == "Sculpture" ? YawFacingWind(rng, 0.85f) : RandYaw(rng));
                AddInstance(model, new Vector3(x, 0f, z), scale, yaw, matKind);
                return;
            }
        }
    }

    private void AddInstance(GpuModel model, Vector3 pos, float scale, float yaw, float matKind)
    {
        Matrix4x4 world = Matrix4x4.CreateScale(scale)
                        * Matrix4x4.CreateRotationY(yaw)
                        * Matrix4x4.CreateTranslation(pos);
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

    private static float YawFacingWind(Random rng, float spreadRad) =>
        (float)((rng.NextDouble() * 2.0 - 1.0) * spreadRad);

    /// <summary>
    /// At Yaw = 0, caesar.kmesh's nose points along (+0.393, 0, -0.919) (-66.84 deg).
    /// Rotating by +1.713 rad (+98.16 deg) aims his nose &amp; gaze along (-cos 15 deg, 0, -sin 15 deg):
    /// straight into the oncoming -X wind, 15 degrees off-center toward the front of the vitrine.
    /// </summary>
    private static float CaesarIntoWindYaw(float jitterRad = 0f) => 1.7132f + jitterRad;

    private static GpuModel UploadModel(ComPtr<ID3D11Device> device, MeshAsset asset)
    {
        var model = new GpuModel
        {
            Asset = asset,
            IndexCount = asset.Indices.Length,
        };

        var vbDesc = new BufferDesc
        {
            ByteWidth = (uint)(asset.Vertices.Length * sizeof(GpuMeshVertex)),
            Usage = Usage.Immutable,
            BindFlags = (uint)BindFlag.VertexBuffer,
        };
        fixed (GpuMeshVertex* pV = asset.Vertices)
        {
            var init = new SubresourceData { PSysMem = pV };
            SilkMarshal.ThrowHResult(device.CreateBuffer(&vbDesc, &init, model.VertexBuffer.GetAddressOf()));
        }

        var ibDesc = new BufferDesc
        {
            ByteWidth = (uint)(asset.Indices.Length * sizeof(uint)),
            Usage = Usage.Immutable,
            BindFlags = (uint)BindFlag.IndexBuffer,
        };
        fixed (uint* pI = asset.Indices)
        {
            var init = new SubresourceData { PSysMem = pI };
            SilkMarshal.ThrowHResult(device.CreateBuffer(&ibDesc, &init, model.IndexBuffer.GetAddressOf()));
        }

        int R = asset.SdfRes;
        var texDesc = new Texture3DDesc
        {
            Width = (uint)R,
            Height = (uint)R,
            Depth = (uint)R,
            MipLevels = 1,
            Format = Format.FormatR16Float,
            Usage = Usage.Immutable,
            BindFlags = (uint)BindFlag.ShaderResource,
        };
        fixed (Half* pS = asset.Sdf)
        {
            var init = new SubresourceData
            {
                PSysMem = pS,
                SysMemPitch = (uint)(R * 2),
                SysMemSlicePitch = (uint)(R * R * 2),
            };
            SilkMarshal.ThrowHResult(device.CreateTexture3D(&texDesc, &init, model.SdfTex.GetAddressOf()));
        }
        SilkMarshal.ThrowHResult(device.CreateShaderResourceView((ID3D11Resource*)model.SdfTex.Handle, (ShaderResourceViewDesc*)null, model.SdfSrv.GetAddressOf()));

        return model;
    }

    private static string FindAssetsDirectory()
    {
        string local = Path.Combine(AppContext.BaseDirectory, "Assets");
        if (Directory.Exists(local)) return local;

        string repo = @"D:\kallista\src\exhibits\Kallista.Exhibits.GpuLeeward\Assets";
        if (Directory.Exists(repo)) return repo;

        return local;
    }

    public void Dispose()
    {
        foreach (var s in _sculptures) s.Dispose();
        foreach (var p in _platonics) p.Dispose();
        _sculptures.Clear();
        _platonics.Clear();
        _dummySdfSrv.Dispose(); _dummySdfSrv = default;
        _dummySdfTex.Dispose(); _dummySdfTex = default;
    }
}
