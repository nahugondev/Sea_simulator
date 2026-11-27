using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace SeaSim.Environment
{
    /// <summary>Reef life built in code (no imported model).</summary>
    public enum GeneratedShape
    {
        /// <summary>Use the species' own mesh.</summary>
        None,
        /// <summary>A tuft of thin seagrass blades growing from one spot, as in seagrass meadows on sand.</summary>
        SeagrassTuft,
        /// <summary>A few wide, ruffled ribbons (like Sargassum or Udotea) that cling to rock.</summary>
        RibbonAlgae,
    }

    /// <summary>
    /// Algae meshes generated in code. Every shape stands on its base at the origin and grows along +Y, like the
    /// coral models, so the reef shader bends it from the base (object-space height drives the swaying). Blades are
    /// single, two-sided strips (the shader draws both faces); UV.y runs from 0 at the base to 1 at the tip. (The
    /// host anemones are modelled in Blender: Tools/Blender/build_anemone.py.)
    /// </summary>
    public static class ReefMeshBuilder
    {
        public static Mesh Build(GeneratedShape shape, int seed = 1)
        {
            switch (shape)
            {
                case GeneratedShape.SeagrassTuft: return Blades("Seagrass tuft", seed, count: 11, height: 0.4f, width: 0.014f, spread: 0.06f, lean: 0.35f, ruffle: 0f, segments: 5);
                case GeneratedShape.RibbonAlgae: return Blades("Ribbon algae", seed, count: 6, height: 0.55f, width: 0.06f, spread: 0.08f, lean: 0.5f, ruffle: 0.25f, segments: 7);
                default: return null;
            }
        }

        /// <summary>
        /// Blades fanning out from a small base: each one leans outward, curves over and gets narrower toward the
        /// tip. Lengths and lean vary per blade. ruffle twists the blade along its length (wavy ribbons).
        /// </summary>
        static Mesh Blades(string name, int seed, int count, float height, float width, float spread, float lean, float ruffle, int segments)
        {
            var rng = new Unity.Mathematics.Random((uint)(seed * 9973 + 17));
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var uvs = new List<Vector2>();
            var triangles = new List<int>();

            for (int b = 0; b < count; b++)
            {
                float angle = 2f * math.PI * (b + rng.NextFloat(-0.3f, 0.3f)) / count;
                float2 outward = new float2(math.cos(angle), math.sin(angle));
                float3 root = new float3(outward.x, 0f, outward.y) * spread * rng.NextFloat(0.2f, 1f);
                float length = height * rng.NextFloat(0.6f, 1.15f);
                float bladeLean = lean * rng.NextFloat(0.4f, 1.2f);
                float bladeWidth = width * rng.NextFloat(0.8f, 1.25f);
                // The flat side of the blade faces sideways relative to its lean, like real blades bending over.
                float3 side = new float3(-outward.y, 0f, outward.x);
                float twistPhase = rng.NextFloat(0f, 6.28f);

                int start = vertices.Count;
                for (int s = 0; s <= segments; s++)
                {
                    float t = (float)s / segments;
                    // Curves over: rises straight, then bends outward more and more.
                    float3 centre = root + new float3(outward.x, 0f, outward.y) * (bladeLean * length * t * t)
                                  + new float3(0f, length * t * (1f - 0.25f * bladeLean * t), 0f);
                    float halfWidth = 0.5f * bladeWidth * (1f - 0.75f * t * t);
                    float twist = ruffle * math.sin(t * 9f + twistPhase);
                    float3 across = math.normalize(side + new float3(outward.x, 0f, outward.y) * twist);
                    float3 tangentUp = math.normalize(new float3(outward.x, 0f, outward.y) * (2f * bladeLean * t) + new float3(0f, 1f, 0f));
                    float3 normal = math.normalize(math.cross(across, tangentUp));
                    vertices.Add(centre - across * halfWidth);
                    vertices.Add(centre + across * halfWidth);
                    normals.Add(normal);
                    normals.Add(normal);
                    uvs.Add(new Vector2(0f, t));
                    uvs.Add(new Vector2(1f, t));
                }
                for (int s = 0; s < segments; s++)
                {
                    int a = start + s * 2;
                    triangles.AddRange(new[] { a, a + 2, a + 1, a + 1, a + 2, a + 3 });
                }
            }

            var mesh = new Mesh { name = name, hideFlags = HideFlags.DontSave };
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateTangents();
            mesh.RecalculateBounds();
            return mesh;
        }
    }
}
