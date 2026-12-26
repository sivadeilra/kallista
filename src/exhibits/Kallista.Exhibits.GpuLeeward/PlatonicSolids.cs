using System.Numerics;

namespace Kallista.Exhibits.GpuLeeward;

/// <summary>
/// Exact procedural generators for the five Platonic solids, each rotated to rest
/// flat on one face at y = 0, scaled to unit height [0, 1], with flat facet normals,
/// subdivided faces (for per-vertex surface dust), ground-contact AO, and an exact
/// 64^3 convex-polyhedron signed distance field.
/// </summary>
internal static class PlatonicSolids
{
    public static IReadOnlyList<MeshAsset> CreateAll() => new[]
    {
        Build("Tetrahedron", MakeTetrahedron(), subdiv: 10),
        Build("Cube", MakeCube(), subdiv: 10),
        Build("Octahedron", MakeOctahedron(), subdiv: 9),
        Build("Dodecahedron", MakeDodecahedron(), subdiv: 6),
        Build("Icosahedron", MakeIcosahedron(), subdiv: 7),
    };

    private static List<Vector3[]> MakeTetrahedron()
    {
        Vector3[] v =
        {
            new( 1,  1,  1),
            new( 1, -1, -1),
            new(-1,  1, -1),
            new(-1, -1,  1),
        };
        int[][] f =
        {
            new[] { 0, 1, 2 },
            new[] { 0, 3, 1 },
            new[] { 0, 2, 3 },
            new[] { 1, 3, 2 },
        };
        return OrientOutward(v, f);
    }

    private static List<Vector3[]> MakeCube()
    {
        Vector3[] v =
        {
            new(-1, -1, -1), new( 1, -1, -1), new( 1,  1, -1), new(-1,  1, -1),
            new(-1, -1,  1), new( 1, -1,  1), new( 1,  1,  1), new(-1,  1,  1),
        };
        int[][] f =
        {
            new[] { 0, 1, 2, 3 },
            new[] { 4, 7, 6, 5 },
            new[] { 0, 4, 5, 1 },
            new[] { 3, 2, 6, 7 },
            new[] { 0, 3, 7, 4 },
            new[] { 1, 5, 6, 2 },
        };
        return OrientOutward(v, f);
    }

    private static List<Vector3[]> MakeOctahedron()
    {
        Vector3[] v =
        {
            new( 1, 0, 0), new(-1, 0, 0),
            new( 0, 1, 0), new( 0,-1, 0),
            new( 0, 0, 1), new( 0, 0,-1),
        };
        int[][] f =
        {
            new[] { 0, 2, 4 }, new[] { 4, 2, 1 }, new[] { 1, 2, 5 }, new[] { 5, 2, 0 },
            new[] { 4, 3, 0 }, new[] { 1, 3, 4 }, new[] { 5, 3, 1 }, new[] { 0, 3, 5 },
        };
        return OrientOutward(v, f);
    }

    private static List<Vector3[]> MakeIcosahedron()
    {
        float t = (1f + MathF.Sqrt(5f)) * 0.5f;
        Vector3[] v =
        {
            new(-1,  t,  0), new( 1,  t,  0), new(-1, -t,  0), new( 1, -t,  0),
            new( 0, -1,  t), new( 0,  1,  t), new( 0, -1, -t), new( 0,  1, -t),
            new( t,  0, -1), new( t,  0,  1), new(-t,  0, -1), new(-t,  0,  1),
        };
        int[][] f =
        {
            new[] { 0, 11, 5 }, new[] { 0, 5, 1 }, new[] { 0, 1, 7 }, new[] { 0, 7, 10 }, new[] { 0, 10, 11 },
            new[] { 1, 5, 9 }, new[] { 5, 11, 4 }, new[] { 11, 10, 2 }, new[] { 10, 7, 6 }, new[] { 7, 1, 8 },
            new[] { 3, 9, 4 }, new[] { 3, 4, 2 }, new[] { 3, 2, 6 }, new[] { 3, 6, 8 }, new[] { 3, 8, 9 },
            new[] { 4, 9, 5 }, new[] { 2, 4, 11 }, new[] { 6, 2, 10 }, new[] { 8, 6, 7 }, new[] { 9, 8, 1 },
        };
        return OrientOutward(v, f);
    }

