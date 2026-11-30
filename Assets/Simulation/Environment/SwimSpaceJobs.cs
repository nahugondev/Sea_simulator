using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace SeaSim.Environment
{
    /// <summary>
    /// Signed distance to the nearest solid surface (rock, sand, objects, corals), on a regular grid: positive in the
    /// water, negative inside. Built by <see cref="SwimSpace"/>; read by the fish jobs.
    /// </summary>
    public struct DistanceField
    {
        [ReadOnly] public NativeArray<float> distances; // x fastest, then y, then z
        public float3 origin;                           // centre of cell (0, 0, 0)
        public float cellSize, invCellSize;
        public int3 dims;

        public bool IsCreated => distances.IsCreated;

        /// <summary>
        /// Distance at <paramref name="p"/> (trilinear), and its gradient: the direction away from the nearest surface
        /// (not normalised). Outside the grid, the distance drops with the distance to it and the gradient points back in.
        /// </summary>
        public float Sample(float3 p, out float3 gradient)
        {
            float3 g = (p - origin) * invCellSize;
            float3 gc = math.clamp(g, 0f, (float3)(dims - 1) - 1e-3f);
            int3 c = (int3)math.floor(gc);
            float3 f = gc - c;
            int sy = dims.x, sz = dims.x * dims.y;
            int i = c.x + c.y * sy + c.z * sz;
            float d000 = distances[i], d100 = distances[i + 1];
            float d010 = distances[i + sy], d110 = distances[i + 1 + sy];
            float d001 = distances[i + sz], d101 = distances[i + 1 + sz];
            float d011 = distances[i + sy + sz], d111 = distances[i + 1 + sy + sz];

            float d00 = math.lerp(d000, d100, f.x), d10 = math.lerp(d010, d110, f.x);
            float d01 = math.lerp(d001, d101, f.x), d11 = math.lerp(d011, d111, f.x);
            float d = math.lerp(math.lerp(d00, d10, f.y), math.lerp(d01, d11, f.y), f.z);
            gradient = new float3(
                math.lerp(math.lerp(d100 - d000, d110 - d010, f.y), math.lerp(d101 - d001, d111 - d011, f.y), f.z),
                math.lerp(math.lerp(d010 - d000, d110 - d100, f.x), math.lerp(d011 - d001, d111 - d101, f.x), f.z),
                math.lerp(math.lerp(d001 - d000, d101 - d100, f.x), math.lerp(d011 - d010, d111 - d110, f.x), f.y));

            float3 back = gc - g;
            float outside = math.length(back);
            if (outside > 1e-4f)
            {
                gradient = back / outside;
                d -= outside * cellSize;
            }
            return d;
        }
    }

    static class SwimSpaceMath
    {
        /// <summary>Marks a cell whose distance is not known yet.</summary>
        public const float Unknown = float.MaxValue;

        public static int3 Coords(int i, int3 dims) => new int3(i % dims.x, (i / dims.x) % dims.y, i / (dims.x * dims.y));
        public static int Index(int3 c, int3 dims) => c.x + dims.x * (c.y + dims.y * c.z);

        /// <summary>Closest point to <paramref name="p"/> on triangle abc (Ericson, Real-Time Collision Detection 5.1.5).</summary>
        public static float3 ClosestPointOnTriangle(float3 p, float3 a, float3 b, float3 c)
        {
            float3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = math.dot(ab, ap), d2 = math.dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) return a;
            float3 bp = p - b;
            float d3 = math.dot(ab, bp), d4 = math.dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) return b;
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f) return a + ab * (d1 / (d1 - d3));
            float3 cp = p - c;
            float d5 = math.dot(ab, cp), d6 = math.dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) return c;
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f) return a + ac * (d2 / (d2 - d6));
            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f) return b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));
            float denom = 1f / (va + vb + vc);
            return a + ab * (vb * denom) + ac * (vc * denom);
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    struct TransformPointsJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<Vector3> source;
        public float4x4 matrix;
        [WriteOnly] public NativeArray<float3> destination;

        public void Execute(int i) => destination[i] = math.transform(matrix, source[i]);
    }

    [BurstCompile(CompileSynchronously = true)]
    struct OffsetJob : IJobParallelFor
    {
        public NativeArray<int> values;
        public int offset;

        public void Execute(int i) => values[i] += offset;
    }

    /// <summary>Horizontal extent of the rock that encloses the water (below the grid's top), and the lowest sand.</summary>
    [BurstCompile(CompileSynchronously = true)]
    struct RockExtentsJob : IJob
    {
        [ReadOnly] public NativeArray<float3> vertices;
        [ReadOnly] public NativeArray<int> indices;
        public int rockIndexCount, enclaveIndexCount;
        public float top;
        public float3 swimMin, swimMax;
        public NativeArray<float3> extents; // [0] = min, [1] = max

        public void Execute()
        {
            float3 low = swimMin, high = swimMax;
            for (int k = 0; k < enclaveIndexCount; k++)
            {
                float3 v = vertices[indices[k]];
                low.y = math.min(low.y, v.y);
                if (k >= rockIndexCount || v.y > top) continue;
                low.xz = math.min(low.xz, v.xz);
                high.xz = math.max(high.xz, v.xz);
            }
            extents[0] = low;
            extents[1] = high;
        }
    }

    /// <summary>The cells each triangle's bounding box touches (empty when it misses the grid).</summary>
    [BurstCompile(CompileSynchronously = true)]
    struct TriangleCellsJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<float3> vertices;
        [ReadOnly] public NativeArray<int> indices;
        public float3 origin;
        public float invCellSize;
        public int3 dims;
        [WriteOnly] public NativeArray<int3x2> ranges;

        public void Execute(int t)
        {
            float3 a = vertices[indices[3 * t]], b = vertices[indices[3 * t + 1]], c = vertices[indices[3 * t + 2]];
            int3 lo = (int3)math.floor((math.min(a, math.min(b, c)) - origin) * invCellSize + 0.5f);
            int3 hi = (int3)math.floor((math.max(a, math.max(b, c)) - origin) * invCellSize + 0.5f);
            if (math.any(hi < 0) || math.any(lo > dims - 1)) { ranges[t] = new int3x2(1, 0); return; }
            ranges[t] = new int3x2(math.clamp(lo, 0, dims - 1), math.clamp(hi, 0, dims - 1));
        }
    }

    /// <summary>Lists the triangles of each cell: a counting sort, cell by cell.</summary>
    [BurstCompile(CompileSynchronously = true)]
    struct BinTrianglesJob : IJob
    {
        [ReadOnly] public NativeArray<int3x2> ranges;
        public int3 dims;
        public NativeArray<int> cellStart; // cellCount + 1
        public NativeList<int> entries;

        public void Execute()
        {
            int cellCount = cellStart.Length - 1;
            for (int t = 0; t < ranges.Length; t++)
            {
                var r = ranges[t];
                for (int z = r.c0.z; z <= r.c1.z; z++)
                for (int y = r.c0.y; y <= r.c1.y; y++)
                for (int x = r.c0.x; x <= r.c1.x; x++)
                    cellStart[SwimSpaceMath.Index(new int3(x, y, z), dims) + 1]++;
            }
            for (int c = 0; c < cellCount; c++) cellStart[c + 1] += cellStart[c];
            entries.ResizeUninitialized(cellStart[cellCount]);
            // Fill, using cellStart[c] as the cursor of cell c (it ends at the start of cell c + 1)...
            for (int t = 0; t < ranges.Length; t++)
            {
                var r = ranges[t];
                for (int z = r.c0.z; z <= r.c1.z; z++)
                for (int y = r.c0.y; y <= r.c1.y; y++)
                for (int x = r.c0.x; x <= r.c1.x; x++)
                {
                    int c = SwimSpaceMath.Index(new int3(x, y, z), dims);
                    entries[cellStart[c]++] = t;
                }
            }
            // ...then shift back to the starts.
            for (int c = cellCount; c > 0; c--) cellStart[c] = cellStart[c - 1];
            cellStart[0] = 0;
        }
    }

    /// <summary>
    /// Exact signed distance for the cells close to a surface (within one cell), from the triangles listed around
    /// them; the sign comes from the nearest triangle's normal, which points into the water. Other cells are left
    /// <see cref="SwimSpaceMath.Unknown"/> for <see cref="SpreadDistanceJob"/>.
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    struct SurfaceDistanceJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<float3> vertices;
        [ReadOnly] public NativeArray<int> indices;
        [ReadOnly] public NativeArray<int> cellStart;
        [ReadOnly] public NativeArray<int> entries;
        public float3 origin;
        public float cellSize;
        public int3 dims;
        [WriteOnly] public NativeArray<float> distances;

        public void Execute(int i)
        {
            int3 c = SwimSpaceMath.Coords(i, dims);
            float3 p = origin + (float3)c * cellSize;
            float bestSq = cellSize * cellSize; // farther than a cell: possibly not the nearest triangle, left to the spreading
            float bestSign = 0f, bestFacing = -1f;
            int3 lo = math.max(c - 1, 0), hi = math.min(c + 1, dims - 1);
            for (int z = lo.z; z <= hi.z; z++)
            for (int y = lo.y; y <= hi.y; y++)
            for (int x = lo.x; x <= hi.x; x++)
            {
                int n = SwimSpaceMath.Index(new int3(x, y, z), dims);
                for (int k = cellStart[n]; k < cellStart[n + 1]; k++)
                {
                    int t = entries[k];
                    float3 a = vertices[indices[3 * t]], b = vertices[indices[3 * t + 1]], cc = vertices[indices[3 * t + 2]];
                    float3 q = SwimSpaceMath.ClosestPointOnTriangle(p, a, b, cc);
                    float3 toP = p - q;
                    float dSq = math.lengthsq(toP);
                    if (dSq > bestSq * 1.0001f + 1e-8f) continue;
                    float3 normal = math.normalizesafe(math.cross(b - a, cc - a));
                    float along = math.dot(math.normalizesafe(toP, normal), normal);
                    // On a shared edge or corner, several triangles are as close: trust the one the point faces most.
                    bool tie = dSq >= bestSq * 0.9999f - 1e-8f;
                    if (tie && math.abs(along) <= bestFacing) continue;
                    bestSq = math.min(bestSq, dSq);
                    bestFacing = math.abs(along);
                    bestSign = along >= 0f ? 1f : -1f;
                }
            }
            distances[i] = bestSign == 0f ? SwimSpaceMath.Unknown : bestSign * math.sqrt(bestSq);
        }
    }

    /// <summary>
    /// Everything below the sand is solid, whatever the triangles nearby said: where the cliffs meet the sand, a cell
    /// just under the sand can be nearest to the cliff's water side, and the water would then leak under the sand.
    /// Cells right at the sand keep their exact distance.
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    struct BelowSandJob : IJobParallelFor
    {
        public NativeArray<float> distances;
        public EnclaveShape shape;
        public float4x4 worldToEnclave;
        public float3 origin;
        public float cellSize;
        public int3 dims;

        public void Execute(int i)
        {
            float3 p = math.transform(worldToEnclave, origin + (float3)SwimSpaceMath.Coords(i, dims) * cellSize);
            float depth = shape.SandHeight(p.x, p.z) - p.y;
            if (depth > 0.5f * cellSize && distances[i] > -depth) distances[i] = -depth;
        }
    }

    /// <summary>
    /// Finds the water connected to the swimming volume (a flood fill from its middle through open water, then the
    /// cells along the surfaces that touch it), then spreads the distances from the cells next to a surface to every other cell, separately in the water and in
    /// the solid (two chamfer sweeps over the 26 neighbours). Water ends up positive, everything else negative.
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    struct SpreadDistanceJob : IJob
    {
        public NativeArray<float> distances;
        public NativeArray<byte> inWater;
        public NativeArray<int> queue;
        public int3 dims;
        public float cellSize;
        public int3 seed;

        public void Execute()
        {
            int count = distances.Length;
            // The middle of the swimming volume is open water; climb out of anything near a surface there, just in case.
            int3 s = math.clamp(seed, 0, dims - 1);
            while (s.y < dims.y - 1 && distances[SwimSpaceMath.Index(s, dims)] != SwimSpaceMath.Unknown) s.y++;

            // 1. Open water: the flood only goes through cells more than a cell away from any surface. Squeezing
            //    through the cells next to a surface would let it leak through any narrow gap in the meshes (where the
            //    foot of a cliff meets the sand, for instance) into the rock behind the cliffs.
            int head = 0, tail = 0;
            int start = SwimSpaceMath.Index(s, dims);
            inWater[start] = 1;
            queue[tail++] = start;
            while (head < tail)
            {
                int i = queue[head++];
                int3 c = SwimSpaceMath.Coords(i, dims);
                for (int k = 0; k < 6; k++)
                {
                    int3 n = c;
                    n[k >> 1] += (k & 1) == 0 ? -1 : 1;
                    if (math.any(n < 0) || math.any(n >= dims)) continue;
                    int j = SwimSpaceMath.Index(n, dims);
                    if (inWater[j] != 0 || distances[j] != SwimSpaceMath.Unknown) continue;
                    inWater[j] = 1;
                    queue[tail++] = j;
                }
            }
            // 2. Then the cells next to a surface, on its water side, that touch that open water: two steps, so the
            //    water reaches the surfaces without being able to travel along a gap.
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < count; i++)
                {
                    float d = distances[i];
                    if (inWater[i] != 0 || d == SwimSpaceMath.Unknown || d < 0f) continue;
                    int3 c = SwimSpaceMath.Coords(i, dims);
                    for (int k = 0; k < 6; k++)
                    {
                        int3 n = c;
                        n[k >> 1] += (k & 1) == 0 ? -1 : 1;
                        if (math.any(n < 0) || math.any(n >= dims)) continue;
                        if (inWater[SwimSpaceMath.Index(n, dims)] == 1) { inWater[i] = 2; break; }
                    }
                }
                for (int i = 0; i < count; i++) if (inWater[i] == 2) inWater[i] = 1;
            }

            // Distance to the surface, without sign: known next to the surfaces, spread from there.
            for (int i = 0; i < count; i++)
                distances[i] = distances[i] == SwimSpaceMath.Unknown ? 1e6f : math.abs(distances[i]);
            Sweep(1);
            Sweep(-1);
            for (int i = 0; i < count; i++)
                distances[i] = inWater[i] != 0 ? distances[i] : -distances[i];
        }

        void Sweep(int direction)
        {
            // The 13 neighbours already visited in this sweep's order: their index offset and distance.
            var offsets = new NativeArray<int>(13, Allocator.Temp);
            var steps = new NativeArray<float>(13, Allocator.Temp);
            var moves = new NativeArray<int3>(13, Allocator.Temp);
            int n = 0;
            for (int dz = -1; dz <= 0; dz++)
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dz == 0 && (dy > 0 || (dy == 0 && dx >= 0))) continue;
                int3 m = new int3(dx, dy, dz) * direction;
                moves[n] = m;
                offsets[n] = m.x + dims.x * (m.y + dims.y * m.z);
                int axes = math.abs(dx) + math.abs(dy) + math.abs(dz);
                steps[n] = cellSize * (axes == 1 ? 1f : axes == 2 ? math.SQRT2 : 1.7320508f);
                n++;
            }

            for (int zz = 0; zz < dims.z; zz++)
            for (int yy = 0; yy < dims.y; yy++)
            {
                int z = direction > 0 ? zz : dims.z - 1 - zz;
                int y = direction > 0 ? yy : dims.y - 1 - yy;
                int row = dims.x * (y + dims.y * z);
                // Away from the grid's faces, every neighbour exists: no bounds checks.
                bool innerRow = y > 0 && y < dims.y - 1 && (direction > 0 ? z > 0 : z < dims.z - 1);
                for (int xx = 0; xx < dims.x; xx++)
                {
                    int x = direction > 0 ? xx : dims.x - 1 - xx;
                    int i = row + x;
                    float d = distances[i];
                    byte region = inWater[i];
                    if (innerRow && x > 0 && x < dims.x - 1)
                    {
                        for (int k = 0; k < 13; k++)
                        {
                            int j = i + offsets[k];
                            if (inWater[j] == region) d = math.min(d, distances[j] + steps[k]);
                        }
                    }
                    else
                    {
                        int3 c = new int3(x, y, z);
                        for (int k = 0; k < 13; k++)
                        {
                            int3 q = c + moves[k];
                            if (math.any(q < 0) || math.any(q >= dims)) continue;
                            int j = i + offsets[k];
                            if (inWater[j] == region) d = math.min(d, distances[j] + steps[k]);
                        }
                    }
                    distances[i] = d;
                }
            }
        }
    }

    /// <summary>Adds the corals: each colony is a sphere, whose distance replaces the field's wherever it is closer.</summary>
    [BurstCompile(CompileSynchronously = true)]
    struct CoralSpheresJob : IJob
    {
        [ReadOnly] public NativeArray<float4> spheres;
        public NativeArray<float> distances;
        public float3 origin;
        public float cellSize;
        public int3 dims;
        public float reach;

        public void Execute()
        {
            float inv = 1f / cellSize;
            for (int k = 0; k < spheres.Length; k++)
            {
                float4 sp = spheres[k];
                float r = sp.w + reach;
                int3 lo = math.max((int3)math.floor((sp.xyz - r - origin) * inv), 0);
                int3 hi = math.min((int3)math.ceil((sp.xyz + r - origin) * inv), dims - 1);
                for (int z = lo.z; z <= hi.z; z++)
                for (int y = lo.y; y <= hi.y; y++)
                for (int x = lo.x; x <= hi.x; x++)
                {
                    int i = SwimSpaceMath.Index(new int3(x, y, z), dims);
                    float d = math.distance(origin + new float3(x, y, z) * cellSize, sp.xyz) - sp.w;
                    if (d < distances[i]) distances[i] = d;
                }
            }
        }
    }
}
