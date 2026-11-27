using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace SeaSim.Environment
{
    /// <summary>
    /// An underwater enclave: the single, centred swimming volume shared by every fish school, surrounded by
    /// procedural rock cliffs, with loose boulders on a sandy floor (placeholder until the seabed step).
    ///
    /// The geometry carries the large forms (rounded limestone masses, solution pockets, alcoves, a flared base, a
    /// rounded shoulder into a plateau on top); the fine detail comes from the triplanar textures. The cliff line starts
    /// from a rounded rectangle placed <see cref="wallMargin"/> beyond the swimming volume and only wanders outward
    /// from it (bays and headlands); the rock never bulges more than <see cref="inwardRelief"/> toward the fish, which is
    /// kept below the margin: rock never enters the swimming volume. Boulders stay below it.
    ///
    /// Mesh layout: submesh 0 = rock (cliffs + boulders), submesh 1 = sand. UV0.x = cavity (0 = exposed, 1 = deep
    /// recess), used by the shaders for ambient occlusion. The mesh is rebuilt in edit mode, so it can be tuned live.
    /// </summary>
    [ExecuteAlways]
    [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
    public class FishEnclave : MonoBehaviour
    {
        [Header("Swimming volume (centred on this object)")]
        [SerializeField] Vector3 swimSize = new Vector3(40f, 12f, 40f);

        [Header("Cliffs")]
        [Tooltip("Gap between the swimming volume and the base line of the cliffs (m).")]
        [SerializeField, Min(0.5f)] float wallMargin = 3f;
        [Tooltip("Corner radius of the base outline (m). Larger = rounder enclave; the sides move out to keep the margin.")]
        [SerializeField, Min(0f)] float cornerRadius = 18f;
        [Tooltip("Typical height of the cliff face above the swimming volume (m). The crest wanders around it (see Crest).")]
        [SerializeField, Min(0f)] float heightAbove = 7f;
        [Tooltip("Distance between mesh vertices (m). Keep it well below the pocket size; finer detail comes from the textures.")]
        [SerializeField, Range(0.2f, 2f)] float resolution = 0.35f;

        [Header("Outline (m)")]
        [Tooltip("How far the cliff line wanders outward from the rounded rectangle, so the enclave does not read as a box. " +
                 "Only ever pushes outward: the swimming volume stays clear.")]
        [SerializeField, Min(0f)] float outlineIrregularity = 14f;
        [Tooltip("Typical length of the bays and headlands along the outline.")]
        [SerializeField, Min(2f)] float outlineScale = 20f;

        [Header("Crest (m): the height of the cliffs varies along the outline")]
        [Tooltip("How much the crest rises and falls around its typical height, over long stretches of cliff.")]
        [SerializeField, Min(0f)] float crestVariation = 4f;
        [Tooltip("Typical length of a high or low stretch of cliff.")]
        [SerializeField, Min(2f)] float crestScale = 30f;
        [Tooltip("Smaller bumps and notches along the crest.")]
        [SerializeField, Min(0f)] float crestDetail = 1.2f;
        [Tooltip("How often the crest dips into a saddle (0 = never, 1 = often), down to the lowest crest height.")]
        [SerializeField, Range(0f, 1f)] float saddles = 0.35f;
        [Tooltip("How often a peak or spire rises above the crest (0 = never, 1 = often).")]
        [SerializeField, Range(0f, 1f)] float peaks = 0.35f;
        [Tooltip("How far a peak rises above the crest.")]
        [SerializeField, Min(0f)] float peakHeight = 5f;
        [Tooltip("Lowest crest above the swimming volume: never lower, so the fish always turn back in front of rock, " +
                 "not in open water.")]
        [SerializeField, Min(0f)] float minCrestAbove = 2f;
        [Tooltip("Highest rock above the swimming volume (plateau and peaks included). Keep it below the water surface.")]
        [SerializeField, Min(1f)] float maxHeightAbove = 16.5f;

        [Header("Ledges (m): steps in the cliff face, like old sea levels")]
        [Tooltip("Up to how many ledges a stretch of cliff has.")]
        [SerializeField, Range(0, 2)] int ledgeCount = 2;
        [Tooltip("How far the face above a ledge is set back.")]
        [SerializeField, Min(0f)] float ledgeDepth = 2.5f;
        [Tooltip("Share of the outline where ledges are found.")]
        [SerializeField, Range(0f, 1f)] float ledgeCoverage = 0.5f;

        [Header("Top of the cliffs (m)")]
        [Tooltip("Radius of the rounded shoulder where the cliff face turns into the plateau above it.")]
        [SerializeField, Min(0.5f)] float shoulderRadius = 4f;
        [Tooltip("Depth of the plateau behind the shoulder.")]
        [SerializeField, Min(0f)] float plateauWidth = 18f;
        [Tooltip("Height of the gentle swells on the plateau.")]
        [SerializeField, Min(0f)] float plateauRelief = 1.5f;
        [Tooltip("How much the plateau drops away from the cliff edge, at most (varies along the outline).")]
        [SerializeField, Min(0f)] float plateauDrop = 5f;

        [Header("Cliff shape (m)")]
        [Tooltip("Depth of the alcoves and of the gaps between rock masses.")]
        [SerializeField, Min(0f)] float outwardRelief = 2.5f;
        [Tooltip("How far rock may bulge toward the fish. Kept below the wall margin.")]
        [SerializeField, Min(0f)] float inwardRelief = 2.2f;
        [Tooltip("Typical size of the rounded rock masses.")]
        [SerializeField, Min(1f)] float massSize = 10f;
        [Tooltip("How much the top of the cliffs leans over the enclave.")]
        [SerializeField, Range(0f, 1f)] float overhang = 0.5f;
        [SerializeField] int seed = 7;

        [Header("Erosion (limestone)")]
        [Tooltip("Typical size of the solution pockets dissolved into the rock (m).")]
        [SerializeField, Min(0.5f)] float pocketSize = 2.2f;
        [Tooltip("Depth of the pockets (m).")]
        [SerializeField, Min(0f)] float pocketDepth = 0.35f;
        [Tooltip("Share of the rock surface covered by pockets.")]
        [SerializeField, Range(0f, 1f)] float pocketCoverage = 0.35f;
        [Tooltip("Depth of the horizontal undercut notches carved by old water levels (m).")]
        [SerializeField, Min(0f)] float notchDepth = 0.4f;

        [Header("Floor and boulders (placeholder until the seabed step)")]
        [Tooltip("Depth of the sand below the swimming volume (m).")]
        [SerializeField, Min(0f)] float floorDepth = 2f;
        [SerializeField, Min(0f)] float floorRelief = 0.7f;
        [SerializeField, Range(0, 60)] int boulderCount = 24;

        Mesh mesh;
        bool dirty = true;

        static readonly List<FishEnclave> active = new List<FishEnclave>();
        public static IReadOnlyList<FishEnclave> Active => active;

        // Domain reload is off when entering Play Mode, so statics survive from one session to the next: reset them.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() => active.Clear();

        /// <summary>The volume fish swim in (world space).</summary>
        public Bounds SwimVolume => new Bounds(transform.position, swimSize);

        /// <summary>The generated mesh (local space; submesh 0 = rock, 1 = sand; UV0.x = cavity). Null before the first build.</summary>
        public Mesh Mesh => mesh;
        /// <summary>Increases every time the mesh is rebuilt, so things placed on it (e.g. the reef) can follow.</summary>
        public int Version { get; private set; }

        float FloorY => -swimSize.y * 0.5f - floorDepth;

        void OnEnable()
        {
            active.Add(this);
            dirty = true;
            Rebuild();
        }

        void OnDisable()
        {
            active.Remove(this);
            if (mesh != null)
            {
                if (Application.isPlaying) Destroy(mesh); else DestroyImmediate(mesh);
                mesh = null;
            }
        }

        /// <summary>Size of the swimming volume (m). Changing it rebuilds the enclave around it.</summary>
        public Vector3 SwimSize { get => swimSize; set { swimSize = value; dirty = true; } }
        /// <summary>Typical height of the cliffs above the swimming volume (m). Changing it rebuilds the enclave.</summary>
        public float CliffHeight { get => heightAbove; set { heightAbove = value; dirty = true; } }

        void OnValidate()
        {
            inwardRelief = math.min(inwardRelief, wallMargin * 0.8f); // rock never reaches the fish
            dirty = true;
        }

        void Update()
        {
            if (dirty) Rebuild();
        }

        /// <summary>The Inspector settings, packed for the Burst jobs that build the mesh.</summary>
        internal EnclaveShape Shape => new EnclaveShape
        {
            swimSize = swimSize,
            wallMargin = wallMargin, cornerRadius = cornerRadius, resolution = resolution,
            outlineIrregularity = outlineIrregularity, outlineScale = outlineScale,
            heightAbove = heightAbove, crestVariation = crestVariation, crestScale = crestScale, crestDetail = crestDetail,
            saddles = saddles, peaks = peaks, peakHeight = peakHeight, minCrestAbove = minCrestAbove, maxHeightAbove = maxHeightAbove,
            ledgeCount = ledgeCount, ledgeDepth = ledgeDepth, ledgeCoverage = ledgeCoverage,
            shoulderRadius = shoulderRadius, plateauWidth = plateauWidth, plateauRelief = plateauRelief, plateauDrop = plateauDrop,
            outwardRelief = outwardRelief, inwardRelief = inwardRelief, massSize = massSize, overhang = overhang,
            seed = seed,
            pocketSize = pocketSize, pocketDepth = pocketDepth, pocketCoverage = pocketCoverage, notchDepth = notchDepth,
            floorDepth = floorDepth, floorRelief = floorRelief,
        };

        /// <summary>Time the last rebuild took (ms).</summary>
        public float LastBuildMilliseconds { get; private set; }

        /// <summary>
        /// Builds the whole mesh. The cliffs and the sand (hundreds of thousands of vertices, several noise lookups
        /// each) are computed in parallel Burst jobs, one cliff column or sand row per work item; the few boulders are
        /// built on the main thread.
        /// </summary>
        void Rebuild()
        {
            float startTime = Time.realtimeSinceStartup;
            dirty = false;
            if (mesh == null)
            {
                mesh = new Mesh { name = "Enclave", hideFlags = HideFlags.DontSave, indexFormat = IndexFormat.UInt32 };
                GetComponent<MeshFilter>().sharedMesh = mesh;
            }
            var shape = Shape;

            // ---- cliffs: the outline, then each column's cross-section
            shape.BaseOutline(out float hx, out float hz, out float r);
            float perimeter = 2f * (2f * hx - 2f * r) + 2f * (2f * hz - 2f * r) + 2f * math.PI * r;
            float yBottom = shape.FloorY - 2f;   // below the sand, so no gap shows
            float swimTop = swimSize.y * 0.5f;
            // The outline runs further out than the rounded rectangle, so the perimeter is longer: sample it more.
            int columns = math.max(8, (int)math.ceil(perimeter * (1f + outlineIrregularity / math.min(hx, hz)) / resolution));
            var basePoints = new NativeArray<float2>(columns + 1, Allocator.TempJob);
            var outwards = new NativeArray<float2>(columns + 1, Allocator.TempJob);
            for (int c = 0; c <= columns; c++)
            {
                // The last column closes the loop exactly on the first one.
                EnclaveShape.PathPoint(c == columns ? 0f : perimeter * c / columns, hx, hz, r, out float2 basePoint, out float2 outward);
                // Bays and headlands: the base line only moves outward, never toward the swimming volume.
                basePoints[c] = basePoint + outward * shape.Wander(basePoint) * outlineIrregularity;
                outwards[c] = outward;
            }

            // Every column has the same number of rows (the mesh is a grid), spread evenly along its own profile; the
            // longest profile sets that number.
            var lengths = new NativeArray<float>(columns + 1, Allocator.TempJob);
            new CliffLengthJob { shape = shape, basePoints = basePoints, yBottom = yBottom, swimTop = swimTop, lengths = lengths }
                .Schedule(columns + 1, 8).Complete();
            float longest = 0f;
            foreach (float length in lengths) longest = math.max(longest, length);
            lengths.Dispose();
            int rows = math.max(2, (int)math.ceil(longest / resolution));
            int cliffVertices = (columns + 1) * (rows + 1);

            // ---- boulders (main thread: a few dozen small stones)
            var boulderVertices = new List<Vector3>();
            var boulderUVs = new List<Vector2>();
            var boulderTriangles = new List<int>();
            BuildBoulders(shape, boulderVertices, boulderUVs, boulderTriangles);

            // ---- sand grid
            shape.FloorExtents(out float fx, out float fz);
            int nx = math.max(2, (int)math.ceil(2f * fx / resolution));
            int nz = math.max(2, (int)math.ceil(2f * fz / resolution));
            int sandVertices = (nx + 1) * (nz + 1);

            // Layout: cliff vertices, boulder vertices, sand vertices.
            int boulderStart = cliffVertices, sandStart = cliffVertices + boulderVertices.Count;
            var vertices = new NativeArray<float3>(sandStart + sandVertices, Allocator.TempJob);
            var uvs = new NativeArray<float2>(vertices.Length, Allocator.TempJob);
            int cliffIndexCount = columns * rows * 6;
            var rock = new NativeArray<int>(cliffIndexCount + boulderTriangles.Count, Allocator.TempJob);
            var sand = new NativeArray<int>(nx * nz * 6, Allocator.TempJob);

            var cliffs = new CliffVertexJob
            {
                shape = shape, basePoints = basePoints, outwards = outwards, yBottom = yBottom, swimTop = swimTop, rows = rows,
                vertices = vertices, uvs = uvs,
            }.Schedule(columns + 1, 4);
            // The sand gets arrays of its own (two jobs may not write to the same array), copied in afterwards.
            var sandVertexData = new NativeArray<float3>(sandVertices, Allocator.TempJob);
            var sandUVData = new NativeArray<float2>(sandVertices, Allocator.TempJob);
            var floor = new FloorVertexJob
            {
                shape = shape, nx = nx, nz = nz, hx = fx, hz = fz, vertices = sandVertexData, uvs = sandUVData,
            }.Schedule(nz + 1, 16);
            // Winding chosen so the cliff faces look inward, toward the fish, and the sand faces up.
            var cliffIndices = new GridIndexJob
            {
                firstVertex = 0, stride = rows + 1, cellsPerLine = rows, indices = rock.GetSubArray(0, cliffIndexCount),
            }.Schedule(columns, 32);
            var sandIndices = new GridIndexJob { firstVertex = sandStart, stride = nx + 1, cellsPerLine = nx, indices = sand }
                .Schedule(nz, 32);
            JobHandle.CombineDependencies(JobHandle.CombineDependencies(cliffs, floor), cliffIndices, sandIndices).Complete();
            NativeArray<float3>.Copy(sandVertexData, 0, vertices, sandStart, sandVertices);
            NativeArray<float2>.Copy(sandUVData, 0, uvs, sandStart, sandVertices);
            sandVertexData.Dispose();
            sandUVData.Dispose();

            for (int i = 0; i < boulderVertices.Count; i++)
            {
                vertices[boulderStart + i] = boulderVertices[i];
                uvs[boulderStart + i] = boulderUVs[i];
            }
            for (int i = 0; i < boulderTriangles.Count; i++) rock[cliffIndexCount + i] = boulderStart + boulderTriangles[i];

            mesh.Clear();
            mesh.SetVertices(vertices);
            mesh.SetUVs(0, uvs);
            mesh.subMeshCount = 2;
            mesh.SetIndices(rock, MeshTopology.Triangles, 0);
            mesh.SetIndices(sand, MeshTopology.Triangles, 1);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();

            basePoints.Dispose();
            outwards.Dispose();
            vertices.Dispose();
            uvs.Dispose();
            rock.Dispose();
            sand.Dispose();
            Version++;
            LastBuildMilliseconds = (Time.realtimeSinceStartup - startTime) * 1000f;
        }

        // ---------------------------------------------------------------- boulders

        /// <summary>
        /// Loose boulders half-buried in the sand, mostly near the cliffs. Their size is capped so their top stays
        /// below the swimming volume.
        /// </summary>
        void BuildBoulders(EnclaveShape shape, List<Vector3> vertices, List<Vector2> uvs, List<int> triangles)
        {
            if (boulderCount == 0) return;
            BuildIcosphere(2, out var unitVerts, out var unitTris);
            var rng = new Unity.Mathematics.Random((uint)(seed * 7919 + 1));
            float maxRadius = math.max(0.3f, (floorDepth - 0.3f) / 1.2f);
            shape.BaseOutline(out float hx, out float hz, out _);

            for (int b = 0; b < boulderCount; b++)
            {
                // Pick a spot, biased toward the cliffs.
                float2 dir = math.normalize(rng.NextFloat2Direction());
                float edge = math.pow(rng.NextFloat(), 0.35f);
                float2 xz = new float2(dir.x * hx, dir.y * hz) * math.lerp(0.25f, 0.92f, edge);
                float radius = rng.NextFloat(0.35f, maxRadius) * math.lerp(0.6f, 1f, edge);
                // Sit on the actual sand surface (lowest point under the stone, so it never floats over a hollow).
                float ground = math.min(shape.SandHeight(xz.x, xz.y),
                               math.min(math.min(shape.SandHeight(xz.x + radius, xz.y), shape.SandHeight(xz.x - radius, xz.y)),
                                        math.min(shape.SandHeight(xz.x, xz.y + radius), shape.SandHeight(xz.x, xz.y - radius))));
                // Where the sand rises, shrink the stone so its top still stays below the swimming volume.
                float headroom = FloorY + floorDepth - 0.3f - ground;
                radius = math.min(radius, math.max(0.2f, headroom / 1.6f));
                float3 scale = new float3(rng.NextFloat(0.8f, 1.3f), rng.NextFloat(0.55f, 0.85f), rng.NextFloat(0.8f, 1.3f)) * radius;
                quaternion rot = quaternion.Euler(rng.NextFloat(0, 6.28f), rng.NextFloat(0, 6.28f), rng.NextFloat(0, 6.28f));
                float3 center = new float3(xz.x, ground + radius * 0.15f, xz.y);
                float noiseSeed = rng.NextFloat(0, 100);

                int start = vertices.Count;
                foreach (var v in unitVerts)
                {
                    float3 n = v;
                    // Lumpy, slightly flattened stone, pitted with solution pockets like the cliffs.
                    float lump = 1f + 0.22f * noise.snoise(n * 1.3f + noiseSeed) + 0.08f * noise.snoise(n * 3.1f + noiseSeed);
                    lump -= 0.12f * (1f - math.smoothstep(0.1f, 0.6f, noise.cellular(n * 2.2f + noiseSeed).x));
                    float3 local = math.mul(rot, n * lump) * scale;
                    vertices.Add(center + local);
                    uvs.Add(new Vector2(0.15f, 0f));
                }
                foreach (int t in unitTris) triangles.Add(start + t);
            }
        }

        /// <summary>Unit icosphere (outward-facing, clockwise winding).</summary>
        static void BuildIcosphere(int subdivisions, out List<float3> verts, out List<int> tris)
        {
            float t = (1f + math.sqrt(5f)) * 0.5f;
            verts = new List<float3>
            {
                new float3(-1, t, 0), new float3(1, t, 0), new float3(-1, -t, 0), new float3(1, -t, 0),
                new float3(0, -1, t), new float3(0, 1, t), new float3(0, -1, -t), new float3(0, 1, -t),
                new float3(t, 0, -1), new float3(t, 0, 1), new float3(-t, 0, -1), new float3(-t, 0, 1),
            };
            for (int i = 0; i < verts.Count; i++) verts[i] = math.normalize(verts[i]);
            tris = new List<int>
            {
                0, 11, 5, 0, 5, 1, 0, 1, 7, 0, 7, 10, 0, 10, 11, 1, 5, 9, 5, 11, 4, 11, 10, 2, 10, 7, 6, 7, 1, 8,
                3, 9, 4, 3, 4, 2, 3, 2, 6, 3, 6, 8, 3, 8, 9, 4, 9, 5, 2, 4, 11, 6, 2, 10, 8, 6, 7, 9, 8, 1,
            };
            var cache = new Dictionary<long, int>();
            for (int s = 0; s < subdivisions; s++)
            {
                var next = new List<int>();
                for (int i = 0; i < tris.Count; i += 3)
                {
                    int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                    int ab = Midpoint(a, b, verts, cache), bc = Midpoint(b, c, verts, cache), ca = Midpoint(c, a, verts, cache);
                    next.AddRange(new[] { a, ab, ca, b, bc, ab, c, ca, bc, ab, bc, ca });
                }
                tris = next;
            }
            // Make the faces look outward: in Unity the front-face normal is cross(b - a, c - a).
            float3 v0 = verts[tris[0]], v1 = verts[tris[1]], v2 = verts[tris[2]];
            if (math.dot(math.cross(v1 - v0, v2 - v0), v0) < 0f)
                for (int i = 0; i < tris.Count; i += 3) (tris[i + 1], tris[i + 2]) = (tris[i + 2], tris[i + 1]);
        }

        static int Midpoint(int a, int b, List<float3> verts, Dictionary<long, int> cache)
        {
            long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
            if (cache.TryGetValue(key, out int index)) return index;
            verts.Add(math.normalize((verts[a] + verts[b]) * 0.5f));
            cache[key] = verts.Count - 1;
            return verts.Count - 1;
        }

        void OnDrawGizmosSelected()
        {
            Gizmos.color = new Color(0.2f, 1f, 0.6f, 0.6f);
            Gizmos.DrawWireCube(transform.position, swimSize);
        }
    }
}