    private static List<Vector3[]> MakeDodecahedron()
    {
        // Dual of the icosahedron: face centroids of icosahedron form the 20 vertices,
        // grouped around the 12 icosahedron vertices into regular pentagons.
        var icoFaces = MakeIcosahedron();
        float t = (1f + MathF.Sqrt(5f)) * 0.5f;
        Vector3[] icoVerts =
        {
            new(-1,  t,  0), new( 1,  t,  0), new(-1, -t,  0), new( 1, -t,  0),
            new( 0, -1,  t), new( 0,  1,  t), new( 0, -1, -t), new( 0,  1, -t),
            new( t,  0, -1), new( t,  0,  1), new(-t,  0, -1), new(-t,  0,  1),
        };
        var centroids = icoFaces.Select(f => Vector3.Normalize((f[0] + f[1] + f[2]) / 3f)).ToArray();

        var pentagons = new List<Vector3[]>(12);
        foreach (var iv in icoVerts)
        {
            Vector3 axis = Vector3.Normalize(iv);
            // The 5 closest face centroids belong to this pentagon
            var five = centroids
                .OrderByDescending(c => Vector3.Dot(c, axis))
                .Take(5)
                .ToArray();
            Vector3 center = (five[0] + five[1] + five[2] + five[3] + five[4]) / 5f;
            Vector3 u = Vector3.Normalize(five[0] - center);
            Vector3 w = Vector3.Normalize(Vector3.Cross(axis, u));
            var ordered = five
                .OrderBy(p => MathF.Atan2(Vector3.Dot(p - center, w), Vector3.Dot(p - center, u)))
                .ToArray();
            pentagons.Add(ordered);
        }
        return pentagons;
    }

    private static List<Vector3[]> OrientOutward(Vector3[] verts, int[][] faces)
    {
        var list = new List<Vector3[]>(faces.Length);
        foreach (var idx in faces)
        {
            var poly = idx.Select(i => verts[i]).ToArray();
            Vector3 center = Vector3.Zero;
            foreach (var p in poly) center += p;
            center /= poly.Length;
            Vector3 n = Vector3.Cross(poly[1] - poly[0], poly[2] - poly[0]);
            if (Vector3.Dot(n, center) < 0f)
                Array.Reverse(poly);
            list.Add(poly);
        }
        return list;
    }

