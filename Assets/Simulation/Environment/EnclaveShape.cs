using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SeaSim.Environment
{
    /// <summary>
    /// Every formula that shapes the enclave (cliff cross-sections, crest, ledges, limestone erosion, dunes), with the
    /// settings they read, as plain data: the same code runs in the Burst jobs that build the mesh and on the main
    /// thread (e.g. to set boulders on the sand). Filled from <see cref="FishEnclave"/>'s Inspector settings.
    /// Everything is in the enclave's local space.
    /// </summary>
    struct EnclaveShape
    {
        public float3 swimSize;
        public float wallMargin, cornerRadius, resolution;
        public float outlineIrregularity, outlineScale;
        public float heightAbove, crestVariation, crestScale, crestDetail, saddles, peaks, peakHeight, minCrestAbove, maxHeightAbove;
        public int ledgeCount;
        public float ledgeDepth, ledgeCoverage;
        public float shoulderRadius, plateauWidth, plateauRelief, plateauDrop;
        public float outwardRelief, inwardRelief, massSize, overhang;
        public int seed;
        public float pocketSize, pocketDepth, pocketCoverage, notchDepth;
        public float floorDepth, floorRelief;

        public float FloorY => -swimSize.y * 0.5f - floorDepth;

        // ---------------------------------------------------------------- outline

        /// <summary>
        /// Rounded rectangle the cliff line starts from (half sizes and corner radius). Its sides are pushed out far
        /// enough that even the rounded corners stay wallMargin away from the corners of the swimming volume: the
        /// distance from a box corner to the arc is r - sqrt(2) * (r - d), where d is the side offset, so d must be at
        /// least r - (r - margin) / sqrt(2).
        /// </summary>
        public void BaseOutline(out float hx, out float hz, out float r)
        {
            float sx = swimSize.x * 0.5f, sz = swimSize.z * 0.5f;
            r = math.clamp(cornerRadius, wallMargin, math.min(sx, sz) + wallMargin);
            float d = math.max(wallMargin, r - (r - wallMargin) / math.SQRT2);
            hx = sx + d;
            hz = sz + d;
        }

        /// <summary>Point and outward normal on a rounded rectangle, at distance s along its perimeter.</summary>
        public static void PathPoint(float s, float hx, float hz, float r, out float2 point, out float2 outward)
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

        /// <summary>How far the cliff line wanders outward from the rounded rectangle at a point (0..1 of the irregularity).</summary>
        public float Wander(float2 basePoint)
        {
            float2 o = basePoint / outlineScale + seed * 3.7f;
            return 0.5f + 0.5f * (noise.snoise(o) * 0.7f + noise.snoise(o * 2.3f + 11f) * 0.3f);
        }

        // ---------------------------------------------------------------- crest

        /// <summary>
        /// Height of the cliff face above the swimming volume at a point of the outline (m). Natural cliffs do not
        /// have a level top: long high and low stretches, small bumps, saddles sagging down to the lowest crest and a
        /// few spires. All of it comes from noise sampled at the point, so the crest is continuous around the loop.
        /// smooth = the same crest without its small bumps and peaks: the cliff's large-scale shape (overhangs,
        /// alcoves) follows this one, so it does not jump from one column to the next under a peak.
        /// </summary>
        public float CrestHeight(float2 p, out float smooth)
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

        // ---------------------------------------------------------------- ledges

        /// <summary>
        /// The ledges of one column: their heights (x, y) and how far the face above each is set back (z, w).
        /// Ledges are old sea levels, so they run almost level (a gentle wander of about a metre), and are only found
        /// on some stretches of the outline.
        /// </summary>
        public float4 Ledges(float2 p, float yBottom, float yTop)
        {
            var ledges = new float4(0f, 0f, 0f, 0f);
            float typicalTop = swimSize.y * 0.5f + heightAbove;
            for (int i = 0; i < math.min(ledgeCount, 2); i++)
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
        public static float LedgeOffset(float4 ledges, float y)
            => ledges.z * math.smoothstep(ledges.x - 0.4f, ledges.x + 0.4f, y)
             + ledges.w * math.smoothstep(ledges.y - 0.4f, ledges.y + 0.4f, y);

        // ---------------------------------------------------------------- cross-section

        /// <summary>
        /// The cliff's cross-section at one point of the outline, as a polyline in (outward offset, height), with its
        /// arc length and face weight (1 on the face, fading over the shoulder, 0 on the plateau): x, y, z, w.
        /// Up the face (with its ledges) to the crest, over a quarter-circle shoulder turning away from the fish, then
        /// a plateau dropping away from the cliff edge. Returns the total length; yTop = top of the face.
        /// </summary>
        public float ColumnProfile(float2 p, float yBottom, float swimTop, NativeList<float4> points, out float yTop, out float smoothTop)
        {
            points.Clear();
            yTop = swimTop + CrestHeight(p, out float smoothCrest);
            smoothTop = swimTop + smoothCrest;
            float length = 0f;
            float2 previous = new float2(0f, yBottom);

            // The face, with its ledges (fine steps: the ledges are short in height).
            var ledges = Ledges(p, yBottom, smoothTop);
            int faceSteps = math.max(2, (int)math.ceil((yTop - yBottom) / 0.1f));
            for (int i = 0; i <= faceSteps; i++)
            {
                float y = math.lerp(yBottom, yTop, (float)i / faceSteps);
                Add(points, ref length, ref previous, LedgeOffset(ledges, y), y, 1f);
            }
            float topOffset = previous.x;

            const int ShoulderSteps = 12;
            for (int i = 1; i <= ShoulderSteps; i++)
            {
                float angle = 0.5f * math.PI * i / ShoulderSteps;
                Add(points, ref length, ref previous, topOffset + shoulderRadius * (1f - math.cos(angle)),
                    yTop + shoulderRadius * math.sin(angle), math.cos(angle));
            }

            float drop = plateauDrop * (0.5f + 0.5f * noise.snoise(p / crestScale + seed * 8.3f + 71f));
            int plateauSteps = math.max(1, (int)math.ceil(plateauWidth / 0.25f));
            for (int i = 1; i <= plateauSteps; i++)
            {
                float d = plateauWidth * i / plateauSteps;
                float t = d / math.max(plateauWidth, 1e-3f);
                Add(points, ref length, ref previous, topOffset + shoulderRadius + d, yTop + shoulderRadius - drop * t * math.sqrt(t), 0f);
            }
            return length;
        }

        static void Add(NativeList<float4> points, ref float length, ref float2 previous, float outward, float y, float weight)
        {
            var point = new float2(outward, y);
            length += math.distance(previous, point);
            previous = point;
            points.Add(new float4(outward, y, length, weight));
        }

        // ---------------------------------------------------------------- erosion

        /// <summary>
        /// Inward displacement of the cliff (m), and how recessed the point is (0..1).
        /// Eroded reef limestone: rounded, billowing masses (no preferred direction), solution pockets dissolved into
        /// them (cellular noise: round hollows separated by sharp rims), a few horizontal undercut notches, rare deep
        /// alcoves, an overhanging top and a base that flares out onto the sand. The texture adds the fine detail.
        /// </summary>
        public float CliffDisplacement(float3 p, float yBottom, float yTop, out float cavity)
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

        // ---------------------------------------------------------------- sand

        /// <summary>Half sizes of the sand floor: it reaches under the deepest bays of the outline.</summary>
        public void FloorExtents(out float hx, out float hz)
        {
            BaseOutline(out hx, out hz, out _);
            hx += outlineIrregularity + 2f;
            hz += outlineIrregularity + 2f;
        }

        /// <summary>Soft dunes, slightly elongated, rising a little toward the edges (unitless, times floorRelief).</summary>
        public float DuneHeight(float px, float pz, float hx, float hz)
        {
            float2 q = new float2(px, pz) * 0.07f + seed * 7.31f;
            float h = noise.snoise(q) * 0.6f + noise.snoise(q * new float2(2.4f, 1.2f)) * 0.3f;
            float edge = math.max(math.abs(px) / hx, math.abs(pz) / hz);
            return h + math.smoothstep(0.75f, 1f, edge) * 1.2f;
        }

        /// <summary>Height of the sand surface at a point.</summary>
        public float SandHeight(float px, float pz)
        {
            FloorExtents(out float hx, out float hz);
            return FloorY + DuneHeight(px, pz, hx, hz) * floorRelief;
        }
    }

    /// <summary>Length of each cliff column's cross-section (the longest one sets the number of rows).</summary>
    [BurstCompile]
    struct CliffLengthJob : IJobParallelFor
    {
        public EnclaveShape shape;
        [ReadOnly] public NativeArray<float2> basePoints;
        public float yBottom, swimTop;
        [WriteOnly] public NativeArray<float> lengths;

        public void Execute(int c)
        {
            var points = new NativeList<float4>(1024, Allocator.Temp);
            lengths[c] = shape.ColumnProfile(basePoints[c], yBottom, swimTop, points, out _, out _);
            points.Dispose();
        }
    }

    /// <summary>
    /// The vertices of one cliff column: its cross-section sampled at evenly spaced rows, carved by the limestone
    /// relief on the face and lifted by gentle swells on the plateau.
    /// </summary>
    [BurstCompile]
    struct CliffVertexJob : IJobParallelFor
    {
        public EnclaveShape shape;
        [ReadOnly] public NativeArray<float2> basePoints, outwards;
        public float yBottom, swimTop;
        public int rows;
        [NativeDisableParallelForRestriction, WriteOnly] public NativeArray<float3> vertices;
        [NativeDisableParallelForRestriction, WriteOnly] public NativeArray<float2> uvs;

        public void Execute(int c)
        {
            float2 basePoint = basePoints[c], outward = outwards[c];
            var profile = new NativeList<float4>(1024, Allocator.Temp);
            float length = shape.ColumnProfile(basePoint, yBottom, swimTop, profile, out _, out float smoothTop);
            int segment = 0;
            int first = c * (rows + 1);
            for (int row = 0; row <= rows; row++)
            {
                // Walk along the profile polyline (x = outward offset, y = height, z = arc length, w = face weight).
                float s = length * row / rows;
                while (segment < profile.Length - 2 && profile[segment + 1].z < s) segment++;
                float4 a = profile[segment], b = profile[segment + 1];
                float4 q = math.lerp(a, b, math.saturate((s - a.z) / math.max(b.z - a.z, 1e-5f)));
                float faceWeight = q.w;

                float3 p = new float3(basePoint.x, q.y, basePoint.y) + new float3(outward.x, 0f, outward.y) * q.x;
                // Cliff relief pushes sideways on the face and fades out over the shoulder; the plateau gets gentle
                // vertical swells instead.
                float carve = shape.CliffDisplacement(p, yBottom, smoothTop, out float cavity);
                p.xz -= outward * carve * faceWeight;
                float swell = noise.snoise(p.xz * 0.08f + shape.seed * 5.3f) * 0.7f + noise.snoise(p.xz * 0.25f + 3f) * 0.3f;
                p.y += swell * shape.plateauRelief * (1f - faceWeight);
                vertices[first + row] = p;
                uvs[first + row] = new float2(cavity * faceWeight, 0f);
            }
            profile.Dispose();
        }
    }

    /// <summary>One row of the sand grid: soft dunes; UV = (darker in the troughs, 1 = sand).</summary>
    [BurstCompile]
    struct FloorVertexJob : IJobParallelFor
    {
        public EnclaveShape shape;
        public int nx, nz;
        public float hx, hz;
        [NativeDisableParallelForRestriction, WriteOnly] public NativeArray<float3> vertices;
        [NativeDisableParallelForRestriction, WriteOnly] public NativeArray<float2> uvs;

        public void Execute(int z)
        {
            float pz = math.lerp(-hz, hz, (float)z / nz);
            for (int x = 0; x <= nx; x++)
            {
                float px = math.lerp(-hx, hx, (float)x / nx);
                float h = shape.DuneHeight(px, pz, hx, hz);
                int i = z * (nx + 1) + x;
                vertices[i] = new float3(px, shape.FloorY + h * shape.floorRelief, pz);
                uvs[i] = new float2(math.saturate(0.5f - 0.5f * h), 1f);
            }
        }
    }

    /// <summary>
    /// Triangles of a regular grid of vertices (columns x rows), two per cell, wound so the faces look toward +normal
    /// of the grid as built (inward for the cliffs, up for the sand).
    /// </summary>
    [BurstCompile]
    struct GridIndexJob : IJobParallelFor
    {
        public int firstVertex, stride, cellsPerLine;
        [NativeDisableParallelForRestriction, WriteOnly] public NativeArray<int> indices;

        public void Execute(int line)
        {
            for (int cell = 0; cell < cellsPerLine; cell++)
            {
                int a = firstVertex + line * stride + cell, b = a + stride;
                int o = (line * cellsPerLine + cell) * 6;
                indices[o] = a; indices[o + 1] = b; indices[o + 2] = a + 1;
                indices[o + 3] = a + 1; indices[o + 4] = b; indices[o + 5] = b + 1;
            }
        }
    }
}
