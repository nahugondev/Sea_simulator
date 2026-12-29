using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using SeaSim.Environment;
using UnityEngine;
using UnityEngine.Rendering;

namespace SeaSim.Fish
{
    /// <summary>
    /// Runs every fish of every <see cref="FishSchool"/> in one shared simulation, so fish of different species
    /// see each other: bodies never overlap whatever the species, schools only form within a species, schools of
    /// different species avoid each other, and alarm spreads across species.
    ///
    /// Data layout: all fish live in the same arrays. Each school owns a contiguous range [start, start + count),
    /// so its fish can be rendered with its own mesh and material in a few instanced draws. Each fish stores its
    /// species index (settings read by the jobs).
    /// Adding a species needs no code: create a <see cref="FishSpecies"/> asset and a <see cref="FishSchool"/>.
    ///
    /// Every fish swims in one volume, defined in a single place: the scene's <see cref="FishEnclave"/>.
    /// A FishSimulation is created automatically by the first FishSchool if the scene has none.
    /// </summary>
    [DefaultExecutionOrder(-10)]
    public class FishSimulation : MonoBehaviour
    {
        [Header("Swimming volume")]
        [Tooltip("The enclave whose swimming volume every fish shares. Found automatically when left empty.")]
        [SerializeField] FishEnclave enclave;
        [Tooltip("Depth (m) of the band inside the volume's edges where fish start turning back.")]
        [SerializeField, Min(0.1f)] float volumeMargin = 4f;

        [Header("Rock, sand, wreck and corals (when the enclave has a SwimSpace)")]
        [Tooltip("Distance (m) from the rock, the sand, the wreck and the corals at which fish start turning away. " +
                 "Without a SwimSpace, fish keep to the swimming volume instead.")]
        [SerializeField, Min(0.1f)] float obstacleAvoidance = 2.5f;
        [Tooltip("Closest a fish comes to them, in body lengths (from its centre to the surface).")]
        [SerializeField, Min(0.1f)] float obstacleClearance = 1f;
        [Tooltip("How far ahead a fish looks for them, in seconds at its current speed, so it turns before reaching them.")]
        [SerializeField, Range(0f, 2f)] float lookAhead = 0.6f;

        [Header("Light inside schools")]
        [Tooltip("Share of the sunlight each fish in the cone above another one blocks. Light that crosses several " +
                 "layers of bodies is filtered several times, so the core and underside of a dense school get darker.")]
        [SerializeField, Range(0f, 0.5f)] float schoolOpacity = 0.06f;
        [Tooltip("Width of the cone, toward the sun, in which fish shade each other (tangent of its half-angle: 1 = 45°).")]
        [SerializeField, Range(0.2f, 2f)] float shadeConeWidth = 1f;
        [Tooltip("How fast a fish's light follows its position in the school (1/s).")]
        [SerializeField, Min(0.1f)] float lightResponse = 3f;
        [Tooltip("Darkest a fish can get inside a school (fraction of full light).")]
        [SerializeField, Range(0f, 1f)] float minimumLight = 0.4f;

        [Header("Rendering")]
        [Tooltip("Level of detail of the mesh drawn into the shadow maps (0 = full model). In a shadow map a fish covers " +
                 "a few texels and only its silhouette matters, so a simplified mesh casts the same shadow for a fraction " +
                 "of the cost; the full model is still drawn on screen. Needs 'Generate Mesh LODs' in the model's import " +
                 "settings, otherwise the full model is used.")]
        [SerializeField, Range(0, 4)] int shadowLod = 2;

        bool missingEnclaveWarned;
        Bounds drawBounds;

        const int MaxInstancesPerDraw = 1023;
        const int MaxGridCells = 4_000_000;
        /// <summary>
        /// Grid cells per body reach (1 = 3x3x3 search). Measured: 2 (5x5x5 search with smaller cells) barely reduces
        /// the steering cost while the counting sort over 8x more cells costs more, so 1 is faster at every fish count.
        /// </summary>
        const int ReachCells = 1;
        /// <summary>
        /// Radius of each spawn cluster, in body lengths of the species: every species starts at about the same
        /// density relative to its size (~2.5 BL between neighbours), so small fish do not start scattered.
        /// </summary>
        const float SpawnRadiusBL = 10f;
        static readonly int SwimStateId = Shader.PropertyToID("_FishSwimState");
        static readonly int InstanceOffsetId = Shader.PropertyToID("_FishInstanceOffset");