    private static MeshAsset Build(string name, List<Vector3[]> rawPolys, int subdiv)
    {
        // Rotate so poly[0]'s outward normal points straight down (0, -1, 0), resting flat on a face.
        Vector3 n0 = Vector3.Normalize(Vector3.Cross(rawPolys[0][1] - rawPolys[0][0], rawPolys[0][2] - rawPolys[0][0]));
        Quaternion rot = RotationFromTo(n0, -Vector3.UnitY);

        var polys = rawPolys.Select(p => p.Select(v => Vector3.Transform(v, rot)).ToArray()).ToList();

        Vector3 bmin = new(float.MaxValue), bmax = new(float.MinValue);
        foreach (var poly in polys)
            foreach (var v in poly)
            {
                bmin = Vector3.Min(bmin, v);
                bmax = Vector3.Max(bmax, v);
            }

        float height = MathF.Max(1e-5f, bmax.Y - bmin.Y);
        Vector3 centerXZ = new((bmin.X + bmax.X) * 0.5f, bmin.Y, (bmin.Z + bmax.Z) * 0.5f);

        for (int i = 0; i < polys.Count; i++)
            for (int j = 0; j < polys[i].Length; j++)
                polys[i][j] = (polys[i][j] - centerXZ) / height;

        // Recompute normalized bounds & half-space planes (n · x <= d)
        bmin = new(float.MaxValue);
        bmax = new(float.MinValue);
        var planes = new (Vector3 N, float D)[polys.Count];
        for (int i = 0; i < polys.Count; i++)
        {
            var poly = polys[i];
            foreach (var v in poly)
            {
                bmin = Vector3.Min(bmin, v);
                bmax = Vector3.Max(bmax, v);
            }
            Vector3 fn = Vector3.Normalize(Vector3.Cross(poly[1] - poly[0], poly[2] - poly[0]));
            planes[i] = (fn, Vector3.Dot(fn, poly[0]));
        }

        // Triangulate & subdivide each polygon with crisp flat normals
        var vertices = new List<GpuMeshVertex>();
        var indices = new List<uint>();

        foreach (var poly in polys)
        {
            Vector3 fn = Vector3.Normalize(Vector3.Cross(poly[1] - poly[0], poly[2] - poly[0]));
            Vector3 fc = Vector3.Zero;
            foreach (var p in poly) fc += p;
            fc /= poly.Length;

            if (poly.Length == 3)
            {
                AddSubdividedTri(vertices, indices, poly[0], poly[1], poly[2], fn, subdiv);
            }
            else if (poly.Length == 4)
            {
                AddSubdividedQuad(vertices, indices, poly[0], poly[1], poly[2], poly[3], fn, subdiv);
            }
            else
            {
                for (int k = 0; k < poly.Length; k++)
                    AddSubdividedTri(vertices, indices, fc, poly[k], poly[(k + 1) % poly.Length], fn, Math.Max(3, subdiv / 2));
            }
        }

        // Exact convex-hull 3D SDF on 64^3 padded box
        int R = MeshAsset.DefaultSdfRes;
        Vector3 pad = new(0.10f, 0.10f, 0.10f);
        Vector3 smin = bmin - pad;
        Vector3 smax = bmax + pad;
        var sdf = new Half[R * R * R];

        // Also cache triangles for exact outside Euclidean distance
        var tris = new (Vector3 A, Vector3 B, Vector3 C)[indices.Count / 3];
        for (int t = 0; t < tris.Length; t++)
        {
            tris[t] = (
                vertices[(int)indices[t * 3 + 0]].Position,
                vertices[(int)indices[t * 3 + 1]].Position,
                vertices[(int)indices[t * 3 + 2]].Position);
        }

        Parallel.For(0, R, z =>
        {
            float fz = smin.Z + (z + 0.5f) / R * (smax.Z - smin.Z);
            for (int y = 0; y < R; y++)
            {
                float fy = smin.Y + (y + 0.5f) / R * (smax.Y - smin.Y);
                for (int x = 0; x < R; x++)
                {
                    float fx = smin.X + (x + 0.5f) / R * (smax.X - smin.X);
                    Vector3 p = new(fx, fy, fz);

                    float maxPlane = float.MinValue;
                    for (int pi = 0; pi < planes.Length; pi++)
                    {
                        float sd = Vector3.Dot(planes[pi].N, p) - planes[pi].D;
                        if (sd > maxPlane) maxPlane = sd;
                    }

                    float dist;
                    if (maxPlane <= 0f)
                    {
                        dist = maxPlane; // Exact inside signed distance for any convex polyhedron!
                    }
                    else
                    {
                        float minSq = float.MaxValue;
                        for (int ti = 0; ti < tris.Length; ti++)
                        {
                            float sq = PointTriangleDistSq(p, tris[ti].A, tris[ti].B, tris[ti].C);
                            if (sq < minSq) minSq = sq;
                        }
                        dist = MathF.Sqrt(minSq);
                    }

                    sdf[(z * R + y) * R + x] = (Half)dist;
                }
            }
        });

        return new MeshAsset
        {
            Name = name,
            Category = "Platonic",
            BoundsMin = bmin,
            BoundsMax = bmax,
            SdfMin = smin,
            SdfMax = smax,
            SdfRes = R,
            Vertices = vertices.ToArray(),
            Indices = indices.ToArray(),
            Sdf = sdf,
        };
    }

    private static void AddSubdividedTri(
        List<GpuMeshVertex> verts, List<uint> indices,
        Vector3 a, Vector3 b, Vector3 c, Vector3 n, int nSub)
    {
        uint baseIdx = (uint)verts.Count;
        // Row r has (nSub - r + 1) vertices
        int[] rowStart = new int[nSub + 1];
        int cursor = 0;
        for (int r = 0; r <= nSub; r++)
        {
            rowStart[r] = cursor;
            int cols = nSub - r;
            for (int col = 0; col <= cols; col++)
            {
                float u = (float)col / nSub;
                float v = (float)r / nSub;
                float w = 1f - u - v;
                Vector3 p = w * a + u * b + v * c;
                verts.Add(MakeVert(p, n));
                cursor++;
            }
        }

        for (int r = 0; r < nSub; r++)
        {
            int cols = nSub - r;
            for (int col = 0; col < cols; col++)
            {
                uint i0 = baseIdx + (uint)(rowStart[r] + col);
                uint i1 = baseIdx + (uint)(rowStart[r] + col + 1);
                uint i2 = baseIdx + (uint)(rowStart[r + 1] + col);
                indices.Add(i0); indices.Add(i1); indices.Add(i2);

                if (col + 1 < cols)
                {
                    uint i3 = baseIdx + (uint)(rowStart[r + 1] + col + 1);
                    indices.Add(i1); indices.Add(i3); indices.Add(i2);
                }
            }
        }
    }

