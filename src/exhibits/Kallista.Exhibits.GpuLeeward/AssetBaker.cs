using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Kallista.Exhibits.GpuLeeward;

internal enum ScanUpAxis
{
    YUp,
    ZUp,
    NegZUp,
}

/// <summary>
/// Offline asset compiler (--bake-assets &lt;stagingDir&gt; &lt;outAssetsDir&gt;):
/// reads raw museum STL/OBJ/GLB scans, normalizes upright coordinates onto [0,1],
/// simplifies dense laser scans via Garland-Heckbert Quadric Error Metrics (QEM),
/// computes smooth normals + discrete concavity + BVH-raytraced ambient occlusion,
/// and bakes an exact 64^3 local Signed Distance Field into compact .kmesh files.
/// </summary>
internal static class AssetBaker
{
    private const int TargetTriangles = 48_000;

    public static void BakeAll(string stagingDir, string outDir)
    {
        Directory.CreateDirectory(outDir);

        var jobs = new (string OutId, string DisplayName, string FileRel, ScanUpAxis Up, float YawDeg)[]
        {
            ("caesar",   "Julius Caesar",     "caesar.stl",                          ScanUpAxis.ZUp,    160f),
            ("thinker",  "The Thinker",       "the-thinker-plain.glb",               ScanUpAxis.ZUp,      0f),
            ("eagle",    "Striding Eagle",    @"eagle\Eagle_custom_Normals.obj",     ScanUpAxis.YUp,    150f),
            ("seneca",   "Socrates & Seneca", @"seneca\DH2_Socrates and Seneca.stl", ScanUpAxis.ZUp,      0f),
            ("napoleon", "Napoleon Bust",     @"napoleon\NAPOLEON_fix.OBJ",          ScanUpAxis.NegZUp, 160f),
        };

        // Skip already-baked .kmesh files unless missing
        foreach (var job in jobs)
        {
            string outCheck = Path.Combine(outDir, $"{job.OutId}.kmesh");
            if (File.Exists(outCheck))
            {
                Console.WriteLine($"[OK] Cached {job.DisplayName} ({Path.GetFileName(outCheck)})");
                continue;
            }
            string srcPath = Path.Combine(stagingDir, job.FileRel);
            if (!File.Exists(srcPath))
            {
                Console.WriteLine($"[SKIP] Missing {srcPath}");
                continue;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            Console.Write($"Baking {job.DisplayName} ({Path.GetFileName(srcPath)})... ");

            var (rawVerts, rawTris) = LoadRaw(srcPath);
            Console.Write($"loaded {rawVerts.Count:N0}v/{rawTris.Count / 3:N0}t -> ");

            NormalizeTransform(rawVerts, job.Up, job.YawDeg);

            if (rawTris.Count / 3 > 450_000)
            {
                (rawVerts, rawTris) = PreClusterFine(rawVerts, rawTris, gridRes: 540);
                Console.Write($"preweld {rawTris.Count / 3:N0}t -> ");
            }

            if (rawTris.Count / 3 > TargetTriangles)
            {
                (rawVerts, rawTris) = SimplifyQem(rawVerts, rawTris, TargetTriangles);
                Console.Write($"QEM {rawVerts.Count:N0}v/{rawTris.Count / 3:N0}t -> ");
            }

            // Re-normalize tightly after simplification so base sits exactly at y = 0, height = 1
            NormalizeBoundsOnly(rawVerts, out Vector3 bmin, out Vector3 bmax);

            var normals = ComputeSmoothNormals(rawVerts, rawTris);
            var curvature = ComputeConcavity(rawVerts, normals, rawTris);

            var bvh = Bvh.Build(rawVerts, rawTris);
            var ao = ComputeAmbientOcclusion(rawVerts, normals, bvh);
            var sdf = ComputeLocalSdf(bvh, bmin, bmax, MeshAsset.DefaultSdfRes, out Vector3 smin, out Vector3 smax);

            var gpuVerts = new GpuMeshVertex[rawVerts.Count];
            for (int i = 0; i < rawVerts.Count; i++)
            {
                gpuVerts[i] = new GpuMeshVertex
                {
                    Position = rawVerts[i],
                    Normal = normals[i],
                    Ao = ao[i],
                    Curvature = curvature[i],
                };
            }

            var uintIdx = new uint[rawTris.Count];
            for (int i = 0; i < rawTris.Count; i++)
                uintIdx[i] = (uint)rawTris[i];

            var asset = new MeshAsset
            {
                Name = job.DisplayName,
                Category = "Sculpture",
                BoundsMin = bmin,
                BoundsMax = bmax,
                SdfMin = smin,
                SdfMax = smax,
                SdfRes = MeshAsset.DefaultSdfRes,
                Vertices = gpuVerts,
                Indices = uintIdx,
                Sdf = sdf,
            };

            string outPath = Path.Combine(outDir, $"{job.OutId}.kmesh");
            asset.Save(outPath);
            long bytes = new FileInfo(outPath).Length;
            Console.WriteLine($"saved {bytes / 1024.0:0.0} KB in {sw.Elapsed.TotalSeconds:0.2}s");
        }
    }

    private static (List<Vector3> Verts, List<int> Tris) LoadRaw(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".stl" => LoadBinaryStl(path),
            ".obj" => LoadObj(path),
            ".glb" => LoadPlainGlb(path),
            _ => throw new NotSupportedException($"Unsupported mesh format: {ext}")
        };
    }

    private static (List<Vector3> Verts, List<int> Tris) LoadBinaryStl(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        int triCount = BitConverter.ToInt32(bytes, 80);
        var rawPts = new Vector3[triCount * 3];
        Vector3 bmin = new(float.MaxValue), bmax = new(float.MinValue);

        int off = 84;
        for (int t = 0; t < triCount; t++)
        {
            off += 12; // skip facet normal
            for (int k = 0; k < 3; k++)
            {
                float x = BitConverter.ToSingle(bytes, off);
                float y = BitConverter.ToSingle(bytes, off + 4);
                float z = BitConverter.ToSingle(bytes, off + 8);
                off += 12;
                Vector3 v = new(x, y, z);
                rawPts[t * 3 + k] = v;
                bmin = Vector3.Min(bmin, v);
                bmax = Vector3.Max(bmax, v);
            }
            off += 2; // attr byte count
        }

        return WeldExact(rawPts, bmin, bmax);
    }