        static FishSimulation instance;

        // Domain reload is off when entering Play Mode, so statics survive from one session to the next: reset them.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() => instance = null;

        /// <summary>The scene's simulation, created on demand.</summary>
        public static FishSimulation Instance
        {
            get
            {
                if (instance != null) return instance;
                instance = FindAnyObjectByType<FishSimulation>();
                if (instance == null) instance = new GameObject(nameof(FishSimulation)).AddComponent<FishSimulation>();
                return instance;
            }
        }

        readonly List<FishSchool> schools = new List<FishSchool>();
        readonly List<FishSpecies> speciesList = new List<FishSpecies>();
        readonly Dictionary<FishSpecies, Mesh> meshes = new Dictionary<FishSpecies, Mesh>();
        // Simplified mesh drawn only into the shadow maps (null when the model has no levels of detail).
        readonly Dictionary<FishSpecies, Mesh> shadowMeshes = new Dictionary<FishSpecies, Mesh>();
        int shadowMeshesLod = -1;
        readonly List<MaterialPropertyBlock[]> schoolBatchProperties = new List<MaterialPropertyBlock[]>();
        bool dirty = true;
        int fishCount;

        // Per fish (original index)
        NativeArray<float3> positions, velocities, desiredDirections, corrections;
        NativeArray<float> scales, cruiseSpeeds, desiredSpeeds, panic, newPanic, light, newLight;
        NativeArray<float2> temperament; // x = nervousness (0..1), y = vigor (thrust multiplier, > 1 for young fish)
        NativeArray<int> fishSpecies;
        NativeArray<byte> beating;
        NativeArray<float4> swimStates;
        // Home of the fish that live in anemones: xyz = top of its anemone, w = how far it ventures (0 = no home).
        NativeArray<float4> homes;
        // The rock or sand under that anemone, as a plane: xyz = normal (into the water), w = offset. Fish stay on its water side.
        NativeArray<float4> homePlanes;
        // Lower bound of each fish's distance to the rock, sand, wreck and corals, so the field is read only near them.
        NativeArray<float> surfaceDistance;
        int surfaceDistanceVersion = -1; // the field it was read from (reset to 0 when it changes or fish are moved)
        NativeArray<Matrix4x4> matrices;
        // Sorted spatial grid (see GridLayout): fish sorted by cell, with contiguous copies of their data.
        NativeArray<int> fishCell, order, cellStart, cellCursor;
        NativeArray<float3> sortedPositions, sortedVelocities;
        NativeArray<float> sortedScales, sortedPanic, sortedLight;
        NativeArray<int> sortedSpecies;
        // Per species
        NativeArray<SpeciesData> speciesData;

        GraphicsBuffer swimBuffer;
        // A rebuild replaces the swim buffer, but draws already queued this frame (e.g. by the editor's Scene view)
        // may still reference the old one: it is released one frame later.
        GraphicsBuffer retiredSwimBuffer;
        int retiredFrame;
        JobHandle handle;
        double scheduleTime;

        /// <summary>
        /// Wall-clock time (ms) between scheduling the simulation jobs (Update) and their completion (LateUpdate).
        /// It equals the simulation cost when the main thread has little else to do, e.g. in the benchmark scene.
        /// </summary>
        public float LastSimulationMilliseconds { get; private set; }
        public int FishCount => fishCount;
        public int SpeciesCount => speciesList.Count;

        /// <summary>Level of detail of the mesh drawn into the shadow maps (0 = full model). Can be changed at runtime.</summary>
        public int ShadowLod { get => shadowLod; set => shadowLod = value; }

        float schoolingScale = 1f;
        /// <summary>
        /// Multiplies every species' cohesion and alignment (1 = as set on each species): above 1, schools stay tighter
        /// and move as one; below 1, fish wander apart.
        /// </summary>
        public float SchoolingScale { get => schoolingScale; set => schoolingScale = Mathf.Max(0f, value); }
        /// <summary>Distance (m) from the rock, the sand, the wreck and the corals at which fish start turning away.</summary>
        public float ObstacleAvoidance { get => obstacleAvoidance; set => obstacleAvoidance = Mathf.Max(0.1f, value); }

