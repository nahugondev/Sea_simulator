using NUnit.Framework;
using SeaSim.Environment;
using Unity.Mathematics;
using UnityEngine;

namespace SeaSim.Tests
{
    /// <summary>Builds the distance field of a default enclave and checks what the fish will read from it.</summary>
    public class SwimSpaceTests
    {
        GameObject enclaveObject;
        FishEnclave enclave;
        SwimSpace space;

        [SetUp]
        public void SetUp()
        {
            enclaveObject = new GameObject("Test enclave");
            enclave = enclaveObject.AddComponent<FishEnclave>(); // builds its mesh on enable (edit mode)
            space = enclaveObject.AddComponent<SwimSpace>();
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(enclaveObject);

        DistanceField Field()
        {
            Assert.That(space.TryGetField(out var field), Is.True, "the field was not built");
            return field;
        }

        [Test]
        public void OpenWater_IsFarFromAnySurface()
        {
            var field = Field();
            var swim = enclave.SwimVolume;
            float d = field.Sample(swim.center, out _);
            Assert.That(d, Is.GreaterThan(0.4f * swim.extents.y), "the middle of the volume should be open water");
        }

        [Test]
        public void RockSurface_IsAtZero()
        {
            var field = Field();
            var mesh = enclave.Mesh;
            var vertices = mesh.vertices;
            var rock = mesh.GetIndices(0);
            float top = enclave.SwimVolume.max.y;
            var shape = enclave.Shape;
            int n = 0;
            float sum = 0f, max = 0f;
            for (int k = 0; k < rock.Length; k += 101)
            {
                var local = vertices[rock[k]];
                var v = enclave.transform.TransformPoint(local);
                if (v.y > top) continue; // the grid stops just above the volume
                if (local.y < shape.SandHeight(local.x, local.z) + 0.3f) continue; // the foot of the cliffs is buried
                float d = math.abs(field.Sample(v, out _));
                sum += d;
                max = math.max(max, d);
                n++;
            }
            Assume.That(n, Is.GreaterThan(100));
            Assert.That(sum / n, Is.LessThan(0.1f), "mean distance at the rock surface");
            Assert.That(max, Is.LessThan(0.5f), "largest distance at the rock surface");
        }

        [Test]
        public void BelowTheSand_IsSolid_AndAboveIt_PointsUp()
        {
            var field = Field();
            var swim = enclave.SwimVolume;
            // Straight down from the middle: water, then the sand.
            float3 p = swim.center;
            float lastPositive = p.y;
            while (p.y > swim.min.y - 10f && field.Sample(p, out _) > 0f) { lastPositive = p.y; p.y -= 0.1f; }
            Assert.That(p.y, Is.LessThan(swim.min.y), "the sand lies below the swimming volume");
            Assert.That(field.Sample(new float3(p.x, p.y - 0.3f, p.z), out _), Is.LessThan(0f), "just under the sand is solid");
            field.Sample(new float3(p.x, lastPositive + 1f, p.z), out float3 gradient);
            Assert.That(math.normalizesafe(gradient).y, Is.GreaterThan(0.8f), "above the sand, away from it is up");
        }

        [Test]
        public void Water_ReachesBeyondTheSwimmingVolume_ButStopsAtTheCliffs()
        {
            var field = Field();
            var swim = enclave.SwimVolume;
            float3 dir = new float3(1f, 0f, 0f);
            float t = 0f;
            while (t < 200f && field.Sample((float3)swim.center + dir * t, out _) > 0f) t += 0.25f;
            Assert.That(t, Is.GreaterThan(swim.extents.x), "water reaches past the volume's side");
            Assert.That(t, Is.LessThan(150f), "and ends at the cliffs");
            Assert.That(space.WaterBounds.max.y, Is.EqualTo(swim.max.y).Within(1e-3f), "fish stay below the volume's top");
        }
    }
}
