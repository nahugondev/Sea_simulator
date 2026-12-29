using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace SeaSim.Environment
{
    /// <summary>
    /// The water the fish may swim in: all of the enclave's water below the top of its swimming volume, right up to
    /// the rock, the sand, the objects lying on it (the wreck) and the corals, instead of a box kept clear of them.
    ///
    /// It is a signed distance field: a grid giving, at each point, the distance to the nearest solid surface
    /// (positive in the water, negative inside the rock). Fish read it a little ahead of themselves to turn away before
    /// they reach a surface, and are held at least a body length from it (see SeaSim.Fish.FishSimulation).
    /// Reading it costs one interpolated lookup per fish; it is built once by Burst jobs, then again only when the
    /// enclave, the reef or an object changes:
    /// 1. Every triangle of the rock, sand and objects is listed in the grid cells its bounding box touches.
    /// 2. Cells near a surface get their exact distance to the nearest triangle, signed by its normal (which points
    ///    into the water). Everything under the sand is solid.
    /// 3. A flood fill from the middle of the swimming volume finds all the water connected to it.
    /// 4. The distances spread from the surface to the rest of the grid (chamfer sweeps), inside and outside.
    /// 5. Corals are added as spheres around each colony.
    /// The reef keeps growing outside the swimming volume (see <see cref="FishEnclave.SwimVolume"/>); fish now come to it.
    /// </summary>
    [RequireComponent(typeof(FishEnclave))]
    public class SwimSpace : MonoBehaviour
    {
        [Tooltip("Size of the grid cells (m). Smaller follows the rock more closely but takes more memory " +
                 "(0.5 m: about 30 MB for the default enclave, with the copy kept without corals) and a longer build.")]
        [SerializeField, Range(0.25f, 2f)] float cellSize = 0.5f;
        [Tooltip("Objects fish swim around rather than through, e.g. the wreck (their mesh must be readable).")]
        [SerializeField] MeshFilter[] solidObjects = System.Array.Empty<MeshFilter>();
        [Tooltip("The reef whose corals fish swim around. Found automatically when left empty.")]
        [SerializeField] ReefScatter reef;
        [Tooltip("Corals are added as spheres around each colony, scaled by this (1 = the colony's bounding sphere).")]
        [SerializeField, Range(0f, 1.5f)] float coralSize = 0.8f;

        /// <summary>How far from a coral its sphere changes the field (m): beyond any fish's avoidance distance.</summary>
        const float CoralReach = 5f;

        FishEnclave enclave;
        NativeArray<float> baseDistances; // rock, sand and objects only
        NativeArray<float> distances;     // the same plus the corals: what fish read
        DistanceField field;
        float3 gridOrigin;
        int3 gridDims;
        float gridCellSize;
        string baseReport = "", coralReport = "";
        Bounds water;
        bool dirty = true;
        int builtEnclaveVersion = -1, builtReefVersion = -1;
        readonly List<Matrix4x4> builtObjectMatrices = new List<Matrix4x4>();

        /// <summary>Time taken by the last build (ms).</summary>
        public float LastBuildMilliseconds { get; private set; }
        /// <summary>Time taken by each step of the last build.</summary>
        public string BuildReport { get; private set; } = "";
        /// <summary>Increases every time the field is rebuilt.</summary>
        public int Version { get; private set; }
        /// <summary>Box enclosing the water fish may swim in (world space): the grid, up to the top of the swimming volume.</summary>
        public Bounds WaterBounds => water;
        /// <summary>Memory taken by the field and its copy without the corals (bytes).</summary>
        public long MemoryBytes => distances.IsCreated ? 2L * distances.Length * sizeof(float) : 0;

        void OnEnable() => dirty = true;
        void OnValidate() => dirty = true;
        void OnDisable() => Dispose();

        // Jobs that read the field (the fish simulation's): it is only changed or freed once they are done.
        JobHandle readers;

        /// <summary>
        /// Registers a job that reads the field (from <see cref="TryGetField"/>). Before the field is rebuilt or freed,
        /// such jobs are completed: a rebuild can be triggered later in the same frame (by the camera, after the reef or
        /// the enclave changed), while the fish jobs scheduled earlier in that frame are still reading it.
        /// </summary>
        public void AddReader(JobHandle job) => readers = JobHandle.CombineDependencies(readers, job);

        void WaitForReaders()
        {
            readers.Complete();
            readers = default;
        }

        void Dispose()
        {
            WaitForReaders();
            if (distances.IsCreated) distances.Dispose();
            if (baseDistances.IsCreated) baseDistances.Dispose();
            field = default;
            builtEnclaveVersion = builtReefVersion = -1;
        }

        /// <summary>The field, building it first if anything it depends on changed. False when there is nothing to build from.</summary>
        public bool TryGetField(out DistanceField result)
        {
            EnsureBuilt();
            result = field;
            return field.IsCreated;
        }

        /// <summary>Rebuilds the field if the enclave, the reef or one of the objects changed.</summary>
        public void EnsureBuilt()
        {
            if (enclave == null) enclave = GetComponent<FishEnclave>();
            if (enclave == null || enclave.Mesh == null) return;
            if (reef == null) reef = FindAnyObjectByType<ReefScatter>();
            if (reef != null) reef.EnsureBuilt();
            int reefVersion = reef != null && reef.isActiveAndEnabled ? reef.Version : -1;
            bool rebuildBase = dirty || !baseDistances.IsCreated || builtEnclaveVersion != enclave.Version || ObjectsMoved();
            if (!rebuildBase && builtReefVersion == reefVersion) return;
            WaitForReaders();
            float start = Time.realtimeSinceStartup;
            if (rebuildBase) BuildBase();
            AddCorals(reefVersion);
            LastBuildMilliseconds = (Time.realtimeSinceStartup - start) * 1000f;
            BuildReport = (rebuildBase ? baseReport : "rock, sand and objects kept") + ", " + coralReport;
        }

        bool ObjectsMoved()
        {
            int k = 0;
            foreach (var mf in solidObjects)
            {
                if (mf == null || mf.sharedMesh == null) continue;
                if (k >= builtObjectMatrices.Count || builtObjectMatrices[k] != mf.transform.localToWorldMatrix) return true;
                k++;
            }
            return k != builtObjectMatrices.Count;
        }

        /// <summary>Steps 1 to 4: the field of the rock, the sand and the objects, kept apart so corals can be redone alone.</summary>
        void BuildBase()
        {
            float startTime = Time.realtimeSinceStartup;
            dirty = false;
            Dispose();

            // ---- Triangles of the rock, the sand and the objects, in world space ----
            var meshes = new List<(Mesh mesh, Matrix4x4 matrix)> { (enclave.Mesh, enclave.transform.localToWorldMatrix) };
            builtObjectMatrices.Clear();
            foreach (var mf in solidObjects)
            {
                if (mf == null || mf.sharedMesh == null) continue;
                meshes.Add((mf.sharedMesh, mf.transform.localToWorldMatrix));
                builtObjectMatrices.Add(mf.transform.localToWorldMatrix);
            }
            int vertexCount = 0, indexCount = 0;
            foreach (var (mesh, _) in meshes)
            {
                vertexCount += mesh.vertexCount;
                for (int s = 0; s < mesh.subMeshCount; s++) indexCount += (int)mesh.GetIndexCount(s);
            }
            var vertices = new NativeArray<float3>(vertexCount, Allocator.TempJob);
            var indices = new NativeArray<int>(indexCount, Allocator.TempJob);
            // The enclave comes first: its rock (submesh 0), then its sand.
            int rockIndexCount = (int)enclave.Mesh.GetIndexCount(0);
            int enclaveIndexCount = rockIndexCount + (enclave.Mesh.subMeshCount > 1 ? (int)enclave.Mesh.GetIndexCount(1) : 0);
            {
                int v0 = 0, i0 = 0;
                using var data = Mesh.AcquireReadOnlyMeshData(meshes.ConvertAll(m => m.mesh));
                for (int m = 0; m < meshes.Count; m++)
                {
                    var md = data[m];
                    var local = new NativeArray<Vector3>(md.vertexCount, Allocator.TempJob);
                    md.GetVertices(local);
                    new TransformPointsJob { source = local, matrix = meshes[m].matrix, destination = vertices.GetSubArray(v0, md.vertexCount) }
                        .Schedule(md.vertexCount, 1024).Complete();
                    local.Dispose();
                    for (int s = 0; s < md.subMeshCount; s++)
                    {
                        int n = md.GetSubMesh(s).indexCount;
                        var sub = indices.GetSubArray(i0, n);
                        md.GetIndices(sub, s, true);
                        if (v0 != 0) new OffsetJob { values = sub, offset = v0 }.Schedule(n, 4096).Complete();
                        i0 += n;
                    }
                    v0 += md.vertexCount;
                }
            }

            // ---- The grid: around the rock that encloses the water, from below the sand to just above the volume ----
            Bounds swim = enclave.SwimVolume;
            float top = swim.max.y + cellSize; // the cliffs' crest stays higher, so the water is closed above too
            var extents = new NativeArray<float3>(2, Allocator.TempJob);
            new RockExtentsJob
            {
                vertices = vertices, indices = indices, rockIndexCount = rockIndexCount, enclaveIndexCount = enclaveIndexCount,
                top = top, swimMin = swim.min, swimMax = swim.max, extents = extents,
            }.Run();
            float3 low = extents[0] - cellSize, high = extents[1] + cellSize;
            extents.Dispose();
            high.y = top;
            int3 dims = (int3)math.ceil((high - low) / cellSize) + 1;
            float3 origin = low;
            int cellCount = dims.x * dims.y * dims.z;
            float3 gridMax = origin + (float3)(dims - 1) * cellSize;
            water = new Bounds();
            water.SetMinMax(origin, new float3(gridMax.x, swim.max.y, gridMax.z));

            // ---- 1. Triangles listed per cell ----
            int triangleCount = indexCount / 3;
            var ranges = new NativeArray<int3x2>(triangleCount, Allocator.TempJob);
            new TriangleCellsJob
            {
                vertices = vertices, indices = indices, origin = origin, invCellSize = 1f / cellSize, dims = dims, ranges = ranges,
            }.Schedule(triangleCount, 1024).Complete();
            float tBin = Time.realtimeSinceStartup;
            var cellStart = new NativeArray<int>(cellCount + 1, Allocator.TempJob);
            var entries = new NativeList<int>(triangleCount * 3, Allocator.TempJob);
            new BinTrianglesJob { ranges = ranges, dims = dims, cellStart = cellStart, entries = entries }.Run();
            ranges.Dispose();

            // ---- 2. Exact distance near the surfaces ----
            float tSurface = Time.realtimeSinceStartup;
            distances = new NativeArray<float>(cellCount, Allocator.Persistent);
            new SurfaceDistanceJob
            {
                vertices = vertices, indices = indices, cellStart = cellStart, entries = entries.AsArray(),
                origin = origin, cellSize = cellSize, dims = dims, distances = distances,
            }.Schedule(cellCount, 256).Complete();
            vertices.Dispose();
            indices.Dispose();
            cellStart.Dispose();
            entries.Dispose();
            new BelowSandJob
            {
                distances = distances, shape = enclave.Shape, worldToEnclave = enclave.transform.worldToLocalMatrix,
                origin = origin, cellSize = cellSize, dims = dims,
            }.Schedule(cellCount, 1024).Complete();

            // ---- 3 and 4. Water connected to the swimming volume, then distances everywhere ----
            float tSpread = Time.realtimeSinceStartup;
            int3 seed = (int3)math.round(((float3)swim.center - origin) / cellSize);
            var inWater = new NativeArray<byte>(cellCount, Allocator.TempJob);
            var queue = new NativeArray<int>(cellCount, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            new SpreadDistanceJob
            {
                distances = distances, inWater = inWater, queue = queue, dims = dims, cellSize = cellSize, seed = seed,
            }.Run();
            inWater.Dispose();
            queue.Dispose();
            float tEnd = Time.realtimeSinceStartup;

            baseDistances = new NativeArray<float>(distances, Allocator.Persistent);
            gridOrigin = origin;
            gridDims = dims;
            gridCellSize = cellSize;
            builtEnclaveVersion = enclave.Version;
            baseReport = $"triangles {(tBin - startTime) * 1000f:0} ms, lists per cell {(tSurface - tBin) * 1000f:0} ms, " +
                         $"distance near surfaces {(tSpread - tSurface) * 1000f:0} ms, flood fill and spreading {(tEnd - tSpread) * 1000f:0} ms";
        }

        /// <summary>Step 5: the base field plus the corals.</summary>
        void AddCorals(int reefVersion)
        {
            float start = Time.realtimeSinceStartup;
            builtReefVersion = reefVersion;
            NativeArray<float>.Copy(baseDistances, distances);
            int count = 0;
            if (reef != null && reef.isActiveAndEnabled && coralSize > 0f)
            {
                var list = new List<Vector4>();
                reef.GetCoralSpheres(list);
                count = list.Count;
                var spheres = new NativeArray<float4>(list.Count, Allocator.TempJob);
                for (int k = 0; k < list.Count; k++) spheres[k] = new float4(((float4)list[k]).xyz, list[k].w * coralSize);
                new CoralSpheresJob
                {
                    spheres = spheres, distances = distances, origin = gridOrigin, cellSize = gridCellSize, dims = gridDims, reach = CoralReach,
                }.Run();
                spheres.Dispose();
            }
            field = new DistanceField
            {
                distances = distances, origin = gridOrigin, cellSize = gridCellSize, invCellSize = 1f / gridCellSize, dims = gridDims,
            };
            Version++;
            coralReport = $"{count} corals {(Time.realtimeSinceStartup - start) * 1000f:0} ms";
        }

        void OnDrawGizmosSelected()
        {
            if (!distances.IsCreated) return;
            Gizmos.color = new Color(0.3f, 0.8f, 1f, 0.6f);
            Gizmos.DrawWireCube(water.center, water.size);
        }
    }
}