        /// <summary>
        /// The species' shadow mesh (built on first use, rebuilt when <see cref="ShadowLod"/> changes, e.g. in the
        /// Inspector), or null when its model has no levels of detail.
        /// </summary>
        Mesh ShadowMesh(FishSpecies species)
        {
            if (shadowMeshesLod != shadowLod)
            {
                foreach (var old in shadowMeshes.Values) if (old != null) Destroy(old);
                shadowMeshes.Clear();
                shadowMeshesLod = shadowLod;
            }
            if (shadowMeshes.TryGetValue(species, out var mesh)) return mesh;
            bool hasLods = shadowLod > 0 && FishMeshBuilder.LodCount(species.model) > 1;
            mesh = hasLods ? FishMeshBuilder.Build(species, shadowLod) : null;
            shadowMeshes[species] = mesh;
            return mesh;
        }
        public float VolumeMargin => volumeMargin;

        /// <summary>The enclave fish swim in (the one assigned, otherwise the scene's), or null if there is none.</summary>
        public FishEnclave Enclave
        {
            get
            {
                if (enclave == null && FishEnclave.Active.Count > 0) enclave = FishEnclave.Active[0];
                return enclave;
            }
        }

        SeaSim.Environment.SwimSpace swimSpace;
        NativeArray<float> noField; // stands in for the field when there is none (jobs need a created array)

        /// <summary>
        /// The distance field of the rock, sand, wreck and corals, from the enclave's <see cref="SeaSim.Environment.SwimSpace"/>
        /// (built if needed). When there is none, a stand-in that is never read, and false.
        /// </summary>
        bool TryGetField(out SeaSim.Environment.DistanceField field)
        {
            var e = Enclave;
            if (swimSpace == null || swimSpace.gameObject != e.gameObject) swimSpace = e.GetComponent<SeaSim.Environment.SwimSpace>();
            if (swimSpace != null && swimSpace.isActiveAndEnabled && swimSpace.TryGetField(out field)) return true;
            if (!noField.IsCreated) noField = new NativeArray<float>(8, Allocator.Persistent);
            field = new SeaSim.Environment.DistanceField { distances = noField, dims = new int3(2), cellSize = 1f, invCellSize = 1f };
            return false;
        }

        /// <summary>The swimming volume shared by every fish (world space). False when the scene has no enclave.</summary>
        public bool TryGetSwimVolume(out Bounds volume)
        {
            var e = Enclave;
            volume = e != null ? e.SwimVolume : default;
            return e != null;
        }

        internal void Register(FishSchool school)
        {
            if (!schools.Contains(school)) schools.Add(school);
            dirty = true;
        }

        internal void Unregister(FishSchool school)
        {
            if (schools.Remove(school)) dirty = true;
        }

        internal void MarkDirty() => dirty = true;

        internal NativeArray<float3>.ReadOnly GetPositions(int start, int count) => Slice(positions, start, count);
        internal NativeArray<float3>.ReadOnly GetVelocities(int start, int count) => Slice(velocities, start, count);
        internal NativeArray<float>.ReadOnly GetPanic(int start, int count) => Slice(panic, start, count);
        internal NativeArray<float>.ReadOnly GetLight(int start, int count) => Slice(light, start, count);
        internal NativeArray<float>.ReadOnly GetLengths(int start, int count) => Slice(scales, start, count);
        /// <summary>Homes of the fish living in anemones (xyz = top of the anemone, w = range; 0 = no home).</summary>
        internal NativeArray<float4>.ReadOnly GetHomes(int start, int count) => Slice(homes, start, count);
        /// <summary>The surface under each fish's anemone (xyz = normal into the water, w = plane offset).</summary>
        internal NativeArray<float4>.ReadOnly GetHomePlanes(int start, int count) => Slice(homePlanes, start, count);

        NativeArray<T>.ReadOnly Slice<T>(NativeArray<T> array, int start, int count) where T : unmanaged
        {
            handle.Complete();
            if (!array.IsCreated || count <= 0 || start + count > array.Length)
                return new NativeArray<T>(0, Allocator.Temp).AsReadOnly(); // nothing simulated yet
            return array.GetSubArray(start, count).AsReadOnly();
        }

        void OnEnable()
        {
            if (instance == null) instance = this;
            dirty = true; // arrays are (re)built on the next Update
        }

        void OnDisable()
        {
            handle.Complete();
            DisposeFish();
            if (noField.IsCreated) noField.Dispose();
            retiredSwimBuffer?.Release();
            retiredSwimBuffer = null;
            foreach (var mesh in meshes.Values) if (mesh != null) Destroy(mesh);
            meshes.Clear();
            foreach (var mesh in shadowMeshes.Values) if (mesh != null) Destroy(mesh);
            shadowMeshes.Clear();
            if (instance == this) instance = null;
        }

