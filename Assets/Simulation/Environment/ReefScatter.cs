using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace SeaSim.Environment
{
    public enum ReefKind { Coral, Algae }

    [Flags]
    public enum ReefSurface { Floor = 1, Walls = 2 }

    /// <summary>One kind of coral or alga, and where it grows.</summary>
    [Serializable]
    public class ReefSpecies
    {
        public string name = "Coral";
        [Tooltip("Corals and algae have their own density sliders.")]
        public ReefKind kind = ReefKind.Coral;
        [Tooltip("3D model (its pivot at the base, growing along +Y). Ignored when a generated shape is chosen.")]
        public Mesh mesh;
        [Tooltip("Build the mesh in code instead of using a model.")]
        public AlgaeShape generatedShape = AlgaeShape.None;
        public Material material;

        [Header("Where it grows")]
        [Tooltip("Floor = the sand and the boulders on it; Walls = the cliffs and the plateau above them.")]
        public ReefSurface surfaces = ReefSurface.Floor | ReefSurface.Walls;
        [Tooltip("How common it is compared with the other species that can grow at the same spot.")]
        [Min(0f)] public float abundance = 1f;
        [Tooltip("Surface slopes it settles on, as the up-facing of the surface: 1 = flat ground, 0 = vertical wall, " +
                 "-1 = overhang. Table corals need flat ground, sea fans like walls.")]
        public Vector2 slopeRange = new Vector2(0.3f, 1f);

        [Header("Shape of each colony")]
        [Tooltip("0 = grows straight up whatever the slope, 1 = grows out perpendicular to the surface.")]
        [Range(0f, 1f)] public float alignToSurface = 0.3f;
        [Tooltip("For flat colonies (sea fans): keep their flat side sticking out from the surface instead of a random turn.")]
        public bool spreadOutFromSurface;
        [Tooltip("Random size, as a multiple of the model's size (min, max).")]
        public Vector2 scaleRange = new Vector2(0.7f, 1.3f);
        [Tooltip("How much of the colony's height is sunk into the surface, so its base never floats on a slope.")]
        [Range(0f, 0.5f)] public float sink = 0.05f;
        public bool castShadows = true;
    }

    /// <summary>
    /// Scatters corals and algae over the enclave's sand and cliffs, at random but following simple growth rules,
    /// and draws them with GPU instancing (no GameObject per colony).
    ///
    /// How a reef is grown (deterministic for a given seed, rebuilt live while tuning):
    /// 1. Candidate spots are drawn uniformly over the enclave mesh: a triangle is picked with a probability
    ///    proportional to its area, then a random point inside it. The floor and the walls get their own number of
    ///    candidates, from their own density slider.
    /// 2. Each spot picks a species among those that can grow there (surface, slope), weighted by abundance.
    /// 3. The spot is kept with a probability given by growth conditions: corals grow in patches (a noise field) and
    ///    prefer light (shallower spots) and exposed rock (not deep recesses); seagrass forms meadows between the coral
    ///    patches.
    /// 4. A colony is dropped if it would reach into the fish's swimming volume, into a keep-clear object (e.g. the
    ///    wreck) or overlap a coral already placed.
    /// Steps 1-4 run in parallel in a Burst job (<see cref="ReefGrowJob"/>); the overlap test runs afterwards, in order.
    /// </summary>
    [ExecuteAlways]
    public class ReefScatter : MonoBehaviour
    {
        [Tooltip("The enclave whose sand and cliffs the reef grows on. Found automatically when left empty.")]
        [SerializeField] FishEnclave enclave;

        [Header("Density (colonies per 100 m², where conditions are ideal)")]
        [Tooltip("Corals on the sand and on the boulders lying on it.")]
        [SerializeField, Range(0f, 100f)] float floorCoralDensity = 10f;
        [Tooltip("Corals on the cliffs and on the plateau above them.")]
        [SerializeField, Range(0f, 100f)] float wallCoralDensity = 25f;
        [Tooltip("Seagrass tufts and algae on the floor, inside a meadow.")]
        [SerializeField, Range(0f, 1000f)] float algaeDensity = 400f;
        [Tooltip("Algae density on the walls, as a share of the floor's.")]
        [SerializeField, Range(0f, 1f)] float wallAlgaeShare = 0.15f;

        [Header("Growth conditions")]
        [Tooltip("Share of the surface covered by coral patches. Low = a few dense patches, high = corals everywhere.")]
        [SerializeField, Range(0.05f, 1f)] float patchCoverage = 0.45f;
        [Tooltip("Typical size of a coral patch or seagrass meadow (m).")]
        [SerializeField, Min(1f)] float patchSize = 14f;
        [Tooltip("How strongly corals favour shallow, well-lit spots over the deep floor (0 = no preference).")]
        [SerializeField, Range(0f, 1f)] float lightPreference = 0.5f;
        [Tooltip("How strongly corals avoid deep recesses of the rock (0 = no preference).")]
        [SerializeField, Range(0f, 1f)] float recessAvoidance = 0.8f;
        [Tooltip("Share of the surface covered by seagrass meadows and algae beds.")]
        [SerializeField, Range(0.05f, 1f)] float meadowCoverage = 0.3f;
        [Tooltip("How much seagrass and algae keep away from coral patches (they grow in the gaps between them).")]
        [SerializeField, Range(0f, 1f)] float algaeAvoidCorals = 0.7f;

        [Header("Keep clear")]
        [Tooltip("Gap kept between colonies and the fish's swimming volume (m): the reef never reaches into it.")]
        [SerializeField, Min(0f)] float swimClearance = 0.2f;
        [Tooltip("Objects nothing grows inside (their bounding box, plus the margin), e.g. the wreck.")]
        [SerializeField] Renderer[] keepClear = Array.Empty<Renderer>();
        [SerializeField, Min(0f)] float keepClearMargin = 0.5f;

        [SerializeField] int seed = 1;
        [SerializeField] List<ReefSpecies> species = new List<ReefSpecies>();

        /// <summary>Offset between the coral patch field and the seagrass meadow field (independent patterns).</summary>
        internal const float AlgaeFieldOffset = 57.3f;
        const float PatchEdge = 0.08f;
        const int MaxCandidatesPerPass = 400_000;
        const int MaxInstancesPerDraw = 1023;
        const float NeighbourCell = 2f;
        const float AlgaeSwayMargin = 0.3f;

        // Per species: the placed colonies and the bounds enclosing them.
        readonly List<Matrix4x4[]> placed = new List<Matrix4x4[]>();
        readonly List<Bounds> placedBounds = new List<Bounds>();
        readonly Dictionary<AlgaeShape, Mesh> generatedMeshes = new Dictionary<AlgaeShape, Mesh>();
        bool dirty = true;
        int builtVersion = -1;

        /// <summary>Number of colonies placed, per kind (for tests and measurements).</summary>
        public int CountOf(ReefKind kind)
        {
            int n = 0;
            for (int s = 0; s < placed.Count && s < species.Count; s++)
                if (species[s].kind == kind) n += placed[s].Length;
            return n;
        }

        /// <summary>Last build time (ms).</summary>
        public float LastBuildMilliseconds { get; private set; }

        /// <summary>Summary of the last build: candidate spots and why they were kept or dropped, per kind and surface.</summary>
        public string Report { get; private set; } = string.Empty;

        /// <summary>The placed colonies, per species (for tests).</summary>
        internal IReadOnlyList<Matrix4x4[]> Placed => placed;

        /// <summary>Grows the reef now (for tests), instead of on the next Update.</summary>
        internal void BuildNow()
        {
            var e = Enclave;
            if (e != null && e.Mesh != null) Build(e);
        }

        /// <summary>Coral density on the floor (colonies per 100 m²).</summary>
        public float FloorCoralDensity { get => floorCoralDensity; set { floorCoralDensity = value; dirty = true; } }
        /// <summary>Coral density on the walls (colonies per 100 m²).</summary>
        public float WallCoralDensity { get => wallCoralDensity; set { wallCoralDensity = value; dirty = true; } }

        /// <summary>Re-grows the reef on the next frame (e.g. after changing a setting from code).</summary>
        public void MarkDirty() => dirty = true;

        void OnEnable()
        {
            dirty = true;
            RenderPipelineManager.beginCameraRendering += Draw;
        }

        void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= Draw;
            foreach (var m in generatedMeshes.Values)
                if (m != null) { if (Application.isPlaying) Destroy(m); else DestroyImmediate(m); }
            generatedMeshes.Clear();
            placed.Clear();
            placedBounds.Clear();
            DisposeSurfaces();
        }

        void OnValidate() => dirty = true;

        FishEnclave Enclave
        {
            get
            {
                if (enclave == null) enclave = FindAnyObjectByType<FishEnclave>();
                return enclave;
            }
        }

        void Update()
        {
            var e = Enclave;
            if (e == null || e.Mesh == null) return;
            if (dirty || builtVersion != e.Version) Build(e);
        }

        Mesh MeshOf(ReefSpecies s)
        {
            if (s.generatedShape == AlgaeShape.None) return s.mesh;
            if (!generatedMeshes.TryGetValue(s.generatedShape, out var m) || m == null)
                generatedMeshes[s.generatedShape] = m = AlgaeMeshBuilder.Build(s.generatedShape, seed);
            return m;
        }

        // ------------------------------------------------------------------ the enclave's surface

        /// <summary>
        /// One kind of surface (floor or walls): its triangles with their cumulative area, for area-weighted picking.
        /// </summary>
        struct Surface
        {
            public NativeArray<int> triangles;      // index of the first vertex index of each triangle
            public NativeArray<float> cumulativeArea;
            public float Area => cumulativeArea.Length > 0 ? cumulativeArea[cumulativeArea.Length - 1] : 0f;

            public void Dispose()
            {
                if (triangles.IsCreated) triangles.Dispose();
                if (cumulativeArea.IsCreated) cumulativeArea.Dispose();
            }
        }

        // The enclave's surface in world space, split into floor and walls. Only redone when the enclave changes, so
        // dragging a density slider only re-runs the growing.
        NativeArray<float3> surfaceVertices;
        NativeArray<float> surfaceCavity;
        NativeArray<int> surfaceIndices;   // rock triangles first, then sand
        int rockIndexCount;
        Surface floorSurface, wallSurface;
        int surfaceVersion = -1;
        Matrix4x4 surfaceMatrix;

        void DisposeSurfaces()
        {
            if (surfaceVertices.IsCreated) surfaceVertices.Dispose();
            if (surfaceCavity.IsCreated) surfaceCavity.Dispose();
            if (surfaceIndices.IsCreated) surfaceIndices.Dispose();
            floorSurface.Dispose();
            wallSurface.Dispose();
            surfaceVersion = -1;
        }

        void PrepareSurfaces(FishEnclave e)
        {
            var toWorld = e.transform.localToWorldMatrix;
            if (surfaceVertices.IsCreated && surfaceVersion == e.Version && surfaceMatrix == toWorld) return;
            DisposeSurfaces();
            surfaceVersion = e.Version;
            surfaceMatrix = toWorld;

            var mesh = e.Mesh;
            var localVertices = mesh.vertices;
            var uvs = mesh.uv;
            surfaceVertices = new NativeArray<float3>(localVertices.Length, Allocator.Persistent);
            surfaceCavity = new NativeArray<float>(localVertices.Length, Allocator.Persistent);
            for (int i = 0; i < localVertices.Length; i++)
            {
                surfaceVertices[i] = toWorld.MultiplyPoint3x4(localVertices[i]);
                surfaceCavity[i] = i < uvs.Length ? uvs[i].x : 0f;
            }
            var rock = mesh.GetTriangles(0);
            var sand = mesh.subMeshCount > 1 ? mesh.GetTriangles(1) : Array.Empty<int>();
            rockIndexCount = rock.Length;
            surfaceIndices = new NativeArray<int>(rock.Length + sand.Length, Allocator.Persistent);
            NativeArray<int>.Copy(rock, 0, surfaceIndices, 0, rock.Length);
            NativeArray<int>.Copy(sand, 0, surfaceIndices, rock.Length, sand.Length);

            // Floor: the sand, plus rock below the swimming volume that faces up (the boulders and the foot of the
            // cliffs). Walls: all other rock.
            float floorY = e.SwimVolume.min.y;
            var floorTris = new List<int>();
            var floorArea = new List<float>();
            var wallTris = new List<int>();
            var wallArea = new List<float>();
            float floorSum = 0f, wallSum = 0f;
            for (int t = 0; t < surfaceIndices.Length; t += 3)
            {
                float3 a = surfaceVertices[surfaceIndices[t]], b = surfaceVertices[surfaceIndices[t + 1]], c = surfaceVertices[surfaceIndices[t + 2]];
                float3 cross = math.cross(b - a, c - a);
                float area = 0.5f * math.length(cross);
                if (area < 1e-6f) continue;
                bool isFloor = t >= rock.Length || ((a.y + b.y + c.y) / 3f < floorY && cross.y / (2f * area) > 0.5f);
                if (isFloor) { floorSum += area; floorTris.Add(t); floorArea.Add(floorSum); }
                else { wallSum += area; wallTris.Add(t); wallArea.Add(wallSum); }
            }
            floorSurface = new Surface
            {
                triangles = new NativeArray<int>(floorTris.ToArray(), Allocator.Persistent),
                cumulativeArea = new NativeArray<float>(floorArea.ToArray(), Allocator.Persistent),
            };
            wallSurface = new Surface
            {
                triangles = new NativeArray<int>(wallTris.ToArray(), Allocator.Persistent),
                cumulativeArea = new NativeArray<float>(wallArea.ToArray(), Allocator.Persistent),
            };
        }

        /// <summary>
        /// Noise value above which a share <paramref name="coverage"/> of the surface lies. Noise values bunch up around
        /// their mean, so a fixed threshold would cover far less than asked; measuring the actual values over the
        /// surface makes "30 % coverage" mean 30 % of the area.
        /// </summary>
        float ThresholdFor(float fieldOffset, float coverage)
        {
            const int SamplesPerSurface = 4096;
            var values = new NativeArray<float>(2 * SamplesPerSurface, Allocator.TempJob);
            var job = new ReefNoiseSampleJob
            {
                vertices = surfaceVertices, indices = surfaceIndices, seed = (uint)(seed * 31 + 7),
                patchSize = patchSize, fieldOffset = fieldOffset,
            };
            JobHandle handle = default;
            int offset = 0;
            foreach (var surface in new[] { floorSurface, wallSurface })
            {
                if (surface.Area <= 0f) continue;
                job.cumulativeArea = surface.cumulativeArea;
                job.triangles = surface.triangles;
                job.values = values.GetSubArray(offset, SamplesPerSurface);
                handle = job.Schedule(SamplesPerSurface, 256, handle);
                job.seed++;
                offset += SamplesPerSurface;
            }
            handle.Complete();
            // Weighted by area: each surface's samples count in proportion to its share of the total.
            var sorted = new List<(float value, float weight)>(offset);
            float floorWeight = floorSurface.Area / SamplesPerSurface, wallWeight = wallSurface.Area / SamplesPerSurface;
            int k = 0;
            if (floorSurface.Area > 0f) for (int i = 0; i < SamplesPerSurface; i++) sorted.Add((values[k++], floorWeight));
            if (wallSurface.Area > 0f) for (int i = 0; i < SamplesPerSurface; i++) sorted.Add((values[k++], wallWeight));
            values.Dispose();
            if (sorted.Count == 0) return 0f;
            sorted.Sort((x, y) => x.value.CompareTo(y.value));
            float total = floorSurface.Area + wallSurface.Area, below = 0f, target = (1f - coverage) * total;
            foreach (var (value, weight) in sorted)
            {
                below += weight;
                if (below >= target) return value;
            }
            return sorted[sorted.Count - 1].value;
        }

        // ------------------------------------------------------------------ growing

        struct Neighbour { public float3 position; public float radius; }

        void Build(FishEnclave e)
        {
            float startTime = Time.realtimeSinceStartup;
            dirty = false;
            builtVersion = e.Version;
            placed.Clear();
            placedBounds.Clear();
            PrepareSurfaces(e);

            float fieldOffset = seed * 3.17f;
            float coralThreshold = ThresholdFor(fieldOffset, patchCoverage);
            float algaeThreshold = ThresholdFor(fieldOffset + AlgaeFieldOffset, meadowCoverage);

            var rules = new NativeArray<ReefSpeciesRule>(species.Count, Allocator.TempJob);
            var meshes = new Mesh[species.Count];
            for (int s = 0; s < species.Count; s++)
            {
                var sp = species[s];
                meshes[s] = sp.material != null ? MeshOf(sp) : null;
                var b = meshes[s] != null ? meshes[s].bounds : new Bounds();
                rules[s] = new ReefSpeciesRule
                {
                    kind = (int)sp.kind,
                    // A species without a mesh or material never grows.
                    surfaces = meshes[s] != null ? (int)sp.surfaces : 0,
                    abundance = sp.abundance,
                    slopeRange = sp.slopeRange,
                    alignToSurface = sp.alignToSurface,
                    spreadOutFromSurface = sp.spreadOutFromSurface,
                    scaleRange = sp.scaleRange,
                    sink = sp.sink,
                    boundsCenter = b.center,
                    boundsExtents = b.extents,
                    swayMargin = sp.kind == ReefKind.Algae ? AlgaeSwayMargin : 0f,
                };
            }

            Bounds swim = e.SwimVolume;
            swim.Expand(2f * swimClearance);
            var rendererBounds = e.GetComponent<MeshRenderer>().bounds;
            var settings = new ReefGrowthSettings
            {
                seed = (uint)seed,
                patchSize = patchSize,
                fieldOffset = fieldOffset,
                coralThreshold = coralThreshold,
                algaeThreshold = algaeThreshold,
                patchEdge = PatchEdge,
                lightPreference = lightPreference,
                recessAvoidance = recessAvoidance,
                algaeAvoidCorals = algaeAvoidCorals,
                bottomY = rendererBounds.min.y,
                topY = rendererBounds.max.y,
                swimMin = swim.min,
                swimMax = swim.max,
                rockIndexCount = rockIndexCount,
            };

            var corals = new Dictionary<int3, List<Neighbour>>();
            var matrices = new List<Matrix4x4>[species.Count];
            for (int s = 0; s < species.Count; s++) matrices[s] = new List<Matrix4x4>();
            var report = new System.Text.StringBuilder();

            void Grow(ReefKind kind, ReefSurface surfaceKind, Surface surface, float density)
            {
                int count = (int)math.min(density / 100f * surface.Area, MaxCandidatesPerPass);
                if (count <= 0) return;
                var candidates = new NativeArray<ReefCandidate>(count, Allocator.TempJob);
                var s = settings;
                s.kind = (int)kind;
                s.surface = (int)surfaceKind;
                new ReefGrowJob
                {
                    vertices = surfaceVertices, cavity = surfaceCavity, indices = surfaceIndices,
                    cumulativeArea = surface.cumulativeArea, triangles = surface.triangles,
                    species = rules, settings = s, candidates = candidates,
                }.Schedule(count, 128).Complete();

                int noSpecies = 0, unfavourable = 0, inSwim = 0, cleared = 0, crowded = 0, kept = 0;
                for (int i = 0; i < count; i++)
                {
                    var c = candidates[i];
                    if (c.species == ReefCandidate.NoSpecies) { noSpecies++; continue; }
                    if (c.species == ReefCandidate.Unfavourable) { unfavourable++; continue; }
                    if (c.species == ReefCandidate.InSwimVolume) { inSwim++; continue; }
                    if (InsideKeepClear(c.position)) { cleared++; continue; }
                    // Algae may grow among each other, but not through a coral.
                    if (Crowded(corals, c.position, kind == ReefKind.Coral ? c.radius : 0.05f)) { crowded++; continue; }
                    if (kind == ReefKind.Coral) AddNeighbour(corals, c.position, c.radius);
                    matrices[c.species].Add(c.matrix);
                    kept++;
                }
                candidates.Dispose();
                report.AppendLine($"{kind} on {surfaceKind} ({surface.Area:0} m²): {count} spots, {noSpecies} no species for " +
                                  $"the slope, {unfavourable} unfavourable, {inSwim} in the swimming volume, {cleared} keep-clear, " +
                                  $"{crowded} crowded, {kept} placed");
            }

            Grow(ReefKind.Coral, ReefSurface.Floor, floorSurface, floorCoralDensity);
            Grow(ReefKind.Coral, ReefSurface.Walls, wallSurface, wallCoralDensity);
            Grow(ReefKind.Algae, ReefSurface.Floor, floorSurface, algaeDensity);
            Grow(ReefKind.Algae, ReefSurface.Walls, wallSurface, algaeDensity * wallAlgaeShare);
            rules.Dispose();

            for (int s = 0; s < species.Count; s++)
            {
                var list = matrices[s];
                placed.Add(list.ToArray());
                var bounds = new Bounds();
                for (int i = 0; i < list.Count; i++)
                {
                    var b = TransformBounds(list[i], meshes[s].bounds);
                    if (i == 0) bounds = b; else bounds.Encapsulate(b);
                }
                bounds.Expand(2f * AlgaeSwayMargin);
                placedBounds.Add(bounds);
            }
            Report = report.ToString();
            LastBuildMilliseconds = (Time.realtimeSinceStartup - startTime) * 1000f;
        }

        bool InsideKeepClear(float3 position)
        {
            foreach (var r in keepClear)
            {
                if (r == null) continue;
                var local = r.transform.InverseTransformPoint(position);
                var b = r.localBounds;
                var scale = r.transform.lossyScale;
                b.Expand(new Vector3(keepClearMargin / math.max(scale.x, 1e-3f), keepClearMargin / math.max(scale.y, 1e-3f),
                                     keepClearMargin / math.max(scale.z, 1e-3f)) * 2f);
                if (b.Contains(local)) return true;
            }
            return false;
        }

        static int3 Cell(float3 p) => (int3)math.floor(p / NeighbourCell);

        static bool Crowded(Dictionary<int3, List<Neighbour>> grid, float3 p, float radius)
        {
            int3 c = Cell(p);
            for (int x = -1; x <= 1; x++)
            for (int y = -1; y <= 1; y++)
            for (int z = -1; z <= 1; z++)
            {
                if (!grid.TryGetValue(c + new int3(x, y, z), out var list)) continue;
                foreach (var n in list)
                    if (math.distancesq(n.position, p) < (n.radius + radius) * (n.radius + radius)) return true;
            }
            return false;
        }

        static void AddNeighbour(Dictionary<int3, List<Neighbour>> grid, float3 p, float radius)
        {
            int3 c = Cell(p);
            if (!grid.TryGetValue(c, out var list)) grid[c] = list = new List<Neighbour>();
            list.Add(new Neighbour { position = p, radius = radius });
        }

        static Bounds TransformBounds(Matrix4x4 m, Bounds b)
        {
            var center = m.MultiplyPoint3x4(b.center);
            var e = b.extents;
            var ax = m.MultiplyVector(new Vector3(e.x, 0, 0));
            var ay = m.MultiplyVector(new Vector3(0, e.y, 0));
            var az = m.MultiplyVector(new Vector3(0, 0, e.z));
            var extents = new Vector3(
                Mathf.Abs(ax.x) + Mathf.Abs(ay.x) + Mathf.Abs(az.x),
                Mathf.Abs(ax.y) + Mathf.Abs(ay.y) + Mathf.Abs(az.y),
                Mathf.Abs(ax.z) + Mathf.Abs(ay.z) + Mathf.Abs(az.z));
            return new Bounds(center, extents * 2f);
        }

        // ------------------------------------------------------------------ drawing

        /// <summary>Queues the instanced draws for each camera as it starts rendering (game, scene view, in and out of Play Mode).</summary>
        void Draw(ScriptableRenderContext context, Camera camera)
        {
            if (camera.cameraType == CameraType.Preview || camera.cameraType == CameraType.Reflection) return;
            for (int s = 0; s < placed.Count && s < species.Count; s++)
            {
                var matrices = placed[s];
                var sp = species[s];
                var mesh = MeshOf(sp);
                if (matrices.Length == 0 || mesh == null || sp.material == null) continue;
                var rp = new RenderParams(sp.material)
                {
                    camera = camera,
                    worldBounds = placedBounds[s],
                    shadowCastingMode = sp.castShadows ? ShadowCastingMode.On : ShadowCastingMode.Off,
                    receiveShadows = true,
                    layer = gameObject.layer,
                };
                for (int first = 0; first < matrices.Length; first += MaxInstancesPerDraw)
                    Graphics.RenderMeshInstanced(rp, mesh, 0, matrices, math.min(MaxInstancesPerDraw, matrices.Length - first), first);
            }
        }
    }
}
