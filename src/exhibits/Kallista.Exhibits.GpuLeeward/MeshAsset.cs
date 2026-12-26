using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kallista.Exhibits.GpuLeeward;

[StructLayout(LayoutKind.Sequential)]
internal struct GpuMeshVertex
{
    public Vector3 Position;
    public float Ao;
    public Vector3 Normal;
    public float Curvature; // cavity/concavity hint (0 = exposed ridge, 1 = sheltered crease)
}

internal sealed class MeshAsset
{
    public const int DefaultSdfRes = 64;
    private const uint Magic = 0x48534D4B; // "KMSH"
    private const uint Version = 1;

    public required string Name { get; init; }
    public required string Category { get; init; } // "Platonic" or "Sculpture"
    public required Vector3 BoundsMin { get; init; }
    public required Vector3 BoundsMax { get; init; }
    public required Vector3 SdfMin { get; init; }
    public required Vector3 SdfMax { get; init; }
    public required int SdfRes { get; init; }
    public required GpuMeshVertex[] Vertices { get; init; }
    public required uint[] Indices { get; init; }
    public required Half[] Sdf { get; init; } // length = SdfRes^3, z-major: z*R*R + y*R + x

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = File.Create(path);
        using var brotli = new BrotliStream(fs, CompressionLevel.Optimal);
        using var bw = new BinaryWriter(brotli);

        bw.Write(Magic);
        bw.Write(Version);
        bw.Write(Name);
        bw.Write(Category);
        WriteVec3(bw, BoundsMin);
        WriteVec3(bw, BoundsMax);
        WriteVec3(bw, SdfMin);
        WriteVec3(bw, SdfMax);
        bw.Write(SdfRes);

        bw.Write(Vertices.Length);
        bw.Write(Indices.Length);

        for (int i = 0; i < Vertices.Length; i++)
        {
            ref readonly var v = ref Vertices[i];
            bw.Write((Half)v.Position.X);
            bw.Write((Half)v.Position.Y);
            bw.Write((Half)v.Position.Z);
            bw.Write((Half)v.Normal.X);
            bw.Write((Half)v.Normal.Y);
            bw.Write((Half)v.Normal.Z);
            bw.Write((byte)Math.Clamp((int)MathF.Round(v.Ao * 255f), 0, 255));
            bw.Write((byte)Math.Clamp((int)MathF.Round(v.Curvature * 255f), 0, 255));
        }

        bool use16 = Vertices.Length <= 65535;
        bw.Write(use16);
        if (use16)
        {
            for (int i = 0; i < Indices.Length; i++)
                bw.Write((ushort)Indices[i]);
        }
        else
        {
            for (int i = 0; i < Indices.Length; i++)
                bw.Write(Indices[i]);
        }

        for (int i = 0; i < Sdf.Length; i++)
            bw.Write(Sdf[i]);
    }

    public static MeshAsset Load(string path)
    {
        using var fs = File.OpenRead(path);
        using var brotli = new BrotliStream(fs, CompressionMode.Decompress);
        using var br = new BinaryReader(brotli);

        uint magic = br.ReadUInt32();
        uint ver = br.ReadUInt32();
        if (magic != Magic || ver != Version)
            throw new InvalidDataException($"Invalid .kmesh header in {path}");

        string name = br.ReadString();
        string category = br.ReadString();
        Vector3 bmin = ReadVec3(br);
        Vector3 bmax = ReadVec3(br);
        Vector3 smin = ReadVec3(br);
        Vector3 smax = ReadVec3(br);
        int sdfRes = br.ReadInt32();

        int vCount = br.ReadInt32();
        int iCount = br.ReadInt32();

        var verts = new GpuMeshVertex[vCount];
        for (int i = 0; i < vCount; i++)
        {
            float px = (float)br.ReadHalf();
            float py = (float)br.ReadHalf();
            float pz = (float)br.ReadHalf();
            float nx = (float)br.ReadHalf();
            float ny = (float)br.ReadHalf();
            float nz = (float)br.ReadHalf();
            float ao = br.ReadByte() / 255f;
            float curv = br.ReadByte() / 255f;
            Vector3 n = new(nx, ny, nz);
            float nl = n.Length();
            if (nl > 1e-6f) n /= nl; else n = Vector3.UnitY;
            verts[i] = new GpuMeshVertex
            {
                Position = new Vector3(px, py, pz),
                Normal = n,
                Ao = ao,
                Curvature = curv,
            };
        }

        bool use16 = br.ReadBoolean();
        var indices = new uint[iCount];
        if (use16)
        {
            for (int i = 0; i < iCount; i++)
                indices[i] = br.ReadUInt16();
        }
        else
        {
            for (int i = 0; i < iCount; i++)
                indices[i] = br.ReadUInt32();
        }

        var sdf = new Half[sdfRes * sdfRes * sdfRes];
        for (int i = 0; i < sdf.Length; i++)
            sdf[i] = br.ReadHalf();

        return new MeshAsset
        {
            Name = name,
            Category = category,
            BoundsMin = bmin,
            BoundsMax = bmax,
            SdfMin = smin,
            SdfMax = smax,
            SdfRes = sdfRes,
            Vertices = verts,
            Indices = indices,
            Sdf = sdf,
        };
    }

    private static void WriteVec3(BinaryWriter bw, Vector3 v)
    {
        bw.Write(v.X); bw.Write(v.Y); bw.Write(v.Z);
    }

    private static Vector3 ReadVec3(BinaryReader br) =>
        new(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
}