        void Update()
        {
            if (!TryGetSwimVolume(out var swimVolume))
            {
                if (!missingEnclaveWarned) Debug.LogWarning("FishSimulation: the scene has no FishEnclave, so fish have no swimming volume and are not simulated.", this);
                missingEnclaveWarned = true;
                return;
            }
            missingEnclaveWarned = false;

            foreach (var school in schools) if (school.NeedsRebuild) dirty = true;
            if (dirty) Rebuild(swimVolume);
            if (fishCount == 0) return;
            AssignHomes();

            scheduleTime = Time.realtimeSinceStartupAsDouble;
            float dt = math.min(Time.deltaTime, 1f / 30f);

            // Settings are re-read every frame so species and volumes can be tweaked live in Play Mode.
            float reach = 0.05f;
            for (int s = 0; s < speciesList.Count; s++)
            {
                var sp = speciesList[s];
                var data = sp.ToData();
                // How tightly fish keep together, for every species at once (e.g. from the in-game menu).
                data.boids.cohesionWeight *= schoolingScale;
                data.boids.alignmentWeight *= schoolingScale;
                speciesData[s] = data;
                // Body reach = largest distance at which two bodies can interact.
                float maxLength = sp.MaxLength;
                reach = math.max(reach, maxLength * (1f + 2f * sp.schooling.bodyRadius * math.max(1f, sp.schooling.bodyHeightRatio) + sp.schooling.personalSpace));
            }
            // The water fish swim in: all of the enclave's (up to the top of the volume) when it has a distance field.
            handle.Complete(); // last frame's jobs read the field, which may be rebuilt now
            Bounds water = swimVolume;
            bool hasField = TryGetField(out var field);
            if (hasField) water = swimSpace.WaterBounds;
            // The distances kept by the fish hold only for the field they were read from.
            int fieldVersion = hasField ? swimSpace.Version : -1;
            if (fieldVersion != surfaceDistanceVersion)
            {
                for (int i = 0; i < surfaceDistance.Length; i++) surfaceDistance[i] = 0f;
                surfaceDistanceVersion = fieldVersion;
            }
            drawBounds = new Bounds(water.center, water.size + Vector3.one * 2f);
            // Fish living in anemones may be outside the volume, around their homes: draw them there too.
            if (homeBounds.size != Vector3.zero) drawBounds.Encapsulate(homeBounds);
            var schoolLightData = new SchoolLightData
            {
                sunDirection = SunDirection(),
                opacity = schoolOpacity,
                coneWidth = shadeConeWidth,
                response = lightResponse,
                minimum = minimumLight,
            };
            var volumeData = new SwimVolumeData
            {
                center = swimVolume.center, extents = swimVolume.extents, margin = volumeMargin,
                useField = hasField ? 1 : 0, outerMin = water.min, outerMax = water.max,
                avoidance = obstacleAvoidance, clearance = obstacleClearance, lookAhead = lookAhead,
            };

            var layout = GridLayout.Create(water.center, water.size, reach / ReachCells, MaxGridCells);
            int nearCells = (int)math.ceil(reach * layout.invCellSize - 1e-4f);
            if (!cellStart.IsCreated || cellCursor.Length != layout.CellCount)
            {
                if (cellStart.IsCreated) cellStart.Dispose();
                if (cellCursor.IsCreated) cellCursor.Dispose();
                cellStart = new NativeArray<int>(layout.CellCount + 1, Allocator.Persistent);
                cellCursor = new NativeArray<int>(layout.CellCount, Allocator.Persistent);
            }

            // Predators known this frame (their positions were updated last LateUpdate).
            var predatorList = FishPredator.Active;
            var predators = new NativeArray<PredatorState>(predatorList.Count, Allocator.TempJob);
            for (int p = 0; p < predatorList.Count; p++) predators[p] = predatorList[p].State;

            // Sort the fish by grid cell: cell index (parallel) -> counting sort (single) -> gather (parallel).
            var cellJob = new CellIndexJob { positions = positions, fishCell = fishCell, layout = layout }.Schedule(fishCount, 256);
            var sortJob = new CountingSortJob { fishCell = fishCell, cellStart = cellStart, cellCursor = cellCursor, order = order }.Schedule(cellJob);
            var gatherJob = new GatherSortedJob
            {
                order = order,
                positions = positions,
                velocities = velocities,
                scales = scales,
                panic = panic,
                light = light,
                species = fishSpecies,
                sortedPositions = sortedPositions,
                sortedVelocities = sortedVelocities,
                sortedScales = sortedScales,
                sortedPanic = sortedPanic,
                sortedSpecies = sortedSpecies,
                sortedLight = sortedLight,
            }.Schedule(fishCount, 256, sortJob);

            var steerJob = new SteerJob
            {
                order = order,
                cellStart = cellStart,
                sortedPositions = sortedPositions,
                sortedVelocities = sortedVelocities,
                sortedScales = sortedScales,
                sortedPanic = sortedPanic,
                sortedSpecies = sortedSpecies,
                sortedLight = sortedLight,
                cruiseSpeeds = cruiseSpeeds,
                temperament = temperament,
                homes = homes,
                homePlanes = homePlanes,
                surfaceDistance = surfaceDistance,
                species = speciesData,
                volume = volumeData,
                field = field,
                predators = predators,
                desiredDirections = desiredDirections,
                desiredSpeeds = desiredSpeeds,
                corrections = corrections,
                newPanic = newPanic,
                newLight = newLight,
                schoolLight = schoolLightData,
                layout = layout,
                nearCells = nearCells,
                time = Time.time,
                deltaTime = dt,
            }.Schedule(fishCount, 32, gatherJob);
            predators.Dispose(steerJob);

            handle = new MotionJob
            {
                positions = positions,
                velocities = velocities,
                beating = beating,
                swimStates = swimStates,
                desiredDirections = desiredDirections,
                desiredSpeeds = desiredSpeeds,
                corrections = corrections,
                scales = scales,
                panic = newPanic,
                light = newLight,
                temperament = temperament,
                fishSpecies = fishSpecies,
                homes = homes,
                homePlanes = homePlanes,
                surfaceDistance = surfaceDistance,
                volume = volumeData,
                field = field,
                species = speciesData,
                matrices = matrices,
                deltaTime = dt,
            }.Schedule(fishCount, 64, steerJob);
            // The swimming space must not change the field while these jobs read it (see SwimSpace.AddReader).
            if (hasField) swimSpace.AddReader(handle);

            // Let the jobs run on worker threads while the main thread does other work.
            JobHandle.ScheduleBatchedJobs();
        }