    private static (List<Vector3> Verts, List<int> Tris) LoadObj(string path)
    {
        var verts = new List<Vector3>(300_000);
        var tris = new List<int>(900_000);
        Span<int> faceBuf = stackalloc int[16];

        using var sr = new StreamReader(path);
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            if (line.Length < 3) continue;
            if (line[0] == 'v' && line[1] == ' ')
            {
                var span = line.AsSpan(2).Trim();
                int s1 = span.IndexOf(' ');
                if (s1 < 0) continue;
                float x = float.Parse(span[..s1], CultureInfo.InvariantCulture);
                span = span[(s1 + 1)..].TrimStart();
                int s2 = span.IndexOf(' ');
                if (s2 < 0) continue;
                float y = float.Parse(span[..s2], CultureInfo.InvariantCulture);
                span = span[(s2 + 1)..].TrimStart();
                int s3 = span.IndexOf(' ');
                float z = float.Parse(s3 >= 0 ? span[..s3] : span, CultureInfo.InvariantCulture);
                verts.Add(new Vector3(x, y, z));
            }
            else if (line[0] == 'f' && line[1] == ' ')
            {
                var span = line.AsSpan(2).Trim();
                int count = 0;
                while (!span.IsEmpty && count < faceBuf.Length)
                {
                    int sp = span.IndexOf(' ');
                    var tok = sp >= 0 ? span[..sp] : span;
                    int sl = tok.IndexOf('/');
                    var idxStr = sl >= 0 ? tok[..sl] : tok;
                    if (!idxStr.IsEmpty && int.TryParse(idxStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int vi))
                    {
                        faceBuf[count++] = vi > 0 ? vi - 1 : verts.Count + vi;
                    }
                    if (sp < 0) break;
                    span = span[(sp + 1)..].TrimStart();
                }
                for (int k = 1; k + 1 < count; k++)
                {
                    tris.Add(faceBuf[0]);
                    tris.Add(faceBuf[k]);
                    tris.Add(faceBuf[k + 1]);
                }
            }
        }