    private static void AddSubdividedQuad(
        List<GpuMeshVertex> verts, List<uint> indices,
        Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n, int nSub)
    {
        uint baseIdx = (uint)verts.Count;
        int stride = nSub + 1;
        for (int r = 0; r <= nSub; r++)
        {
            float v = (float)r / nSub;
            Vector3 left = Vector3.Lerp(a, d, v);
            Vector3 right = Vector3.Lerp(b, c, v);
            for (int col = 0; col <= nSub; col++)
            {
                float u = (float)col / nSub;
                verts.Add(MakeVert(Vector3.Lerp(left, right, u), n));
            }
        }

        for (int r = 0; r < nSub; r++)
        {
            for (int col = 0; col < nSub; col++)
            {
                uint i0 = baseIdx + (uint)(r * stride + col);
                uint i1 = baseIdx + (uint)(r * stride + col + 1);
                uint i2 = baseIdx + (uint)((r + 1) * stride + col + 1);
                uint i3 = baseIdx + (uint)((r + 1) * stride + col);
                indices.Add(i0); indices.Add(i1); indices.Add(i2);
                indices.Add(i0); indices.Add(i2); indices.Add(i3);
            }
        }
    }

    private static GpuMeshVertex MakeVert(Vector3 p, Vector3 n)
    {
        // Analytical ground-plane ambient occlusion for a flat facet above y = 0:
        // AO_ground = 1 - 0.5 * max(0, -n.y) * exp(-p.y * 6) - gentle horizon darkening near base
        float groundOcc = (0.5f * (1f - n.Y)) * MathF.Exp(-MathF.Max(0f, p.Y) * 5.5f);
        float ao = Math.Clamp(1f - 0.45f * groundOcc, 0.35f, 1f);
        return new GpuMeshVertex { Position = p, Normal = n, Ao = ao, Curvature = 0f };
    }

    private static Quaternion RotationFromTo(Vector3 from, Vector3 to)
    {
        from = Vector3.Normalize(from);
        to = Vector3.Normalize(to);
        float dot = Vector3.Dot(from, to);
        if (dot > 0.99999f) return Quaternion.Identity;
        if (dot < -0.99999f)
        {
            Vector3 ortho = MathF.Abs(from.X) < 0.9f ? Vector3.UnitX : Vector3.UnitZ;
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(from, ortho)), MathF.PI);
        }
        Vector3 axis = Vector3.Cross(from, to);
        var q = new Quaternion(axis.X, axis.Y, axis.Z, 1f + dot);
        return Quaternion.Normalize(q);
    }

    internal static float PointTriangleDistSq(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 ab = b - a, ac = c - a, ap = p - a;
        float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0f && d2 <= 0f) return ap.LengthSquared();

        Vector3 bp = p - b;
        float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0f && d4 <= d3) return bp.LengthSquared();

        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f)
        {
            float v = d1 / (d1 - d3);
            return (p - (a + v * ab)).LengthSquared();
        }

        Vector3 cp = p - c;
        float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0f && d5 <= d6) return cp.LengthSquared();

        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f)
        {
            float w = d2 / (d2 - d6);
            return (p - (a + w * ac)).LengthSquared();
        }

        float va = d3 * d6 - d5 * d4;
        if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
        {
            float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
            return (p - (b + w * (c - b))).LengthSquared();
        }

        float denom = 1f / (va + vb + vc);
        float vn = vb * denom;
        float wn = vc * denom;
        return (p - (a + ab * vn + ac * wn)).LengthSquared();
    }
}