        /// <summary>Direction toward the sun (the scene's main directional light), straight up without one.</summary>
        static float3 SunDirection()
        {
            var sun = RenderSettings.sun;
            return sun != null ? -(float3)sun.transform.forward : new float3(0f, 1f, 0f);
        }

        void LateUpdate()
        {
            if (retiredSwimBuffer != null && Time.frameCount > retiredFrame)
            {
                retiredSwimBuffer.Release();
                retiredSwimBuffer = null;
            }
            if (fishCount == 0) return;
            handle.Complete();
            LastSimulationMilliseconds = (float)((Time.realtimeSinceStartupAsDouble - scheduleTime) * 1000.0);
            // The panic computed this frame becomes the input of the next one.
            (panic, newPanic) = (newPanic, panic);
            (light, newLight) = (newLight, light);

            swimBuffer.SetData(swimStates);
            for (int p = 0; p < schools.Count; p++)
            {
                var school = schools[p];
                var material = school.Species.material;
                if (material == null || school.FishCount == 0) continue;
                if (!meshes.TryGetValue(school.Species, out var mesh) || mesh == null) continue;
                // With a simplified shadow mesh, the full mesh is drawn on screen only and the light one in shadows only.
                var shadowMesh = ShadowMesh(school.Species);
                bool splitShadows = shadowMesh != null && school.CastShadows != ShadowCastingMode.Off;
                var batches = schoolBatchProperties[p];
                for (int b = 0; b < batches.Length; b++)
                {
                    int first = school.StartIndex + b * MaxInstancesPerDraw;
                    int count = math.min(MaxInstancesPerDraw, school.StartIndex + school.FishCount - first);
                    var rp = new RenderParams(material)
                    {
                        worldBounds = drawBounds,
                        shadowCastingMode = splitShadows ? ShadowCastingMode.Off : school.CastShadows,
                        receiveShadows = true,
                        layer = school.gameObject.layer,
                        matProps = batches[b],
                    };
                    if (school.CastShadows != ShadowCastingMode.ShadowsOnly || !splitShadows)
                        Graphics.RenderMeshInstanced(rp, mesh, 0, matrices, count, first);
                    if (!splitShadows) continue;
                    rp.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
                    Graphics.RenderMeshInstanced(rp, shadowMesh, 0, matrices, count, first);
                }
            }
        }

