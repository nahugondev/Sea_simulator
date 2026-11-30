using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace SeaSim.Environment
{
    /// <summary>
    /// Corals and algae have density sliders; anemones are grown in the number the clownfish need (one per group, see
    /// <see cref="SeaSim.Fish.HomeSettings"/>).
    /// </summary>
    public enum ReefKind
    {
        Coral,
        Algae,
        /// <summary>An anemone a group of clownfish lives in (one per group).</summary>
        Anemone,
        /// <summary>
        /// The smaller clones a bubble-tip anemone buds around itself: an inhabited anemone sits in a small patch of
        /// them, which makes it stand out on the rock. Nobody lives in them.
        /// </summary>
        AnemoneClone,
    }

    [Flags]
    public enum ReefSurface { Floor = 1, Walls = 2, Objects = 4 }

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
        public GeneratedShape generatedShape = GeneratedShape.None;
        public Material material;

        [Header("Where it grows")]
        [Tooltip("Floor = the sand and the boulders on it; Walls = the cliffs and the plateau above them.")]
        public ReefSurface surfaces = ReefSurface.Floor | ReefSurface.Walls;
        [Tooltip("How common it is compared with the other species that can grow at the same spot.")]
        [Min(0f)] public float abundance = 1f;
        [Tooltip("Surface slopes it settles on, as the up-facing of the surface: 1 = flat ground, 0 = vertical wall, " +
                 "-1 = overhang. Table corals need flat ground, sea fans like walls.")]
        public Vector2 slopeRange = new Vector2(0.3f, 1f);
        [Tooltip("Grows on rock only (boulders, cliffs, ledges, objects), never on the sand. Bubble-tip anemones, for " +
                 "example, anchor their foot in a crevice of the reef.")]
        public bool rockOnly;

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
        [Tooltip("Level of detail of the model drawn into the shadow maps (0 = full model). In a shadow map a colony " +
                 "covers a few texels and only its silhouette matters, so a simplified model casts the same shadow for " +
                 "less. Keep 0 for thin, lacy shapes (branches, sea fans) whose silhouette the simplification breaks. " +
                 "Needs 'Generate Mesh LODs' and 'Read/Write' in the model's import settings.")]
        [Range(0, 6)] public int shadowLod;
        [Tooltip("Level of detail of the model drawn on screen (0 = full model). For small, numerous colonies whose " +
                 "detail does not show. Needs 'Generate Mesh LODs' and 'Read/Write' in the model's import settings.")]
        [Range(0, 6)] public int meshLod;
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

        [Header("Growing on objects")]
        [Tooltip("Objects the reef also grows on, like an old wreck colonised by corals: their surface is sampled like the " +
                 "enclave's (the keep-clear list does not apply to them). Their model needs Read/Write enabled.")]
        [SerializeField] MeshFilter[] growOn = Array.Empty<MeshFilter>();
        [Tooltip("Corals on those objects (colonies per 100 m², where conditions are ideal). Algae use the walls' share.")]
        [SerializeField, Range(0f, 100f)] float objectCoralDensity = 60f;

        [Header("Anemone patches")]
        [Tooltip("Smaller clones budded around each inhabited anemone (min, max): bubble-tip anemones clone themselves " +
                 "into tight patches, which makes them stand out on the rock.")]
        [SerializeField] Vector2Int clonesPerAnemone = new Vector2Int(2, 4);
        [Tooltip("How far from its anemone a clone grows (m).")]
        [SerializeField, Min(0.2f)] float clonePatchRadius = 0.8f;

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
        readonly Dictionary<GeneratedShape, Mesh> generatedMeshes = new Dictionary<GeneratedShape, Mesh>();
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
        /// <summary>Algae density (tufts per 100 m², on the floor; the walls get <c>wallAlgaeShare</c> of it).</summary>
        public float AlgaeDensity { get => algaeDensity; set { algaeDensity = value; dirty = true; } }
        /// <summary>Seed of the random placement: the same seed always grows the same reef.</summary>
        public int Seed { get => seed; set { seed = value; dirty = true; } }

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
            foreach (var m in lodCopies.Values)
                if (m != null && m.hideFlags == HideFlags.DontSave) { if (Application.isPlaying) Destroy(m); else DestroyImmediate(m); }
            lodCopies.Clear();
            placed.Clear();
            placedBounds.Clear();
            anemones.Clear();
            anemoneSurfaces.Clear();
            AnemoneVersion++;
            Version++;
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

        void Update() => EnsureBuilt();

        /// <summary>
        /// Grows the reef now if anything it depends on changed (its settings, the enclave, the number of anemones the
        /// fish need). Called every frame, and by the fish simulation before it reads <see cref="Anemones"/>.
        /// </summary>
        public void EnsureBuilt()
        {
            var e = Enclave;
            if (e == null || e.Mesh == null) return;
            if (dirty || builtVersion != e.Version || builtAnemonesNeeded != AnemonesNeeded()) Build(e);
        }

        readonly List<Vector4> anemones = new List<Vector4>();
        readonly List<Vector4> anemoneSurfaces = new List<Vector4>();
        int builtAnemonesNeeded = -1;

        /// <summary>The anemones grown for fish to live in: xyz = the top of the anemone (world), w = its radius (m).</summary>
        public IReadOnlyList<Vector4> Anemones => anemones;
        /// <summary>
        /// The surface each anemone of <see cref="Anemones"/> stands on, as a plane: xyz = its normal (pointing into the
        /// water), w = the plane's offset (dot(normal, point)). The water side is dot(normal, p) > w.
        /// </summary>
        public IReadOnlyList<Vector4> AnemoneSurfaces => anemoneSurfaces;
        /// <summary>Increases every time the anemones are regrown, so the fish can find their new homes.</summary>
        public int AnemoneVersion { get; private set; }
        /// <summary>Increases every time the reef is regrown (or cleared), so what depends on it can follow.</summary>
        public int Version { get; private set; }

        /// <summary>Every coral colony as a bounding sphere (xyz = centre, w = radius, world space), for the fish to swim around.</summary>
        public void GetCoralSpheres(List<Vector4> spheres)
        {
            spheres.Clear();
            for (int s = 0; s < placed.Count && s < species.Count; s++)
            {
                if (species[s].kind != ReefKind.Coral || species[s].material == null) continue;
                var mesh = MeshOf(species[s]);
                if (mesh == null) continue;
                var b = mesh.bounds;
                float radius = Mathf.Max(b.extents.x, Mathf.Max(b.extents.y, b.extents.z));
                foreach (var m in placed[s])
                {
                    var c = m.MultiplyPoint3x4(b.center);
                    spheres.Add(new Vector4(c.x, c.y, c.z, radius * m.GetColumn(0).magnitude));
                }
            }
        }

        /// <summary>One anemone per group of fish living in anemones, over every enabled school.</summary>
        static int AnemonesNeeded()
        {
            int needed = 0;
            // Schools only register while playing; in edit mode, look them up so the anemones show while editing too.
            IEnumerable<SeaSim.Fish.FishSchool> schools = Application.isPlaying
                ? SeaSim.Fish.FishSchool.Active
                : FindObjectsByType<SeaSim.Fish.FishSchool>(FindObjectsInactive.Exclude);
            foreach (var school in schools)
                if (school != null && school.isActiveAndEnabled && school.Species != null)
                    needed += school.Species.AnemoneGroups(school.FishCountSetting);
            return needed;
        }

        /// <summary>The mesh drawn on screen for a species.</summary>
        Mesh MeshOf(ReefSpecies s)
        {
            if (s.generatedShape != GeneratedShape.None)
            {
                if (!generatedMeshes.TryGetValue(s.generatedShape, out var m) || m == null)
                    generatedMeshes[s.generatedShape] = m = ReefMeshBuilder.Build(s.generatedShape, seed);
                return m;
            }
            // A model imported with mesh LODs stores every level's triangles one after the other in its submesh: drawn
            // as is, all levels would show at once. Draw a copy holding only the full level.
            if (s.mesh == null || s.mesh.lodCount <= 1) return s.mesh;
            return LodCopy(s.mesh, math.clamp(s.meshLod, 0, s.mesh.lodCount - 1)) ?? s.mesh;
        }

        /// <summary>The simplified mesh drawn into the shadow maps for a species, or null to cast with the full one.</summary>
        Mesh ShadowMeshOf(ReefSpecies s)
        {
            if (!useShadowLods || s.generatedShape != GeneratedShape.None || s.mesh == null || s.shadowLod <= 0) return null;
            if (s.mesh.lodCount <= 1) return null;
            return LodCopy(s.mesh, math.min(s.shadowLod, s.mesh.lodCount - 1));
        }

        readonly Dictionary<(Mesh, int), Mesh> lodCopies = new Dictionary<(Mesh, int), Mesh>();

        /// <summary>
        /// One level of detail of a model, as a mesh of its own (cached). All levels share the model's vertices, so the
        /// copy lands exactly where the full model does; its triangles are reordered for the GPU's vertex cache.
        /// Null when the model is not readable (then the model itself is used).
        /// </summary>
        Mesh LodCopy(Mesh source, int lod)
        {
            if (lodCopies.TryGetValue((source, lod), out var copy) && copy != null) return copy;
            if (!source.isReadable) return lod == 0 ? source : null;
            copy = new Mesh { name = source.name + " LOD" + lod, hideFlags = HideFlags.DontSave, indexFormat = source.indexFormat };
            copy.SetVertices(source.vertices);
            copy.SetNormals(source.normals);
            copy.SetTangents(source.tangents);
            copy.SetUVs(0, source.uv);
            var triangles = new List<int>();
            for (int s = 0; s < source.subMeshCount; s++) triangles.AddRange(source.GetIndices(s, lod, true));
            copy.SetTriangles(triangles, 0);
            copy.OptimizeIndexBuffers();
            copy.RecalculateBounds();
            lodCopies[(source, lod)] = copy;
            return copy;
        }

        [Tooltip("Draw each species' simplified model into the shadow maps (see each species' Shadow Lod).")]
        [SerializeField] bool useShadowLods = true;

        /// <summary>Whether simplified models are used for shadows (e.g. switched off by the benchmark to compare).</summary>
        public bool UseShadowLods { get => useShadowLods; set => useShadowLods = value; }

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

        /// <summary>
        /// The surface of the objects the reef grows on (world space), merged into one set of triangles. Objects whose
        /// model is not readable are skipped with a warning. The arrays are temporary: dispose them after growing.
        /// </summary>
        void BuildObjectSurface(out NativeArray<float3> vertices, out NativeArray<float> cavity, out NativeArray<int> indices,
                                out Surface surface)
        {
            var allVertices = new List<float3>();
            var allIndices = new List<int>();
            foreach (var filter in growOn)
            {
                var mesh = filter != null ? filter.sharedMesh : null;
                if (mesh == null) continue;
                if (!mesh.isReadable)
                {
                    Debug.LogWarning($"{name}: {filter.name}'s model is not readable, nothing grows on it (enable Read/Write).", filter);
                    continue;
                }
                var toWorld = filter.transform.localToWorldMatrix;
                int first = allVertices.Count;
                foreach (var v in mesh.vertices) allVertices.Add(toWorld.MultiplyPoint3x4(v));
                for (int s = 0; s < mesh.subMeshCount; s++)
                    foreach (int i in mesh.GetIndices(s, 0, true)) allIndices.Add(first + i);
            }
            vertices = new NativeArray<float3>(allVertices.ToArray(), Allocator.TempJob);
            cavity = new NativeArray<float>(math.max(1, allVertices.Count), Allocator.TempJob);
            indices = new NativeArray<int>(allIndices.ToArray(), Allocator.TempJob);

            var triangles = new List<int>();
            var cumulative = new List<float>();
            float sum = 0f;
            for (int t = 0; t < allIndices.Count; t += 3)
            {
                float3 a = allVertices[allIndices[t]], b = allVertices[allIndices[t + 1]], c = allVertices[allIndices[t + 2]];
                float area = 0.5f * math.length(math.cross(b - a, c - a));
                if (area < 1e-6f) continue;
                sum += area;
                triangles.Add(t);
                cumulative.Add(sum);
            }
            surface = new Surface
            {
                triangles = new NativeArray<int>(triangles.ToArray(), Allocator.TempJob),
                cumulativeArea = new NativeArray<float>(cumulative.ToArray(), Allocator.TempJob),
            };
        }

        void Build(FishEnclave e)
        {
            float startTime = Time.realtimeSinceStartup;
            dirty = false;
            builtVersion = e.Version;
            placed.Clear();
            placedBounds.Clear();
            anemones.Clear();
            anemoneSurfaces.Clear();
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
                    rockOnly = sp.rockOnly ? 1 : 0,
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

            BuildObjectSurface(out var objectVertices, out var objectCavity, out var objectIndices, out var objectSurface);

            // Inhabited anemones placed so far, and how many clones each still takes (see ReefKind.AnemoneClone).
            var homeSpots = new List<float3>();
            var homeGrid = new Dictionary<int3, List<int>>();
            var cloneRoom = new List<int>();
            var cloneRng = new Unity.Mathematics.Random((uint)(seed * 104729 + 5));

            // target >= 0: stop once that many colonies are placed (anemones: exactly one per group of clownfish).
            int Grow(ReefKind kind, ReefSurface surfaceKind, Surface surface, float density, int target = -1)
            {
                bool clones = kind == ReefKind.AnemoneClone;
                int count = target >= 0
                    ? math.min(target * (clones ? 200 : 40), MaxCandidatesPerPass)
                    : (int)math.min(density / 100f * surface.Area, MaxCandidatesPerPass);
                if (surface.Area <= 0f) count = 0;
                if (count <= 0) return 0;
                var candidates = new NativeArray<ReefCandidate>(count, Allocator.TempJob);
                var s = settings;
                s.kind = (int)kind;
                s.surface = (int)surfaceKind;
                bool onObjects = surfaceKind == ReefSurface.Objects;
                if (onObjects) s.rockIndexCount = 0; // no cavity data on objects
                new ReefGrowJob
                {
                    vertices = onObjects ? objectVertices : surfaceVertices,
                    cavity = onObjects ? objectCavity : surfaceCavity,
                    indices = onObjects ? objectIndices : surfaceIndices,
                    cumulativeArea = surface.cumulativeArea, triangles = surface.triangles,
                    species = rules, settings = s, candidates = candidates,
                }.Schedule(count, 128).Complete();

                int noSpecies = 0, unfavourable = 0, inSwim = 0, cleared = 0, crowded = 0, kept = 0;
                for (int i = 0; i < count && (target < 0 || kept < target); i++)
                {
                    var c = candidates[i];
                    if (c.species == ReefCandidate.NoSpecies) { noSpecies++; continue; }
                    if (c.species == ReefCandidate.Unfavourable) { unfavourable++; continue; }
                    if (c.species == ReefCandidate.InSwimVolume) { inSwim++; continue; }
                    if (!onObjects && InsideKeepClear(c.position)) { cleared++; continue; }
                    // A clone only grows next to an inhabited anemone that still has room for one.
                    int home = clones ? NearestHomeWithRoom(c.position) : -1;
                    if (clones && home < 0) { unfavourable++; continue; }
                    // Algae may grow among each other, but not through a coral or an anemone.
                    bool solid = kind != ReefKind.Algae;
                    if (Crowded(corals, c.position, solid ? c.radius : 0.05f)) { crowded++; continue; }
                    if (solid) AddNeighbour(corals, c.position, c.radius);
                    matrices[c.species].Add(c.matrix);
                    kept++;
                    if (clones) cloneRoom[home]--;
                    if (kind == ReefKind.Anemone)
                    {
                        // A home for the fish: the top of the anemone, its radius, and the surface it stands on.
                        var b = meshes[c.species].bounds;
                        var m = (Matrix4x4)c.matrix;
                        var top = m.MultiplyPoint3x4(new Vector3(0f, b.max.y * 0.85f, 0f));
                        anemones.Add(new Vector4(top.x, top.y, top.z, math.max(b.extents.x, b.extents.z) * m.GetColumn(0).magnitude));
                        anemoneSurfaces.Add(new Vector4(c.surfaceNormal.x, c.surfaceNormal.y, c.surfaceNormal.z,
                                                        math.dot(c.surfaceNormal, c.surfacePoint)));
                        // Each inhabited anemone buds a few clones around itself.
                        int index = homeSpots.Count;
                        homeSpots.Add(c.position);
                        cloneRoom.Add(cloneRng.NextInt(clonesPerAnemone.x, clonesPerAnemone.y + 1));
                        int3 cell = (int3)math.floor(c.position / clonePatchRadius);
                        if (!homeGrid.TryGetValue(cell, out var list)) homeGrid[cell] = list = new List<int>();
                        list.Add(index);
                    }
                }
                candidates.Dispose();

                int NearestHomeWithRoom(float3 p)
                {
                    int3 cell = (int3)math.floor(p / clonePatchRadius);
                    int best = -1;
                    float bestSq = clonePatchRadius * clonePatchRadius;
                    for (int x = -1; x <= 1; x++)
                    for (int y = -1; y <= 1; y++)
                    for (int z = -1; z <= 1; z++)
                    {
                        if (!homeGrid.TryGetValue(cell + new int3(x, y, z), out var list)) continue;
                        foreach (int h in list)
                        {
                            float d = math.distancesq(homeSpots[h], p);
                            if (d < bestSq && cloneRoom[h] > 0) { bestSq = d; best = h; }
                        }
                    }
                    return best;
                }

                report.AppendLine($"{kind} on {surfaceKind} ({surface.Area:0} m²): {count} spots, {noSpecies} no species for " +
                                  $"the slope, {unfavourable} unfavourable, {inSwim} in the swimming volume, {cleared} keep-clear, " +
                                  $"{crowded} crowded, {kept} placed" + (target >= 0 ? $" of {target} needed" : ""));
                return kept;
            }

            Grow(ReefKind.Coral, ReefSurface.Floor, floorSurface, floorCoralDensity);
            Grow(ReefKind.Coral, ReefSurface.Walls, wallSurface, wallCoralDensity);
            // Anemones after the corals (they settle in the gaps) and before the algae (which keep clear of them).
            int anemonesNeeded = AnemonesNeeded();
            // On the floor first (closest to the fish), then the walls for those that found no room there.
            if (anemonesNeeded > 0)
            {
                int onFloor = Grow(ReefKind.Anemone, ReefSurface.Floor, floorSurface, 0f, anemonesNeeded);
                if (onFloor < anemonesNeeded) Grow(ReefKind.Anemone, ReefSurface.Walls, wallSurface, 0f, anemonesNeeded - onFloor);
                // Then the patch of clones around each of them.
                int clonesWanted = 0;
                foreach (int room in cloneRoom) clonesWanted += room;
                int clonesOnFloor = Grow(ReefKind.AnemoneClone, ReefSurface.Floor, floorSurface, 0f, clonesWanted);
                if (clonesOnFloor < clonesWanted) Grow(ReefKind.AnemoneClone, ReefSurface.Walls, wallSurface, 0f, clonesWanted - clonesOnFloor);
            }
            builtAnemonesNeeded = anemonesNeeded;
            Grow(ReefKind.Algae, ReefSurface.Floor, floorSurface, algaeDensity);
            Grow(ReefKind.Algae, ReefSurface.Walls, wallSurface, algaeDensity * wallAlgaeShare);
            if (objectSurface.Area > 0f)
            {
                Grow(ReefKind.Coral, ReefSurface.Objects, objectSurface, objectCoralDensity);
                Grow(ReefKind.Algae, ReefSurface.Objects, objectSurface, algaeDensity * wallAlgaeShare);
            }
            rules.Dispose();
            objectVertices.Dispose();
            objectCavity.Dispose();
            objectIndices.Dispose();
            objectSurface.Dispose();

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

            AnemoneVersion++;
            Version++;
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
                // With a simplified shadow model, the full model is drawn on screen only and the light one in the
                // shadow maps only, from the same instance matrices.
                var shadowMesh = sp.castShadows ? ShadowMeshOf(sp) : null;
                var rp = new RenderParams(sp.material)
                {
                    camera = camera,
                    worldBounds = placedBounds[s],
                    shadowCastingMode = sp.castShadows && shadowMesh == null ? ShadowCastingMode.On : ShadowCastingMode.Off,
                    receiveShadows = true,
                    layer = gameObject.layer,
                };
                for (int first = 0; first < matrices.Length; first += MaxInstancesPerDraw)
                    Graphics.RenderMeshInstanced(rp, mesh, 0, matrices, math.min(MaxInstancesPerDraw, matrices.Length - first), first);
                if (shadowMesh == null) continue;
                rp.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
                for (int first = 0; first < matrices.Length; first += MaxInstancesPerDraw)
                    Graphics.RenderMeshInstanced(rp, shadowMesh, 0, matrices, math.min(MaxInstancesPerDraw, matrices.Length - first), first);
            }
        }
    }
}
