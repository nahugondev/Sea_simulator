using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SeaSim.Environment
{
    /// <summary>A species' growth rules, packed for the jobs (see <see cref="ReefSpecies"/>).</summary>
    struct ReefSpeciesRule
    {
        public int kind;            // ReefKind
        public int surfaces;        // ReefSurface flags
        public float abundance;
        public float2 slopeRange;
        public float alignToSurface;
        public bool spreadOutFromSurface;
        public int rockOnly;        // 1 = grows on rock only (not on the sand)
        public float2 scaleRange;
        public float sink;
        public float3 boundsCenter, boundsExtents; // the mesh's bounds
        public float swayMargin;    // extra room for swaying (m)
    }

    /// <summary>Settings shared by every candidate spot of one growing pass (one kind on one surface).</summary>
    struct ReefGrowthSettings
    {
        public int kind, surface;
        public uint seed;
        public float patchSize, fieldOffset;
        public float coralThreshold, algaeThreshold, patchEdge;
        public float lightPreference, recessAvoidance, algaeAvoidCorals;
        public float bottomY, topY;
        public float3 swimMin, swimMax;
        public int rockIndexCount;
    }

    /// <summary>One candidate spot: the colony to place there, or why the spot was dropped.</summary>
    struct ReefCandidate
    {
        public const int NoSpecies = -1, Unfavourable = -2, InSwimVolume = -3;
        public int species;         // index of the species, or one of the codes above
        public float4x4 matrix;
        public float3 position;
        public float radius;        // footprint, for the overlap test
        public float3 surfacePoint;  // the spot on the surface it grows from
        public float3 surfaceNormal; // the surface's normal there, pointing into the water
    }

    static class ReefNoise
    {
        /// <summary>Smooth noise field (roughly -1..1) whose high values are the patches.</summary>
        public static float Patch(float3 p, float patchSize, float offset)
        {
            float3 q = p / patchSize + offset;
            return 0.75f * noise.snoise(q) + 0.25f * noise.snoise(q * 2.7f + 9.1f);
        }

        /// <summary>A uniformly random point on the surface: a triangle picked by area, then a point inside it.</summary>
        public static int PickPoint(ref Random rng, NativeArray<float> cumulativeArea, NativeArray<int> triangles,
                                    NativeArray<float3> vertices, NativeArray<int> indices, out float3 point, out float2 barycentric)
        {
            float target = rng.NextFloat() * cumulativeArea[cumulativeArea.Length - 1];
            int lo = 0, hi = cumulativeArea.Length - 1;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (cumulativeArea[mid] < target) lo = mid + 1; else hi = mid;
            }
            int t = triangles[lo];
            float2 r = rng.NextFloat2();
            if (r.x + r.y > 1f) r = 1f - r;
            float3 a = vertices[indices[t]];
            point = a + (vertices[indices[t + 1]] - a) * r.x + (vertices[indices[t + 2]] - a) * r.y;
            barycentric = r;
            return t;
        }
    }

    /// <summary>Patch noise at random points of the surface, to measure how its values are spread.</summary>
    [BurstCompile]
    struct ReefNoiseSampleJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<float3> vertices;
        [ReadOnly] public NativeArray<int> indices;
        [ReadOnly] public NativeArray<float> cumulativeArea;
        [ReadOnly] public NativeArray<int> triangles;
        public uint seed;
        public float patchSize, fieldOffset;
        [WriteOnly] public NativeArray<float> values;

        public void Execute(int i)
        {
            var rng = new Random(math.hash(new uint2(seed, (uint)i)) | 1u);
            ReefNoise.PickPoint(ref rng, cumulativeArea, triangles, vertices, indices, out float3 p, out _);
            values[i] = ReefNoise.Patch(p, patchSize, fieldOffset);
        }
    }

    /// <summary>
    /// Steps 1 to 4 of growing (see <see cref="ReefScatter"/>) for every candidate spot in parallel: a random spot, a
    /// species that can grow there, the growth conditions, the colony's placement, and the swimming-volume test.
    /// Each spot has its own random stream, so the result does not depend on how the work is split across threads.
    /// The overlap test between colonies needs the colonies placed before, so it is done afterwards, in order.
    /// </summary>
    [BurstCompile]
    struct ReefGrowJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<float3> vertices;
        [ReadOnly] public NativeArray<float> cavity;
        [ReadOnly] public NativeArray<int> indices;
        [ReadOnly] public NativeArray<float> cumulativeArea;
        [ReadOnly] public NativeArray<int> triangles;
        [ReadOnly] public NativeArray<ReefSpeciesRule> species;
        public ReefGrowthSettings settings;
        [WriteOnly] public NativeArray<ReefCandidate> candidates;

        public void Execute(int i)
        {
            var s = settings;
            var rng = new Random(math.hash(new uint3(s.seed, (uint)(s.kind * 2 + s.surface), (uint)i)) | 1u);
            var c = new ReefCandidate();

            // 1. A random spot, uniform over the surface.
            int t = ReefNoise.PickPoint(ref rng, cumulativeArea, triangles, vertices, indices, out float3 p, out float2 r);
            int ia = indices[t], ib = indices[t + 1], ic = indices[t + 2];
            float3 normal = math.normalize(math.cross(vertices[ib] - vertices[ia], vertices[ic] - vertices[ia]));
            float recess = t < s.rockIndexCount ? cavity[ia] + (cavity[ib] - cavity[ia]) * r.x + (cavity[ic] - cavity[ia]) * r.y : 0f;

            // 2. A species that can grow here (surface and slope), weighted by abundance.
            // Rock: the enclave's rock triangles come first in its index list; objects (the wreck) are hard ground too.
            bool onRock = s.surface == (int)ReefSurface.Objects || t < s.rockIndexCount;
            c.species = PickSpecies(normal.y, onRock, rng.NextFloat());
            if (c.species < 0) { candidates[i] = c; return; }
            var sp = species[c.species];

            // 3. Growth conditions.
            // An object (a wreck) is a patch of its own: hard ground in the middle of the sand, colonised all over.
            float coralPatch = s.surface == (int)ReefSurface.Objects ? 1f
                : math.smoothstep(s.coralThreshold - s.patchEdge, s.coralThreshold + s.patchEdge,
                                  ReefNoise.Patch(p, s.patchSize, s.fieldOffset));
            float chance;
            if (s.kind == (int)ReefKind.Coral)
            {
                float light = math.saturate((p.y - s.bottomY) / math.max(s.topY - s.bottomY, 1f));
                chance = coralPatch
                       * math.lerp(1f, 0.25f + 0.75f * light, s.lightPreference)
                       * (1f - s.recessAvoidance * math.smoothstep(0.35f, 0.9f, recess));
            }
            else if (s.kind == (int)ReefKind.Anemone || s.kind == (int)ReefKind.AnemoneClone)
            {
                // Anemones settle near the coral patches, in the light (their algae need it, like the corals'), but
                // only where they can be seen from the swimming volume: not on the plateau above the cliffs.
                float light = math.saturate((p.y - s.bottomY) / math.max(s.topY - s.bottomY, 1f));
                chance = p.y > s.swimMax.y ? 0f
                    : (0.3f + 0.7f * coralPatch) * math.lerp(1f, 0.25f + 0.75f * light, s.lightPreference);
            }
            else
            {
                float meadow = math.smoothstep(s.algaeThreshold - s.patchEdge, s.algaeThreshold + s.patchEdge,
                                               ReefNoise.Patch(p, s.patchSize, s.fieldOffset + ReefScatter.AlgaeFieldOffset));
                // Meadows, plus a few strays outside them; thinner where corals take the space.
                chance = (0.03f + 0.97f * meadow) * (1f - s.algaeAvoidCorals * coralPatch);
            }
            if (rng.NextFloat() > chance) { c.species = ReefCandidate.Unfavourable; candidates[i] = c; return; }

            // 4. Orientation, size and position.
            float3 worldUp = new float3(0f, 1f, 0f);
            float3 up = math.normalize(math.lerp(worldUp, normal, sp.alignToSurface));
            float3 forward;
            if (sp.spreadOutFromSurface && math.abs(normal.y) < 0.95f)
                forward = math.normalize(math.cross(worldUp, normal)) * (rng.NextBool() ? 1f : -1f); // flat side sticks out
            else
            {
                float yaw = rng.NextFloat(0f, 2f * math.PI);
                forward = new float3(math.cos(yaw), 0f, math.sin(yaw));
            }
            forward = math.normalizesafe(forward - up * math.dot(forward, up), math.cross(up, new float3(1f, 0f, 0f)));
            quaternion rotation = quaternion.LookRotationSafe(forward, up);
            float scale = rng.NextFloat(sp.scaleRange.x, sp.scaleRange.y);
            float height = (sp.boundsCenter.y + sp.boundsExtents.y) * scale;
            // Sink the base, more on slopes, where one side of it would otherwise float.
            float sinkDepth = (sp.sink + 0.3f * (1f - math.saturate(math.dot(up, normal)))) * height;
            c.position = p - up * sinkDepth;
            c.matrix = float4x4.TRS(c.position, rotation, new float3(scale));
            c.radius = math.max(sp.boundsExtents.x, sp.boundsExtents.z) * scale * 0.8f;
            c.surfacePoint = p;
            c.surfaceNormal = normal;

            // The colony must stay out of the fish's swimming volume.
            float3 center = math.transform(c.matrix, sp.boundsCenter);
            float3x3 m = new float3x3(c.matrix);
            float3 extents = math.abs(m.c0) * sp.boundsExtents.x + math.abs(m.c1) * sp.boundsExtents.y
                           + math.abs(m.c2) * sp.boundsExtents.z + sp.swayMargin;
            if (math.all(center + extents > s.swimMin) && math.all(center - extents < s.swimMax))
                c.species = ReefCandidate.InSwimVolume;
            candidates[i] = c;
        }

        int PickSpecies(float upFacing, bool onRock, float r)
        {
            float total = 0f;
            for (int s = 0; s < species.Length; s++) total += Weight(species[s], upFacing, onRock);
            if (total <= 0f) return ReefCandidate.NoSpecies;
            float target = r * total;
            for (int s = 0; s < species.Length; s++)
            {
                target -= Weight(species[s], upFacing, onRock);
                if (target <= 0f) return s;
            }
            return ReefCandidate.NoSpecies;
        }

        float Weight(ReefSpeciesRule s, float upFacing, bool onRock)
        {
            if (s.kind != settings.kind || (s.surfaces & settings.surface) == 0) return 0f;
            if (upFacing < s.slopeRange.x || upFacing > s.slopeRange.y) return 0f;
            if (s.rockOnly != 0 && !onRock) return 0f;
            return s.abundance;
        }
    }
}