        /// <summary>(Re)allocates every array and re-spawns all fish, after a school, a count or a species changed.</summary>
        void Rebuild(Bounds swimVolume)
        {
            handle.Complete();
            retiredSwimBuffer?.Release();
            retiredSwimBuffer = swimBuffer;
            retiredFrame = Time.frameCount;
            swimBuffer = null;
            DisposeFish();
            dirty = false;

            schools.RemoveAll(s => s == null || !s.isActiveAndEnabled || s.Species == null);
            speciesList.Clear();
            fishCount = 0;
            foreach (var school in schools)
            {
                if (!speciesList.Contains(school.Species)) speciesList.Add(school.Species);
                if (!meshes.ContainsKey(school.Species)) meshes[school.Species] = FishMeshBuilder.Build(school.Species);
                fishCount += school.FishCountSetting;
            }
            if (fishCount == 0) return;

            int n = fishCount;
            positions = new NativeArray<float3>(n, Allocator.Persistent);
            velocities = new NativeArray<float3>(n, Allocator.Persistent);
            desiredDirections = new NativeArray<float3>(n, Allocator.Persistent);
            corrections = new NativeArray<float3>(n, Allocator.Persistent);
            scales = new NativeArray<float>(n, Allocator.Persistent);
            cruiseSpeeds = new NativeArray<float>(n, Allocator.Persistent);
            temperament = new NativeArray<float2>(n, Allocator.Persistent);
            desiredSpeeds = new NativeArray<float>(n, Allocator.Persistent);
            panic = new NativeArray<float>(n, Allocator.Persistent);
            newPanic = new NativeArray<float>(n, Allocator.Persistent);
            light = new NativeArray<float>(n, Allocator.Persistent);
            newLight = new NativeArray<float>(n, Allocator.Persistent);
            fishSpecies = new NativeArray<int>(n, Allocator.Persistent);
            beating = new NativeArray<byte>(n, Allocator.Persistent);
            swimStates = new NativeArray<float4>(n, Allocator.Persistent);
            homes = new NativeArray<float4>(n, Allocator.Persistent);
            homePlanes = new NativeArray<float4>(n, Allocator.Persistent);
            surfaceDistance = new NativeArray<float>(n, Allocator.Persistent); // 0: read the field on the first step
            homesVersion = -1; // freshly spawned: the fish that live in anemones are placed at theirs (AssignHomes)
            matrices = new NativeArray<Matrix4x4>(n, Allocator.Persistent);
            fishCell = new NativeArray<int>(n, Allocator.Persistent);
            order = new NativeArray<int>(n, Allocator.Persistent);
            sortedPositions = new NativeArray<float3>(n, Allocator.Persistent);
            sortedVelocities = new NativeArray<float3>(n, Allocator.Persistent);
            sortedScales = new NativeArray<float>(n, Allocator.Persistent);
            sortedPanic = new NativeArray<float>(n, Allocator.Persistent);
            sortedLight = new NativeArray<float>(n, Allocator.Persistent);
            sortedSpecies = new NativeArray<int>(n, Allocator.Persistent);
            speciesData = new NativeArray<SpeciesData>(speciesList.Count, Allocator.Persistent);
            // Cell arrays are sized in Update, once the grid layout is known.
            swimBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, n, sizeof(float) * 4);

            schoolBatchProperties.Clear();
            int start = 0;
            for (int p = 0; p < schools.Count; p++)
            {
                var school = schools[p];
                int count = school.FishCountSetting;
                school.AssignRange(start, count);
                Spawn(school, swimVolume, speciesList.IndexOf(school.Species), start, count);

                int batches = (count + MaxInstancesPerDraw - 1) / MaxInstancesPerDraw;
                var properties = new MaterialPropertyBlock[batches];
                for (int b = 0; b < batches; b++)
                {
                    properties[b] = new MaterialPropertyBlock();
                    properties[b].SetBuffer(SwimStateId, swimBuffer);
                    properties[b].SetFloat(InstanceOffsetId, start + b * MaxInstancesPerDraw);
                }
                schoolBatchProperties.Add(properties);
                start += count;
            }
        }

        int homesVersion = -1;
        SeaSim.Environment.ReefScatter reef;
        Bounds homeBounds; // every home and its range (empty when no fish lives in an anemone)