        return WeldIndexed(verts, tris);
    }

    private static (List<Vector3> Verts, List<int> Tris) LoadPlainGlb(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        int jsonLen = BitConverter.ToInt32(data, 12);
        string jsonStr = Encoding.UTF8.GetString(data, 20, jsonLen);
        int binChunkHeader = 20 + jsonLen;
        byte[] bin = data.AsSpan(binChunkHeader + 8, BitConverter.ToInt32(data, binChunkHeader)).ToArray();

        using var doc = JsonDocument.Parse(jsonStr);
        var root = doc.RootElement;
        var accessors = root.GetProperty("accessors");
        var bufferViews = root.GetProperty("bufferViews");
        var prim = root.GetProperty("meshes")[0].GetProperty("primitives")[0];

        int idxAccIdx = prim.GetProperty("indices").GetInt32();
        int posAccIdx = prim.GetProperty("attributes").GetProperty("POSITION").GetInt32();

        var idxAcc = accessors[idxAccIdx];
        var idxBv = bufferViews[idxAcc.GetProperty("bufferView").GetInt32()];
        int idxOff = (idxBv.TryGetProperty("byteOffset", out var ibo) ? ibo.GetInt32() : 0)
                   + (idxAcc.TryGetProperty("byteOffset", out var iao) ? iao.GetInt32() : 0);
        int idxCount = idxAcc.GetProperty("count").GetInt32();
        int idxCompType = idxAcc.GetProperty("componentType").GetInt32();

        var tris = new List<int>(idxCount);
        for (int i = 0; i < idxCount; i++)
        {
            if (idxCompType == 5123) // UNSIGNED_SHORT
                tris.Add(BitConverter.ToUInt16(bin, idxOff + i * 2));
            else if (idxCompType == 5125) // UNSIGNED_INT
                tris.Add((int)BitConverter.ToUInt32(bin, idxOff + i * 4));
        }

        var posAcc = accessors[posAccIdx];
        var posBv = bufferViews[posAcc.GetProperty("bufferView").GetInt32()];
        int posOff = (posBv.TryGetProperty("byteOffset", out var pbo) ? pbo.GetInt32() : 0)
                   + (posAcc.TryGetProperty("byteOffset", out var pao) ? pao.GetInt32() : 0);
        int posCount = posAcc.GetProperty("count").GetInt32();
        int posCompType = posAcc.GetProperty("componentType").GetInt32();
        int posStride = posBv.TryGetProperty("byteStride", out var pbs) ? pbs.GetInt32() : (posCompType == 5122 ? 6 : 12);

        var verts = new List<Vector3>(posCount);
        for (int i = 0; i < posCount; i++)
        {
            int o = posOff + i * posStride;
            if (posCompType == 5122) // SHORT normalized
            {
                float x = BitConverter.ToInt16(bin, o) / 32767f;
                float y = BitConverter.ToInt16(bin, o + 2) / 32767f;
                float z = BitConverter.ToInt16(bin, o + 4) / 32767f;
                verts.Add(new Vector3(x, y, z));
            }
            else
            {
                float x = BitConverter.ToSingle(bin, o);
                float y = BitConverter.ToSingle(bin, o + 4);
                float z = BitConverter.ToSingle(bin, o + 8);
                verts.Add(new Vector3(x, y, z));
            }
        }

        return WeldIndexed(verts, tris);
    }

    private static (List<Vector3> Verts, List<int> Tris) WeldExact(Vector3[] rawTriPts, Vector3 bmin, Vector3 bmax)
    {
        float diag = MathF.Max(1e-5f, (bmax - bmin).Length());
        float invEps = 200_000f / diag;

        var map = new Dictionary<(long, long, long), int>(rawTriPts.Length / 2);
        var verts = new List<Vector3>(rawTriPts.Length / 2);
        var tris = new List<int>(rawTriPts.Length);

        Span<int> idx = stackalloc int[3];
        for (int t = 0; t < rawTriPts.Length; t += 3)
        {
            for (int k = 0; k < 3; k++)
            {
                Vector3 p = rawTriPts[t + k];
                var key = (
                    (long)MathF.Round((p.X - bmin.X) * invEps),
                    (long)MathF.Round((p.Y - bmin.Y) * invEps),
                    (long)MathF.Round((p.Z - bmin.Z) * invEps));
                if (!map.TryGetValue(key, out int vi))
                {
                    vi = verts.Count;
                    map[key] = vi;
                    verts.Add(p);
                }
                idx[k] = vi;
            }
            if (idx[0] != idx[1] && idx[1] != idx[2] && idx[2] != idx[0])
            {
                tris.Add(idx[0]); tris.Add(idx[1]); tris.Add(idx[2]);
            }
        }
        return (verts, tris);
    }

    private static (List<Vector3> Verts, List<int> Tris) WeldIndexed(List<Vector3> inVerts, List<int> inTris)
    {
        Vector3 bmin = new(float.MaxValue), bmax = new(float.MinValue);
        foreach (var v in inVerts) { bmin = Vector3.Min(bmin, v); bmax = Vector3.Max(bmax, v); }
        float diag = MathF.Max(1e-5f, (bmax - bmin).Length());
        float invEps = 200_000f / diag;

        var map = new Dictionary<(long, long, long), int>(inVerts.Count);
        var remap = new int[inVerts.Count];
        var outVerts = new List<Vector3>(inVerts.Count);

        for (int i = 0; i < inVerts.Count; i++)
        {
            Vector3 p = inVerts[i];
            var key = (
                (long)MathF.Round((p.X - bmin.X) * invEps),
                (long)MathF.Round((p.Y - bmin.Y) * invEps),
                (long)MathF.Round((p.Z - bmin.Z) * invEps));
            if (!map.TryGetValue(key, out int vi))
            {
                vi = outVerts.Count;
                map[key] = vi;
                outVerts.Add(p);
            }
            remap[i] = vi;
        }

        var outTris = new List<int>(inTris.Count);
        for (int t = 0; t < inTris.Count; t += 3)
        {
            int a = remap[inTris[t]], b = remap[inTris[t + 1]], c = remap[inTris[t + 2]];
            if (a != b && b != c && c != a)
            {
                outTris.Add(a); outTris.Add(b); outTris.Add(c);
            }
        }
        return (outVerts, outTris);
    }

    private static void NormalizeTransform(List<Vector3> verts, ScanUpAxis up, float yawDeg)
    {
        Quaternion yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawDeg * MathF.PI / 180f);
        for (int i = 0; i < verts.Count; i++)
        {
            Vector3 p = verts[i];
            p = up switch
            {
                ScanUpAxis.ZUp => new Vector3(p.X, p.Z, -p.Y),
                ScanUpAxis.NegZUp => new Vector3(p.X, -p.Z, p.Y),
                _ => p,
            };
            verts[i] = Vector3.Transform(p, yaw);
        }
        NormalizeBoundsOnly(verts, out _, out _);
    }

    private static void NormalizeBoundsOnly(List<Vector3> verts, out Vector3 bmin, out Vector3 bmax)
    {
        bmin = new Vector3(float.MaxValue);
        bmax = new Vector3(float.MinValue);
        for (int i = 0; i < verts.Count; i++)
        {
            bmin = Vector3.Min(bmin, verts[i]);
            bmax = Vector3.Max(bmax, verts[i]);
        }
        float h = MathF.Max(1e-6f, bmax.Y - bmin.Y);
        Vector3 origin = new((bmin.X + bmax.X) * 0.5f, bmin.Y, (bmin.Z + bmax.Z) * 0.5f);

        bmin = new Vector3(float.MaxValue);
        bmax = new Vector3(float.MinValue);
        for (int i = 0; i < verts.Count; i++)
        {
            Vector3 p = (verts[i] - origin) / h;
            verts[i] = p;
            bmin = Vector3.Min(bmin, p);
            bmax = Vector3.Max(bmax, p);
        }
    }

    /// <summary>
    /// Ultra-fine quadric-representative clustering on a high-res grid (e.g. 540^3) to bring
    /// multi-million-triangle laser scans down to ~300k triangles before exact QEM edge collapse.
    /// </summary>
    private static (List<Vector3> Verts, List<int> Tris) PreClusterFine(List<Vector3> verts, List<int> tris, int gridRes)
    {
        Vector3 bmin = new(float.MaxValue), bmax = new(float.MinValue);
        foreach (var v in verts) { bmin = Vector3.Min(bmin, v); bmax = Vector3.Max(bmax, v); }
        float maxSpan = MathF.Max(1e-5f, MathF.Max(bmax.X - bmin.X, MathF.Max(bmax.Y - bmin.Y, bmax.Z - bmin.Z)));
        float invCell = gridRes / maxSpan;

        var cellMap = new Dictionary<int, int>(verts.Count / 3);
        var remap = new int[verts.Count];
        var sumPos = new List<Vector3>();
        var counts = new List<int>();

        for (int i = 0; i < verts.Count; i++)
        {
            Vector3 p = verts[i];
            int gx = Math.Clamp((int)((p.X - bmin.X) * invCell), 0, gridRes);
            int gy = Math.Clamp((int)((p.Y - bmin.Y) * invCell), 0, gridRes);
            int gz = Math.Clamp((int)((p.Z - bmin.Z) * invCell), 0, gridRes);
            int key = (gz * (gridRes + 2) + gy) * (gridRes + 2) + gx;
            if (!cellMap.TryGetValue(key, out int ci))
            {
                ci = sumPos.Count;
                cellMap[key] = ci;
                sumPos.Add(p);
                counts.Add(1);
            }
            else
            {
                sumPos[ci] += p;
                counts[ci]++;
            }
            remap[i] = ci;
        }

        for (int i = 0; i < sumPos.Count; i++)
            sumPos[i] /= counts[i];

        var outTris = new List<int>(tris.Count / 2);
        for (int t = 0; t < tris.Count; t += 3)
        {
            int a = remap[tris[t]], b = remap[tris[t + 1]], c = remap[tris[t + 2]];
            if (a != b && b != c && c != a)
            {
                outTris.Add(a); outTris.Add(b); outTris.Add(c);
            }
        }
        return (sumPos, outTris);
    }

    // ---------- Garland-Heckbert Threshold-Pass QEM Simplification ----------

    private struct SymMat
    {
        public double M0, M1, M2, M3, M4, M5, M6, M7, M8, M9;

        public static SymMat FromPlane(double a, double b, double c, double d) => new()
        {
            M0 = a * a, M1 = a * b, M2 = a * c, M3 = a * d,
                        M4 = b * b, M5 = b * c, M6 = b * d,
                                    M7 = c * c, M8 = c * d,
                                                M9 = d * d,
        };

        public static SymMat operator +(in SymMat x, in SymMat y) => new()
        {
            M0 = x.M0 + y.M0, M1 = x.M1 + y.M1, M2 = x.M2 + y.M2, M3 = x.M3 + y.M3,
            M4 = x.M4 + y.M4, M5 = x.M5 + y.M5, M6 = x.M6 + y.M6, M7 = x.M7 + y.M7,
            M8 = x.M8 + y.M8, M9 = x.M9 + y.M9,
        };

        public readonly double Evaluate(Vector3 v)
        {
            double x = v.X, y = v.Y, z = v.Z;
            return M0 * x * x + 2 * M1 * x * y + 2 * M2 * x * z + 2 * M3 * x
                 + M4 * y * y + 2 * M5 * y * z + 2 * M6 * y
                 + M7 * z * z + 2 * M8 * z
                 + M9;
        }

        public readonly bool TrySolveOptimal(out Vector3 p)
        {
            // Det of upper-left 3x3:
            // [ M0 M1 M2 ]
            // [ M1 M4 M5 ]
            // [ M2 M5 M7 ]
            double det = M0 * (M4 * M7 - M5 * M5)
                       - M1 * (M1 * M7 - M5 * M2)
                       + M2 * (M1 * M5 - M4 * M2);
            if (Math.Abs(det) < 1e-12)
            {
                p = default;
                return false;
            }
            double inv = -1.0 / det;
            double px = inv * (M3 * (M4 * M7 - M5 * M5) - M1 * (M6 * M7 - M5 * M8) + M2 * (M6 * M5 - M4 * M8));
            double py = inv * (M0 * (M6 * M7 - M5 * M8) - M3 * (M1 * M7 - M2 * M5) + M2 * (M1 * M8 - M6 * M2));
            double pz = inv * (M0 * (M4 * M8 - M6 * M5) - M1 * (M1 * M8 - M2 * M6) + M3 * (M1 * M5 - M4 * M2));
            p = new Vector3((float)px, (float)py, (float)pz);
            return true;
        }
    }

    private struct QTri
    {
        public int V0, V1, V2;
        public double Err0, Err1, Err2, ErrMin;
        public Vector3 Normal;
        public bool Deleted, Dirty;
    }

    private static (List<Vector3> Verts, List<int> Tris) SimplifyQem(List<Vector3> inVerts, List<int> inTris, int targetTriCount)
    {
        int vCount = inVerts.Count;
        int tCount = inTris.Count / 3;

        var vPos = inVerts.ToArray();
        var vQuad = new SymMat[vCount];
        var vStart = new int[vCount];
        var vRefCount = new int[vCount];
        var vBorder = new bool[vCount];

        var tris = new QTri[tCount];
        for (int t = 0; t < tCount; t++)
        {
            tris[t].V0 = inTris[t * 3];
            tris[t].V1 = inTris[t * 3 + 1];
            tris[t].V2 = inTris[t * 3 + 2];
        }

        var refs = new List<(int Tid, int Tvertex)>(tCount * 4);

        void RebuildRefs(int iter)
        {
            Array.Clear(vRefCount, 0, vCount);
            for (int t = 0; t < tris.Length; t++)
            {
                if (tris[t].Deleted) continue;
                vRefCount[tris[t].V0]++;
                vRefCount[tris[t].V1]++;
                vRefCount[tris[t].V2]++;
            }

            int sum = 0;
            for (int i = 0; i < vCount; i++)
            {
                vStart[i] = sum;
                sum += vRefCount[i];
                vRefCount[i] = 0;
            }
            refs.Clear();
            refs.EnsureCapacity(sum * 2);
            for (int i = 0; i < sum; i++) refs.Add(default);

            for (int t = 0; t < tris.Length; t++)
            {
                ref var tr = ref tris[t];
                if (tr.Deleted) continue;
                Vector3 p0 = vPos[tr.V0], p1 = vPos[tr.V1], p2 = vPos[tr.V2];
                Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
                float len = cross.Length();
                tr.Normal = len > 1e-12f ? cross / len : Vector3.UnitY;

                refs[vStart[tr.V0] + vRefCount[tr.V0]++] = (t, 0);
                refs[vStart[tr.V1] + vRefCount[tr.V1]++] = (t, 1);
                refs[vStart[tr.V2] + vRefCount[tr.V2]++] = (t, 2);

                if (iter == 0)
                {
                    double d = -Vector3.Dot(tr.Normal, p0);
                    var q = SymMat.FromPlane(tr.Normal.X, tr.Normal.Y, tr.Normal.Z, d);
                    vQuad[tr.V0] = vQuad[tr.V0] + q;
                    vQuad[tr.V1] = vQuad[tr.V1] + q;
                    vQuad[tr.V2] = vQuad[tr.V2] + q;
                }
            }

            if (iter == 0)
            {
                // Detect open boundary vertices so open scan rims never shrink
                var vIds = new List<int>(32);
                var vCnts = new List<int>(32);
                for (int i = 0; i < vCount; i++)
                {
                    vIds.Clear(); vCnts.Clear();
                    for (int k = 0; k < vRefCount[i]; k++)
                    {
                        ref var tr = ref tris[refs[vStart[i] + k].Tid];
                        int a = tr.V0, b = tr.V1, c = tr.V2;
                        AccumNeighbor(a); AccumNeighbor(b); AccumNeighbor(c);
                    }
                    for (int j = 0; j < vIds.Count; j++)
                    {
                        if (vIds[j] != i && vCnts[j] == 1)
                        {
                            vBorder[i] = true;
                            vBorder[vIds[j]] = true;
                        }
                    }

                    void AccumNeighbor(int id)
                    {
                        int idx = vIds.IndexOf(id);
                        if (idx < 0) { vIds.Add(id); vCnts.Add(1); }
                        else vCnts[idx]++;
                    }
                }
            }

            for (int t = 0; t < tris.Length; t++)
            {
                ref var tr = ref tris[t];
                if (tr.Deleted) continue;
                tr.Err0 = EdgeError(tr.V0, tr.V1, out _);
                tr.Err1 = EdgeError(tr.V1, tr.V2, out _);
                tr.Err2 = EdgeError(tr.V2, tr.V0, out _);
                tr.ErrMin = Math.Min(tr.Err0, Math.Min(tr.Err1, tr.Err2));
            }
        }

        double EdgeError(int i1, int i2, out Vector3 best)
        {
            SymMat q = vQuad[i1] + vQuad[i2];
            bool border = vBorder[i1] && vBorder[i2];
            if (!border && q.TrySolveOptimal(out best))
            {
                // Reject wild extrapolations far from the edge segment
                float edgeLenSq = (vPos[i1] - vPos[i2]).LengthSquared();
                Vector3 mid = (vPos[i1] + vPos[i2]) * 0.5f;
                if ((best - mid).LengthSquared() <= edgeLenSq * 1.5f)
                    return Math.Max(0.0, q.Evaluate(best));
            }
            Vector3 p1 = vPos[i1], p2 = vPos[i2], p3 = (p1 + p2) * 0.5f;
            double e1 = q.Evaluate(p1), e2 = q.Evaluate(p2), e3 = q.Evaluate(p3);
            if (e1 <= e2 && e1 <= e3) { best = p1; return Math.Max(0.0, e1); }
            if (e2 <= e1 && e2 <= e3) { best = p2; return Math.Max(0.0, e2); }
            best = p3;
            return Math.Max(0.0, e3);
        }

        bool FlipsNormal(Vector3 p, int i0, int i1, ref bool anyDeleted)
        {
            for (int k = 0; k < vRefCount[i0]; k++)
            {
                ref var tr = ref tris[refs[vStart[i0] + k].Tid];
                if (tr.Deleted) continue;
                int s = refs[vStart[i0] + k].Tvertex;
                int id1 = s == 0 ? tr.V1 : (s == 1 ? tr.V2 : tr.V0);
                int id2 = s == 0 ? tr.V2 : (s == 1 ? tr.V0 : tr.V1);
                if (id1 == i1 || id2 == i1)
                {
                    anyDeleted = true;
                    continue;
                }
                Vector3 d1 = Vector3.Normalize(vPos[id1] - p);
                Vector3 d2 = Vector3.Normalize(vPos[id2] - p);
                if (MathF.Abs(Vector3.Dot(d1, d2)) > 0.9995f) return true;
                Vector3 n = Vector3.Normalize(Vector3.Cross(d1, d2));
                if (Vector3.Dot(n, tr.Normal) < 0.2f) return true;
            }
            return false;
        }

        int deletedTris = 0;
        var delFlags0 = new List<bool>(64);
        var delFlags1 = new List<bool>(64);

        for (int iter = 0; iter < 110; iter++)
        {
            if (tCount - deletedTris <= targetTriCount) break;
            if (iter % 5 == 0)
                RebuildRefs(iter);

            for (int t = 0; t < tris.Length; t++) tris[t].Dirty = false;

            double threshold = 1e-9 * Math.Pow(iter + 3, 4.4);

            for (int t = 0; t < tris.Length; t++)
            {
                ref var tr = ref tris[t];
                if (tr.Deleted || tr.Dirty || tr.ErrMin > threshold) continue;
                if (tCount - deletedTris <= targetTriCount) break;

                for (int e = 0; e < 3; e++)
                {
                    double err = e == 0 ? tr.Err0 : (e == 1 ? tr.Err1 : tr.Err2);
                    if (err > threshold) continue;

                    int i0 = e == 0 ? tr.V0 : (e == 1 ? tr.V1 : tr.V2);
                    int i1 = e == 0 ? tr.V1 : (e == 1 ? tr.V2 : tr.V0);
                    if (vBorder[i0] != vBorder[i1]) continue;

                    EdgeError(i0, i1, out Vector3 pNew);

                    bool dummy = false;
                    if (FlipsNormal(pNew, i0, i1, ref dummy)) continue;
                    if (FlipsNormal(pNew, i1, i0, ref dummy)) continue;

                    vPos[i0] = pNew;
                    vQuad[i0] = vQuad[i0] + vQuad[i1];

                    var mergedRefs = new List<(int Tid, int Tvertex)>(vRefCount[i0] + vRefCount[i1]);

                    void UpdateVertexRefs(int vx)
                    {
                        for (int k = 0; k < vRefCount[vx]; k++)
                        {
                            var r = refs[vStart[vx] + k];
                            ref var rt = ref tris[r.Tid];
                            if (rt.Deleted) continue;
                            if (rt.V0 == i1) rt.V0 = i0;
                            if (rt.V1 == i1) rt.V1 = i0;
                            if (rt.V2 == i1) rt.V2 = i0;

                            if (rt.V0 == rt.V1 || rt.V1 == rt.V2 || rt.V2 == rt.V0)
                            {
                                rt.Deleted = true;
                                deletedTris++;
                                continue;
                            }

                            rt.Dirty = true;
                            rt.Err0 = EdgeError(rt.V0, rt.V1, out _);
                            rt.Err1 = EdgeError(rt.V1, rt.V2, out _);
                            rt.Err2 = EdgeError(rt.V2, rt.V0, out _);
                            rt.ErrMin = Math.Min(rt.Err0, Math.Min(rt.Err1, rt.Err2));
                            mergedRefs.Add(r);
                        }
                    }

                    UpdateVertexRefs(i0);
                    UpdateVertexRefs(i1);

                    vStart[i0] = refs.Count;
                    vRefCount[i0] = mergedRefs.Count;
                    vRefCount[i1] = 0;
                    refs.AddRange(mergedRefs);
                    break;
                }
            }
        }

        // Compact surviving vertices & triangles
        var remapOut = new int[vCount];
        Array.Fill(remapOut, -1);
        var outV = new List<Vector3>(Math.Min(vCount, 65000));
        var outT = new List<int>((tCount - deletedTris) * 3);

        for (int t = 0; t < tris.Length; t++)
        {
            if (tris[t].Deleted) continue;
            int a = tris[t].V0, b = tris[t].V1, c = tris[t].V2;
            if (a == b || b == c || c == a) continue;
            if (remapOut[a] < 0) { remapOut[a] = outV.Count; outV.Add(vPos[a]); }
            if (remapOut[b] < 0) { remapOut[b] = outV.Count; outV.Add(vPos[b]); }
            if (remapOut[c] < 0) { remapOut[c] = outV.Count; outV.Add(vPos[c]); }
            outT.Add(remapOut[a]);
            outT.Add(remapOut[b]);
            outT.Add(remapOut[c]);
        }

        return (outV, outT);
    }

    private static Vector3[] ComputeSmoothNormals(List<Vector3> verts, List<int> tris)
    {
        var normals = new Vector3[verts.Count];
        for (int t = 0; t < tris.Count; t += 3)
        {
            int i0 = tris[t], i1 = tris[t + 1], i2 = tris[t + 2];
            Vector3 p0 = verts[i0], p1 = verts[i1], p2 = verts[i2];
            Vector3 fn = Vector3.Cross(p1 - p0, p2 - p0); // area-weighted!
            normals[i0] += fn;
            normals[i1] += fn;
            normals[i2] += fn;
        }
        for (int i = 0; i < normals.Length; i++)
        {
            float l = normals[i].Length();
            normals[i] = l > 1e-10f ? normals[i] / l : Vector3.UnitY;
        }
        return normals;
    }

    private static float[] ComputeConcavity(List<Vector3> verts, Vector3[] normals, List<int> tris)
    {
        var sumNbr = new Vector3[verts.Count];
        var cntNbr = new int[verts.Count];
        for (int t = 0; t < tris.Count; t += 3)
        {
            int a = tris[t], b = tris[t + 1], c = tris[t + 2];
            sumNbr[a] += verts[b] + verts[c]; cntNbr[a] += 2;
            sumNbr[b] += verts[c] + verts[a]; cntNbr[b] += 2;
            sumNbr[c] += verts[a] + verts[b]; cntNbr[c] += 2;
        }

        var curv = new float[verts.Count];
        for (int i = 0; i < verts.Count; i++)
        {
            if (cntNbr[i] == 0) { curv[i] = 0.5f; continue; }
            Vector3 avg = sumNbr[i] / cntNbr[i];
            Vector3 lap = avg - verts[i];
            float edgeScale = MathF.Max(1e-4f, lap.Length());
            // Positive dot with outward normal means neighbors sit ABOVE tangent plane -> concave crease!
            float signed = Vector3.Dot(normals[i], lap) / (edgeScale + 0.0025f);
            curv[i] = Math.Clamp(0.5f + signed * 1.4f, 0f, 1f);
        }
        return curv;
    }

    private static float[] ComputeAmbientOcclusion(List<Vector3> verts, Vector3[] normals, Bvh bvh)
    {
        const int Rays = 40;
        const float MaxDist = 0.42f;

        // Precompute cosine-weighted Fibonacci hemisphere directions around +Z
        var localDirs = new Vector3[Rays];
        float golden = MathF.PI * (3f - MathF.Sqrt(5f));
        for (int i = 0; i < Rays; i++)
        {
            float u = (i + 0.5f) / Rays;
            float r = MathF.Sqrt(u);
            float z = MathF.Sqrt(MathF.Max(0f, 1f - u));
            float phi = i * golden;
            localDirs[i] = new Vector3(r * MathF.Cos(phi), r * MathF.Sin(phi), z);
        }

        var ao = new float[verts.Count];
        Parallel.For(0, verts.Count, i =>
        {
            Vector3 n = normals[i];
            Vector3 origin = verts[i] + n * 0.0022f;

            Vector3 helper = MathF.Abs(n.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            Vector3 tangent = Vector3.Normalize(Vector3.Cross(helper, n));
            Vector3 bitangent = Vector3.Cross(n, tangent);

            float unoccluded = 0f;
            for (int r = 0; r < Rays; r++)
            {
                Vector3 ld = localDirs[r];
                Vector3 dir = ld.X * tangent + ld.Y * bitangent + ld.Z * n;

                // Ground plane at y = 0 also occludes downward rays
                float tMax = MaxDist;
                bool hitGround = false;
                if (dir.Y < -1e-4f)
                {
                    float tg = -origin.Y / dir.Y;
                    if (tg > 0f && tg < tMax)
                    {
                        tMax = tg;
                        hitGround = true;
                    }
                }

                if (bvh.AnyHit(origin, dir, tMax, out float hitT))
                {
                    unoccluded += Math.Clamp(hitT / MaxDist, 0f, 1f) * 0.25f;
                }
                else if (hitGround)
                {
                    unoccluded += Math.Clamp(tMax / MaxDist, 0f, 1f) * 0.35f;
                }
                else
                {
                    unoccluded += 1f;
                }
            }
            ao[i] = Math.Clamp(unoccluded / Rays, 0.08f, 1f);
        });

        return ao;
    }

    private static Half[] ComputeLocalSdf(Bvh bvh, Vector3 bmin, Vector3 bmax, int R, out Vector3 smin, out Vector3 smax)
    {
        Vector3 pad = new(0.10f, 0.10f, 0.10f);
        Vector3 lsmin = bmin - pad;
        Vector3 lsmax = bmax + pad;
        smin = lsmin;
        smax = lsmax;
        var sdf = new Half[R * R * R];

        // Five skewed non-axis-aligned stab rays for rock-solid majority-vote inside/outside classification
        Vector3[] stabDirs =
        {
            Vector3.Normalize(new Vector3( 1.000f,  0.137f,  0.219f)),
            Vector3.Normalize(new Vector3(-0.173f,  1.000f,  0.191f)),
            Vector3.Normalize(new Vector3( 0.241f, -0.163f,  1.000f)),
            Vector3.Normalize(new Vector3(-0.713f, -0.517f, -0.473f)),
            Vector3.Normalize(new Vector3( 0.589f, -0.641f,  0.492f)),
        };

        Parallel.For(0, R, z =>
        {
            float fz = lsmin.Z + (z + 0.5f) / R * (lsmax.Z - lsmin.Z);
            for (int y = 0; y < R; y++)
            {
                float fy = lsmin.Y + (y + 0.5f) / R * (lsmax.Y - lsmin.Y);
                for (int x = 0; x < R; x++)
                {
                    float fx = lsmin.X + (x + 0.5f) / R * (lsmax.X - lsmin.X);
                    Vector3 p = new(fx, fy, fz);

                    // Fast AABB lower bound before inside/outside rays
                    bool inBox = p.X >= bmin.X && p.X <= bmax.X
                              && p.Y >= bmin.Y && p.Y <= bmax.Y
                              && p.Z >= bmin.Z && p.Z <= bmax.Z;

                    float dist = MathF.Sqrt(bvh.ClosestDistSq(p));
                    if (inBox)
                    {
                        int oddVotes = 0;
                        for (int d = 0; d < stabDirs.Length; d++)
                        {
                            if ((bvh.CountIntersections(p, stabDirs[d]) & 1) == 1)
                                oddVotes++;
                        }
                        if (oddVotes >= 3)
                            dist = -dist;
                    }

                    sdf[(z * R + y) * R + x] = (Half)dist;
                }
            }
        });

        return sdf;
    }

    // ---------- Fast Flat BVH for Nearest-Triangle & Ray Queries ----------

    private sealed class Bvh
    {
        public struct Tri
        {
            public Vector3 A, B, C;
        }

        public struct Node
        {
            public Vector3 Min, Max;
            public int LeftOrStart; // if Count > 0 -> start in _tris; else -> left child index (right = left + 1)
            public int Count;
        }

        private readonly Tri[] _tris;
        private readonly Node[] _nodes;

        private Bvh(Tri[] tris, Node[] nodes)
        {
            _tris = tris;
            _nodes = nodes;
        }

        public static Bvh Build(List<Vector3> verts, List<int> indices)
        {
            int n = indices.Count / 3;
            var tris = new Tri[n];
            var centroids = new Vector3[n];
            var mins = new Vector3[n];
            var maxs = new Vector3[n];
            var order = new int[n];

            for (int i = 0; i < n; i++)
            {
                Vector3 a = verts[indices[i * 3]], b = verts[indices[i * 3 + 1]], c = verts[indices[i * 3 + 2]];
                tris[i] = new Tri { A = a, B = b, C = c };
                centroids[i] = (a + b + c) / 3f;
                mins[i] = Vector3.Min(a, Vector3.Min(b, c));
                maxs[i] = Vector3.Max(a, Vector3.Max(b, c));
                order[i] = i;
            }

            var nodes = new List<Node>(n * 2);
            nodes.Add(default); // root at 0

            void Subdivide(int nodeIdx, int start, int count)
            {
                Vector3 bmin = new(float.MaxValue), bmax = new(float.MinValue);
                Vector3 cmin = new(float.MaxValue), cmax = new(float.MinValue);
                for (int i = start; i < start + count; i++)
                {
                    int id = order[i];
                    bmin = Vector3.Min(bmin, mins[id]);
                    bmax = Vector3.Max(bmax, maxs[id]);
                    cmin = Vector3.Min(cmin, centroids[id]);
                    cmax = Vector3.Max(cmax, centroids[id]);
                }

                if (count <= 6)
                {
                    nodes[nodeIdx] = new Node { Min = bmin, Max = bmax, LeftOrStart = start, Count = count };
                    return;
                }

                Vector3 span = cmax - cmin;
                int axis = span.X >= span.Y && span.X >= span.Z ? 0 : (span.Y >= span.Z ? 1 : 2);
                float split = axis == 0 ? (cmin.X + cmax.X) * 0.5f : (axis == 1 ? (cmin.Y + cmax.Y) * 0.5f : (cmin.Z + cmax.Z) * 0.5f);

                int l = start, r = start + count - 1;
                while (l <= r)
                {
                    Vector3 c = centroids[order[l]];
                    float cv = axis == 0 ? c.X : (axis == 1 ? c.Y : c.Z);
                    if (cv < split) l++;
                    else { (order[l], order[r]) = (order[r], order[l]); r--; }
                }

                int leftCount = l - start;
                if (leftCount == 0 || leftCount == count)
                    leftCount = count / 2;

                int leftIdx = nodes.Count;
                nodes.Add(default);
                nodes.Add(default);
                nodes[nodeIdx] = new Node { Min = bmin, Max = bmax, LeftOrStart = leftIdx, Count = 0 };

                Subdivide(leftIdx, start, leftCount);
                Subdivide(leftIdx + 1, start + leftCount, count - leftCount);
            }

            Subdivide(0, 0, n);

            var orderedTris = new Tri[n];
            for (int i = 0; i < n; i++)
                orderedTris[i] = tris[order[i]];

            return new Bvh(orderedTris, nodes.ToArray());
        }

        public float ClosestDistSq(Vector3 p)
        {
            Span<int> stack = stackalloc int[64];
            int sp = 0;
            stack[sp++] = 0;
            float bestSq = float.MaxValue;

            while (sp > 0)
            {
                ref readonly var node = ref _nodes[stack[--sp]];
                if (PointAabbDistSq(p, node.Min, node.Max) >= bestSq) continue;

                if (node.Count > 0)
                {
                    int end = node.LeftOrStart + node.Count;
                    for (int i = node.LeftOrStart; i < end; i++)
                    {
                        ref readonly var tr = ref _tris[i];
                        float d2 = PlatonicSolids.PointTriangleDistSq(p, tr.A, tr.B, tr.C);
                        if (d2 < bestSq) bestSq = d2;
                    }
                }
                else
                {
                    int l = node.LeftOrStart, r = l + 1;
                    float dl = PointAabbDistSq(p, _nodes[l].Min, _nodes[l].Max);
                    float dr = PointAabbDistSq(p, _nodes[r].Min, _nodes[r].Max);
                    if (dl < dr)
                    {
                        if (dr < bestSq) stack[sp++] = r;
                        if (dl < bestSq) stack[sp++] = l;
                    }
                    else
                    {
                        if (dl < bestSq) stack[sp++] = l;
                        if (dr < bestSq) stack[sp++] = r;
                    }
                }
            }
            return bestSq;
        }

        public bool AnyHit(Vector3 orig, Vector3 dir, float tMax, out float firstT)
        {
            Vector3 invDir = new(1f / dir.X, 1f / dir.Y, 1f / dir.Z);
            Span<int> stack = stackalloc int[64];
            int sp = 0;
            stack[sp++] = 0;
            firstT = tMax;
            bool hit = false;

            while (sp > 0)
            {
                ref readonly var node = ref _nodes[stack[--sp]];
                if (!RayAabb(orig, invDir, node.Min, node.Max, firstT)) continue;

                if (node.Count > 0)
                {
                    int end = node.LeftOrStart + node.Count;
                    for (int i = node.LeftOrStart; i < end; i++)
                    {
                        ref readonly var tr = ref _tris[i];
                        if (RayTri(orig, dir, tr.A, tr.B, tr.C, out float t) && t > 1e-4f && t < firstT)
                        {
                            firstT = t;
                            hit = true;
                            return true; // shadow/AO ray: any hit within tMax suffices, and nearby hits visit first!
                        }
                    }
                }
                else
                {
                    stack[sp++] = node.LeftOrStart + 1;
                    stack[sp++] = node.LeftOrStart;
                }
            }
            return hit;
        }

        public int CountIntersections(Vector3 orig, Vector3 dir)
        {
            Vector3 invDir = new(1f / dir.X, 1f / dir.Y, 1f / dir.Z);
            Span<int> stack = stackalloc int[64];
            int sp = 0;
            stack[sp++] = 0;
            int hits = 0;

            while (sp > 0)
            {
                ref readonly var node = ref _nodes[stack[--sp]];
                if (!RayAabb(orig, invDir, node.Min, node.Max, 100f)) continue;

                if (node.Count > 0)
                {
                    int end = node.LeftOrStart + node.Count;
                    for (int i = node.LeftOrStart; i < end; i++)
                    {
                        ref readonly var tr = ref _tris[i];
                        if (RayTri(orig, dir, tr.A, tr.B, tr.C, out float t) && t > 0f)
                            hits++;
                    }
                }
                else
                {
                    stack[sp++] = node.LeftOrStart + 1;
                    stack[sp++] = node.LeftOrStart;
                }
            }
            return hits;
        }

        private static float PointAabbDistSq(Vector3 p, Vector3 mn, Vector3 mx)
        {
            float dx = MathF.Max(0f, MathF.Max(mn.X - p.X, p.X - mx.X));
            float dy = MathF.Max(0f, MathF.Max(mn.Y - p.Y, p.Y - mx.Y));
            float dz = MathF.Max(0f, MathF.Max(mn.Z - p.Z, p.Z - mx.Z));
            return dx * dx + dy * dy + dz * dz;
        }

        private static bool RayAabb(Vector3 orig, Vector3 invD, Vector3 mn, Vector3 mx, float tMax)
        {
            float tx1 = (mn.X - orig.X) * invD.X, tx2 = (mx.X - orig.X) * invD.X;
            float tmin = MathF.Min(tx1, tx2), tmax = MathF.Max(tx1, tx2);

            float ty1 = (mn.Y - orig.Y) * invD.Y, ty2 = (mx.Y - orig.Y) * invD.Y;
            tmin = MathF.Max(tmin, MathF.Min(ty1, ty2));
            tmax = MathF.Min(tmax, MathF.Max(ty1, ty2));

            float tz1 = (mn.Z - orig.Z) * invD.Z, tz2 = (mx.Z - orig.Z) * invD.Z;
            tmin = MathF.Max(tmin, MathF.Min(tz1, tz2));
            tmax = MathF.Min(tmax, MathF.Max(tz1, tz2));

            return tmax >= MathF.Max(0f, tmin) && tmin < tMax;
        }

        private static bool RayTri(Vector3 orig, Vector3 dir, Vector3 a, Vector3 b, Vector3 c, out float t)
        {
            t = 0f;
            Vector3 e1 = b - a, e2 = c - a;
            Vector3 h = Vector3.Cross(dir, e2);
            float det = Vector3.Dot(e1, h);
            if (MathF.Abs(det) < 1e-9f) return false;
            float inv = 1f / det;
            Vector3 s = orig - a;
            float u = inv * Vector3.Dot(s, h);
            if (u < 0f || u > 1f) return false;
            Vector3 q = Vector3.Cross(s, e1);
            float v = inv * Vector3.Dot(dir, q);
            if (v < 0f || u + v > 1f) return false;
            t = inv * Vector3.Dot(e2, q);
            return t > 0f;
        }
    }
}
