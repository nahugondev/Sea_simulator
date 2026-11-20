using System.Collections.Generic;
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

        void OnValidate()
        {
            inwardRelief = math.min(inwardRelief, wallMargin * 0.8f); // rock never reaches the fish
            dirty = true;
        }

        void Update()
        {
            if (dirty) Rebuild();
        }

        void Rebuild()
        {
            dirty = false;
            if (mesh == null)
            {
                mesh = new Mesh { name = "Enclave", hideFlags = HideFlags.DontSave, indexFormat = IndexFormat.UInt32 };
                GetComponent<MeshFilter>().sharedMesh = mesh;
            }

            var vertices = new List<Vector3>();
            var uvs = new List<Vector2>();
            var rock = new List<int>();
            var sand = new List<int>();
            BuildCliffs(vertices, uvs, rock);
            BuildBoulders(vertices, uvs, rock);
            BuildFloor(vertices, uvs, sand);

            mesh.Clear();
            mesh.SetVertices(vertices);
            mesh.SetUVs(0, uvs);
            mesh.subMeshCount = 2;
            mesh.SetTriangles(rock, 0);
            mesh.SetTriangles(sand, 1);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            Version++;
        }

        // ---------------------------------------------------------------- cliffs

        void BuildCliffs(List<Vector3> vertices, List<Vector2> uvs, List<int> triangles)
        {
            BaseOutline(out float hx, out float hz, out float r);
            float perimeter = 2f * (2f * hx - 2f * r) + 2f * (2f * hz - 2f * r) + 2f * math.PI * r;

            float yBottom = FloorY - 2f;   // below the sand, so no gap shows
            float swimTop = swimSize.y * 0.5f;

            // Each column follows its own profile (see ColumnProfile): up the cliff face, with ledges, to a crest whose
            // height varies along the outline, over a rounded shoulder, then a plateau dropping away from the fish.
            // Every column has the same number of rows (the mesh is a grid), spread evenly along its own profile.
            // The outline runs further out than the rounded rectangle, so the perimeter is longer: sample it more.
            int columns = math.max(8, (int)math.ceil(perimeter * (1f + outlineIrregularity / math.min(hx, hz)) / resolution));
            var basePoints = new float2[columns + 1];
            var outwards = new float2[columns + 1];
            var profile = new List<float4>();
            float longest = 0f;
            for (int c = 0; c <= columns; c++)
            {
                PathPoint(perimeter * c / columns, hx, hz, r, out float2 basePoint, out float2 outward);
                // Bays and headlands: the base line only moves outward, never toward the swimming volume.
                if (c == columns) PathPoint(0f, hx, hz, r, out basePoint, out outward); // close the loop exactly
                float2 o = basePoint / outlineScale + seed * 3.7f;
                float wander = 0.5f + 0.5f * (noise.snoise(o) * 0.7f + noise.snoise(o * 2.3f + 11f) * 0.3f);
                basePoints[c] = basePoint + outward * wander * outlineIrregularity;
                outwards[c] = outward;
                longest = math.max(longest, ColumnProfile(basePoints[c], yBottom, swimTop, profile, out _, out _));
            }
            int rows = math.max(2, (int)math.ceil(longest / resolution));
            int start = vertices.Count;

            for (int c = 0; c <= columns; c++)
            {
                float2 basePoint = basePoints[c], outward = outwards[c];
                float length = ColumnProfile(basePoint, yBottom, swimTop, profile, out _, out float smoothTop);
                int segment = 0;
                for (int row = 0; row <= rows; row++)
                {
                    // Walk along the profile polyline (x = outward offset, y = height, z = arc length, w = face weight).
                    float s = length * row / rows;
                    while (segment < profile.Count - 2 && profile[segment + 1].z < s) segment++;
                    float4 a = profile[segment], b = profile[segment + 1];
                    float4 q = math.lerp(a, b, math.saturate((s - a.z) / math.max(b.z - a.z, 1e-5f)));
                    float outwardOffset = q.x, y = q.y, faceWeight = q.w;

                    float3 p = new float3(basePoint.x, y, basePoint.y) + new float3(outward.x, 0f, outward.y) * outwardOffset;
                    // Cliff relief pushes sideways on the face and fades out over the shoulder; the plateau gets
                    // gentle vertical swells instead.
                    float carve = CliffDisplacement(p, yBottom, smoothTop, out float cavity);
                    p.xz -= outward * carve * faceWeight;
                    float swell = noise.snoise(p.xz * 0.08f + seed * 5.3f) * 0.7f + noise.snoise(p.xz * 0.25f + 3f) * 0.3f;
                    p.y += swell * plateauRelief * (1f - faceWeight);
                    vertices.Add(p);
                    uvs.Add(new Vector2(cavity * faceWeight, 0f));
                }
            }

            int stride = rows + 1;
            for (int c = 0; c < columns; c++)
            for (int row = 0; row < rows; row++)
            {
                int a = start + c * stride + row, b = a + stride;
                // Winding chosen so the faces look inward, toward the fish (Unity front faces are clockwise).
                triangles.AddRange(new[] { a, b, a + 1, a + 1, b, b + 1 });
            }
        }

        /// <summary>
        /// Height of the cliff face above the swimming volume at a point of the outline (m). Natural cliffs do not
        /// have a level top: long high and low stretches, small bumps, saddles sagging down to the lowest crest and a
        /// few spires. All of it comes from noise sampled at the point, so the crest is continuous around the loop.
        /// </summary>
        float CrestHeight(float2 p) => CrestHeight(p, out _);

        /// <param name="smooth">The same crest without its small bumps and peaks: the cliff's large-scale shape
        /// (overhangs, alcoves) follows this one, so it does not jump from one column to the next under a peak.</param>
        float CrestHeight(float2 p, out float smooth)
        {
            float2 q = p / crestScale + seed * 1.91f;
            // Noise values bunch up around 0: stretch them so the whole range is actually used.
            float large = math.clamp(noise.snoise(q) * 1.4f, -1f, 1f);
            float h = heightAbove + crestVariation * large;

            // Saddles: where their own (slower) noise is high, the crest sags down to its lowest height.
            if (saddles > 0f)
            {
                float s = noise.snoise(p / (crestScale * 0.8f) + seed * 4.1f + 31f);
                float threshold = 0.85f - 0.6f * saddles;
                h = math.lerp(h, minCrestAbove, math.smoothstep(threshold, threshold + 0.2f, s));
            }
            smooth = Ceiling(h);

            h += crestDetail * noise.snoise(p / (crestScale * 0.2f) + seed * 2.3f + 7.7f);
            // Peaks: spires rising above the crest.
            if (peaks > 0f)
            {
                float k = noise.snoise(p / 12f + seed * 5.7f + 53f);
                float threshold = 0.8f - 0.5f * peaks;
                float peak = math.smoothstep(threshold, threshold + 0.25f, k);
                h += peak * peak * peakHeight;
            }
            return Ceiling(h);
        }

        /// <summary>Keeps a crest height between the lowest crest and the ceiling, easing in instead of a flat cut.</summary>
        float Ceiling(float h)
        {
            float ceiling = maxHeightAbove - shoulderRadius - plateauRelief; // the shoulder and swells sit on top
            const float Ease = 2.5f;
            if (h > ceiling - Ease) h = ceiling - Ease * math.exp(-(h - (ceiling - Ease)) / Ease);
            return math.max(h, minCrestAbove);
        }

        /// <summary>
        /// The ledges of one column: their heights (x, y) and how far the face above each is set back (z, w).
        /// Ledges are old sea levels, so they run almost level (a gentle wander of about a metre), and are only found
        /// on some stretches of the outline.
        /// </summary>
        float4 Ledges(float2 p, float yBottom, float yTop)
        {
            var ledges = new float4(0f, 0f, 0f, 0f);
            float typicalTop = swimSize.y * 0.5f + heightAbove;
            for (int i = 0; i < ledgeCount; i++)
            {
                float presence = noise.snoise(p / (crestScale * 0.7f) + seed * 6.1f + 100f + i * 37f);
                // Wide fade: a ledge tapers off over several metres at its ends instead of stopping in a sharp corner.
                float threshold = 0.3f - 1.2f * ledgeCoverage;
                float mask = math.smoothstep(threshold, threshold + 0.9f, presence);
                // Depth also wanders, so a ledge widens and narrows along its length.
                mask *= 0.55f + 0.45f * noise.snoise(p / 12f + seed * 2.9f + i * 19f);
                if (mask <= 0f) continue;
                float level = 0.35f + 0.3f * i;
                float ledgeY = math.lerp(yBottom, typicalTop, level) + 1f * noise.snoise(p / 25f + seed * 1.3f + i * 11f);
                if (ledgeY < FloorY + 3f) continue; // not in the sand
                // Fades out where the crest comes down to it (a saddle), instead of stopping short.
                mask *= math.smoothstep(ledgeY + 1f, ledgeY + 3f, yTop);
                ledges[i] = ledgeY;
                ledges[i + 2] = ledgeDepth * mask;
            }
            return ledges;
        }

        /// <summary>
        /// Outward offset of the cliff face at height y (m): the face above each ledge is set back, with a short rise
        /// so the ledge's top is nearly flat (corals can grow on it).
        /// </summary>
        static float LedgeOffset(float4 ledges, float y)
            => ledges.z * math.smoothstep(ledges.x - 0.4f, ledges.x + 0.4f, y)
             + ledges.w * math.smoothstep(ledges.y - 0.4f, ledges.y + 0.4f, y);

        /// <summary>
        /// The cliff's cross-section at one point of the outline, as a polyline in (outward offset, height), with its
        /// arc length and face weight (1 on the face, fading over the shoulder, 0 on the plateau): x, y, z, w.
        /// Returns the total length; yTop = top of the face.
        /// </summary>
        float ColumnProfile(float2 p, float yBottom, float swimTop, List<float4> points, out float yTop, out float smoothTop)
        {
            points.Clear();
            yTop = swimTop + CrestHeight(p, out float smoothCrest);
            smoothTop = swimTop + smoothCrest;
            float length = 0f;
            float2 previous = new float2(0f, yBottom);

            void Add(float outward, float y, float weight)
            {
                var point = new float2(outward, y);
                length += math.distance(previous, point);
                previous = point;
                points.Add(new float4(outward, y, length, weight));
            }

            // The face, with its ledges (fine steps: the ledges are short in height).
            var ledges = Ledges(p, yBottom, smoothTop);
            int faceSteps = math.max(2, (int)math.ceil((yTop - yBottom) / 0.1f));
            for (int i = 0; i <= faceSteps; i++)
            {
                float y = math.lerp(yBottom, yTop, (float)i / faceSteps);
                Add(LedgeOffset(ledges, y), y, 1f);
            }
            float topOffset = previous.x;

            // A quarter-circle shoulder turning away from the fish.
            const int ShoulderSteps = 12;
            for (int i = 1; i <= ShoulderSteps; i++)
            {
                float angle = 0.5f * math.PI * i / ShoulderSteps;
                Add(topOffset + shoulderRadius * (1f - math.cos(angle)), yTop + shoulderRadius * math.sin(angle), math.cos(angle));
            }

            // The plateau, dropping away from the cliff edge by an amount that varies along the outline.
            float drop = plateauDrop * (0.5f + 0.5f * noise.snoise(p / crestScale + seed * 8.3f + 71f));
            int plateauSteps = math.max(1, (int)math.ceil(plateauWidth / 0.25f));
            for (int i = 1; i <= plateauSteps; i++)
            {
                float d = plateauWidth * i / plateauSteps;
                float t = d / math.max(plateauWidth, 1e-3f);
                Add(topOffset + shoulderRadius + d, yTop + shoulderRadius - drop * t * math.sqrt(t), 0f);
            }
            return length;
        }

        /// <summary>
        /// Inward displacement of the cliff (m), and how recessed the point is (0..1).
        /// Eroded reef limestone: rounded, billowing masses (no preferred direction), solution pockets dissolved into
        /// them (cellular noise: round hollows separated by sharp rims), a few horizontal undercut notches, rare deep
        /// alcoves, an overhanging top and a base that flares out onto the sand. The texture adds the fine detail.
        /// </summary>
        float CliffDisplacement(float3 p, float yBottom, float yTop, out float cavity)
        {
            float3 s = p + seed * 17.3f;
            float f = 1f / massSize;
            float height01 = math.saturate((p.y - yBottom) / (yTop - yBottom));

            // Rounded masses: isotropic noise with a soft "pillow" profile, plus a smaller set on top.
            // (A plain, smooth profile: sharper "pillow" shapes read as caves.)
            float mass = noise.snoise(s * f) + 0.25f * noise.snoise(s * f * 2.1f + 5.1f);
            mass /= 1.25f;                                                                // ~[-1, 1]
            float t = 0.55f + 0.42f * mass;

            // Alcoves: rare, deep recesses near the bottom half.
            float alcoveMask = math.smoothstep(0.55f, 0.8f, noise.snoise(new float3(s.x * 0.05f, s.y * 0.12f, s.z * 0.05f)));
            alcoveMask *= 1f - math.smoothstep(0.2f, 0.65f, height01);
            t -= 0.6f * alcoveMask;

            float carve = math.lerp(-outwardRelief, inwardRelief, math.saturate(t));

            // Solution pockets: distance to the nearest cell centre; small distance = inside a round hollow.
            float2 cells = noise.cellular(s / pocketSize);
            // Squared profile: round-bottomed hollows with fairly sharp rims between them.
            float pocket = 1f - math.smoothstep(0.05f, 0.6f, cells.x);
            pocket *= pocket;
            pocket *= math.smoothstep(1f - pocketCoverage - 0.1f, 1f - pocketCoverage + 0.1f,
                                      0.5f + 0.5f * noise.snoise(s * 0.11f + 40f));
            // Smaller pockets inside the big ones' rims.
            float2 small = noise.cellular(s / (pocketSize * 0.4f) + 13f);
            pocket += 0.35f * (1f - math.smoothstep(0.1f, 0.6f, small.x)) * pocketCoverage;
            carve -= pocket * pocketDepth;

            // Undercut notches: one or two wavy horizontal grooves, deepest where the rock sticks out.
            float notchY = p.y + noise.snoise(new float3(s.x * 0.08f, 0f, s.z * 0.08f)) * 1.5f;
            float notch = math.exp(-math.pow((notchY - (FloorY + 4.5f)) / 1.6f, 2f))
                        + 0.6f * math.exp(-math.pow((notchY - (FloorY + 11f)) / 1.3f, 2f));
            carve -= notch * notchDepth * math.saturate(0.4f + 0.6f * mass);

            // Overhang at the top, flared base at the bottom (both pushed inward, still capped by inwardRelief).
            carve += overhang * inwardRelief * math.smoothstep(0.65f, 1f, height01) * (0.6f + 0.4f * mass);
            float baseFlare = 1f - math.smoothstep(FloorY - 1f, FloorY + 2.5f, p.y);
            carve = math.lerp(carve, math.max(carve, inwardRelief * 0.7f), baseFlare);
            carve = math.clamp(carve, -outwardRelief - pocketDepth - notchDepth, inwardRelief);

            cavity = math.saturate(1f - (carve + outwardRelief) / (outwardRelief + inwardRelief)) * 0.7f
                   + math.saturate(pocket) * 0.3f;
            return carve;
        }

        /// <summary>
        /// Rounded rectangle the cliff line starts from (half sizes and corner radius). Its sides are pushed out far
        /// enough that even the rounded corners stay <see cref="wallMargin"/> away from the corners of the swimming
        /// volume: the distance from a box corner to the arc is r - sqrt(2) * (r - d), where d is the side offset, so
        /// d must be at least r - (r - margin) / sqrt(2).
        /// </summary>
        void BaseOutline(out float hx, out float hz, out float r)
        {
            float sx = swimSize.x * 0.5f, sz = swimSize.z * 0.5f;
            r = math.clamp(cornerRadius, wallMargin, math.min(sx, sz) + wallMargin);
            float d = math.max(wallMargin, r - (r - wallMargin) / math.SQRT2);
            hx = sx + d;
            hz = sz + d;
        }

        /// <summary>Point and outward normal on a rounded rectangle, at distance s along its perimeter.</summary>
        static void PathPoint(float s, float hx, float hz, float r, out float2 point, out float2 outward)
        {
            float lx = 2f * hx - 2f * r, lz = 2f * hz - 2f * r, arc = 0.5f * math.PI * r;
            if (s < lx) { point = new float2(-hx + r + s, -hz); outward = new float2(0, -1); return; }
            s -= lx;
            if (s < arc) { Corner(new float2(hx - r, -hz + r), -0.5f * math.PI + s / r, r, out point, out outward); return; }
            s -= arc;
            if (s < lz) { point = new float2(hx, -hz + r + s); outward = new float2(1, 0); return; }
            s -= lz;
            if (s < arc) { Corner(new float2(hx - r, hz - r), s / r, r, out point, out outward); return; }
            s -= arc;
            if (s < lx) { point = new float2(hx - r - s, hz); outward = new float2(0, 1); return; }
            s -= lx;
            if (s < arc) { Corner(new float2(-hx + r, hz - r), 0.5f * math.PI + s / r, r, out point, out outward); return; }
            s -= arc;
            if (s < lz) { point = new float2(-hx, hz - r - s); outward = new float2(-1, 0); return; }
            s -= lz;
            Corner(new float2(-hx + r, -hz + r), math.PI + math.min(s, arc) / r, r, out point, out outward);
        }

        static void Corner(float2 center, float angle, float r, out float2 point, out float2 outward)
        {
            outward = new float2(math.cos(angle), math.sin(angle));
            point = center + outward * r;
        }

        // ---------------------------------------------------------------- boulders

        /// <summary>
        /// Loose boulders half-buried in the sand, mostly near the cliffs. Their size is capped so their top stays
        /// below the swimming volume.
        /// </summary>
        void BuildBoulders(List<Vector3> vertices, List<Vector2> uvs, List<int> triangles)
        {
            if (boulderCount == 0) return;
            BuildIcosphere(2, out var unitVerts, out var unitTris);
            var rng = new Unity.Mathematics.Random((uint)(seed * 7919 + 1));
            float maxRadius = math.max(0.3f, (floorDepth - 0.3f) / 1.2f);
            BaseOutline(out float hx, out float hz, out _);

            for (int b = 0; b < boulderCount; b++)
            {
                // Pick a spot, biased toward the cliffs.
                float2 dir = math.normalize(rng.NextFloat2Direction());
                float edge = math.pow(rng.NextFloat(), 0.35f);
                float2 xz = new float2(dir.x * hx, dir.y * hz) * math.lerp(0.25f, 0.92f, edge);
                float radius = rng.NextFloat(0.35f, maxRadius) * math.lerp(0.6f, 1f, edge);
                // Sit on the actual sand surface (lowest point under the stone, so it never floats over a hollow).
                float ground = math.min(SandHeight(xz.x, xz.y),
                               math.min(math.min(SandHeight(xz.x + radius, xz.y), SandHeight(xz.x - radius, xz.y)),
                                        math.min(SandHeight(xz.x, xz.y + radius), SandHeight(xz.x, xz.y - radius))));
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

        // ---------------------------------------------------------------- sand

        /// <summary>Half sizes of the sand floor: it reaches under the deepest bays of the outline.</summary>
        void FloorExtents(out float hx, out float hz)
        {
            BaseOutline(out hx, out hz, out _);
            hx += outlineIrregularity + 2f;
            hz += outlineIrregularity + 2f;
        }

        /// <summary>Soft dunes, slightly elongated, rising a little toward the edges (unitless, times floorRelief).</summary>
        float DuneHeight(float px, float pz, float hx, float hz)
        {
            float2 q = new float2(px, pz) * 0.07f + seed * 7.31f;
            float h = noise.snoise(q) * 0.6f + noise.snoise(q * new float2(2.4f, 1.2f)) * 0.3f;
            float edge = math.max(math.abs(px) / hx, math.abs(pz) / hz);
            return h + math.smoothstep(0.75f, 1f, edge) * 1.2f;
        }

        /// <summary>Height of the sand surface at a point (local space).</summary>
        float SandHeight(float px, float pz)
        {
            FloorExtents(out float hx, out float hz);
            return FloorY + DuneHeight(px, pz, hx, hz) * floorRelief;
        }

        void BuildFloor(List<Vector3> vertices, List<Vector2> uvs, List<int> triangles)
        {
            FloorExtents(out float hx, out float hz);
            int nx = math.max(2, (int)math.ceil(2f * hx / resolution));
            int nz = math.max(2, (int)math.ceil(2f * hz / resolution));
            int start = vertices.Count;
            for (int z = 0; z <= nz; z++)
            for (int x = 0; x <= nx; x++)
            {
                float px = math.lerp(-hx, hx, (float)x / nx);
                float pz = math.lerp(-hz, hz, (float)z / nz);
                float h = DuneHeight(px, pz, hx, hz);
                vertices.Add(new Vector3(px, FloorY + h * floorRelief, pz));
                uvs.Add(new Vector2(math.saturate(0.5f - 0.5f * h), 1f));
            }
            int stride = nx + 1;
            for (int z = 0; z < nz; z++)
            for (int x = 0; x < nx; x++)
            {
                int a = start + z * stride + x, b = a + stride;
                triangles.AddRange(new[] { a, b, a + 1, a + 1, b, b + 1 });
            }
        }

        void OnDrawGizmosSelected()
        {
            Gizmos.color = new Color(0.2f, 1f, 0.6f, 0.6f);
            Gizmos.DrawWireCube(transform.position, swimSize);
        }
    }
}