        /// <summary>
        /// Gives each fish that lives in an anemone its home: the school is split into as many groups as
        /// <see cref="FishSpecies.AnemoneGroups"/> says (the reef grows exactly that many anemones), each group gets
        /// the next anemone, and each fish's range is a few body lengths around it (never less than the anemone itself).
        /// Redone whenever the reef regrows its anemones; right after a (re)spawn the fish are placed at their homes.
        /// </summary>
        void AssignHomes()
        {
            bool anyHomed = false;
            foreach (var sp in speciesList) anyHomed |= sp.home.livesInAnemone;
            if (!anyHomed) return;
            if (reef == null) reef = FindAnyObjectByType<SeaSim.Environment.ReefScatter>();
            if (reef == null) return;
            reef.EnsureBuilt();
            if (reef.AnemoneVersion == homesVersion) return;
            bool placeAtHome = homesVersion == -1;
            homesVersion = reef.AnemoneVersion;

            var anemones = reef.Anemones;
            var surfaces = reef.AnemoneSurfaces;
            int nextAnemone = 0;
            homeBounds = new Bounds();
            bool firstHome = true;
            foreach (var school in schools)
            {
                var sp = school.Species;
                int count = school.FishCount;
                int groups = sp.AnemoneGroups(count);
                var rng = new Unity.Mathematics.Random((school.Seed == 0 ? 1u : school.Seed) * 7907u + 11u);
                for (int k = 0; k < count; k++)
                {
                    int i = school.StartIndex + k;
                    if (groups == 0 || anemones.Count == 0) { homes[i] = float4.zero; homePlanes[i] = float4.zero; continue; }
                    // Fish k of the school belongs to group k * groups / count: groups of (almost) equal size.
                    int group = (int)((long)k * groups / count);
                    int a = (nextAnemone + group) % anemones.Count;
                    Vector4 anemone = anemones[a];
                    float range = math.max(sp.home.homeRange * scales[i], anemone.w * 1.3f);
                    var top = new float3(anemone.x, anemone.y, anemone.z);
                    homes[i] = new float4(top, range);
                    homePlanes[i] = surfaces[a];
                    float3 normal = ((float4)surfaces[a]).xyz;
                    var reach = new Bounds(top, Vector3.one * (2f * range + 2f * scales[i]));
                    if (firstHome) { homeBounds = reach; firstHome = false; } else homeBounds.Encapsulate(reach);
                    if (!placeAtHome) continue;
                    // Placed on the water side of the anemone, rather to the side than straight out from the rock.
                    var offset = rng.NextFloat3Direction() * rng.NextFloat(0.2f, 0.7f) * range;
                    float outward = math.dot(offset, normal);
                    offset += normal * (0.5f * math.abs(outward) - outward);
                    positions[i] = top + offset;
                    velocities[i] = math.normalizesafe(math.cross(normal, offset), new float3(1f, 0f, 0f)) * cruiseSpeeds[i];
                }
                nextAnemone += groups;
            }
        }

        /// <summary>Spawns a school's fish in a few clusters, each with a shared heading, so schools are visible from frame one.</summary>
        void Spawn(FishSchool school, Bounds volume, int speciesIndex, int start, int count)
        {
            var species = school.Species;
            var swim = species.swimming;
            var rng = new Unity.Mathematics.Random(school.Seed == 0 ? 1u : school.Seed);
            float3 center = volume.center;
            float3 inner = math.max((float3)volume.extents - volumeMargin, 0.5f);
            int clusters = math.max(1, school.SpawnClusters);

            // With a distance field, clusters start anywhere in the water, at every depth (fish mostly swim level, so
            // that is where they stay), down to just above the sand: most of the cluster clear of the rock, the sand
            // and the corals (the few fish spawned closer are pushed out on their first step).
            bool hasField = TryGetField(out var field);
            Bounds water = hasField ? swimSpace.WaterBounds : volume;
            float3 waterLow = water.min, waterHigh = water.max;
            waterHigh.y = volume.max.y - volumeMargin;
            float clusterRadius = SpawnRadiusBL * species.length;

            var clusterCenters = new float3[clusters];
            var clusterHeadings = new float3[clusters];
            for (int c = 0; c < clusters; c++)
            {
                clusterCenters[c] = center + rng.NextFloat3(-inner, inner) * 0.8f;
                for (int attempt = 0; hasField && attempt < 64; attempt++)
                {
                    float3 candidate = rng.NextFloat3(waterLow, waterHigh);
                    if (field.Sample(candidate, out _) < 1f + 0.5f * clusterRadius) continue;
                    clusterCenters[c] = candidate;
                    break;
                }
                var h = rng.NextFloat3Direction();
                h.y *= 0.2f;
                clusterHeadings[c] = math.normalizesafe(h);
            }

            for (int k = 0; k < count; k++)
            {
                int i = start + k;
                int c = k % clusters;
                // A share of young, smaller fish; the others are adults around the standard length.
                bool juvenile = rng.NextFloat() < species.juvenileShare;
                float length = juvenile
                    ? species.length * rng.NextFloat(math.min(species.juvenileSize.x, species.juvenileSize.y), math.max(species.juvenileSize.x, species.juvenileSize.y))
                    : species.length * (1f + rng.NextFloat(-species.sizeVariation, species.sizeVariation));
                scales[i] = length;
                // Young fish cruise at the adults' speed (they would otherwise fall behind their school): in body
                // lengths that is much faster, so they push harder (vigor) and beat their tail faster.
                float cruiseLength = juvenile ? species.length : length;
                cruiseSpeeds[i] = swim.cruiseSpeed * cruiseLength * (1f + rng.NextFloat(-swim.speedVariation, swim.speedVariation));
                // Temperament: some adults calm, some restless; the young are nervous.
                float nervousness = juvenile ? rng.NextFloat(0.6f, 1f) : rng.NextFloat() * rng.NextFloat();
                temperament[i] = new float2(nervousness, juvenile ? species.length / length : 1f);
                positions[i] = clusterCenters[c] + rng.NextFloat3Direction() * rng.NextFloat(0f, SpawnRadiusBL * species.length);
                velocities[i] = math.normalizesafe(clusterHeadings[c] + rng.NextFloat3Direction() * 0.3f) * cruiseSpeeds[i];
                fishSpecies[i] = speciesIndex;
                beating[i] = (byte)(rng.NextBool() ? 1 : 0);
                light[i] = 1f;
                swimStates[i] = new float4(rng.NextFloat(0f, 6.2831853f), 1f, 1f, 0f);
                matrices[i] = Matrix4x4.TRS(positions[i], Quaternion.LookRotation(velocities[i]), Vector3.one * length);
            }
        }

        void DisposeFish()
        {
            if (positions.IsCreated) positions.Dispose();
            if (velocities.IsCreated) velocities.Dispose();
            if (desiredDirections.IsCreated) desiredDirections.Dispose();
            if (corrections.IsCreated) corrections.Dispose();
            if (scales.IsCreated) scales.Dispose();
            if (cruiseSpeeds.IsCreated) cruiseSpeeds.Dispose();
            if (temperament.IsCreated) temperament.Dispose();
            if (desiredSpeeds.IsCreated) desiredSpeeds.Dispose();
            if (panic.IsCreated) panic.Dispose();
            if (newPanic.IsCreated) newPanic.Dispose();
            if (light.IsCreated) light.Dispose();
            if (newLight.IsCreated) newLight.Dispose();
            if (fishSpecies.IsCreated) fishSpecies.Dispose();
            if (beating.IsCreated) beating.Dispose();
            if (swimStates.IsCreated) swimStates.Dispose();
            if (homes.IsCreated) homes.Dispose();
            if (homePlanes.IsCreated) homePlanes.Dispose();
            if (surfaceDistance.IsCreated) surfaceDistance.Dispose();
            if (matrices.IsCreated) matrices.Dispose();
            if (fishCell.IsCreated) fishCell.Dispose();
            if (order.IsCreated) order.Dispose();
            if (cellStart.IsCreated) cellStart.Dispose();
            if (cellCursor.IsCreated) cellCursor.Dispose();
            if (sortedPositions.IsCreated) sortedPositions.Dispose();
            if (sortedVelocities.IsCreated) sortedVelocities.Dispose();
            if (sortedScales.IsCreated) sortedScales.Dispose();
            if (sortedPanic.IsCreated) sortedPanic.Dispose();
            if (sortedLight.IsCreated) sortedLight.Dispose();
            if (sortedSpecies.IsCreated) sortedSpecies.Dispose();
            if (speciesData.IsCreated) speciesData.Dispose();
            swimBuffer?.Release();
            swimBuffer = null;
            fishCount = 0;
        }
    }
}
