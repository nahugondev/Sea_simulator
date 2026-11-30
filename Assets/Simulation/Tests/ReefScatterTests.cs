using NUnit.Framework;
using SeaSim.Environment;
using UnityEditor;
using UnityEngine;

namespace SeaSim.Tests
{
    /// <summary>Grows a small reef on a default enclave and checks the placement rules.</summary>
    public class ReefScatterTests
    {
        GameObject enclaveObject, reefObject;
        Material material;
        Mesh coralMesh;
        FishEnclave enclave;
        ReefScatter reef;

        [SetUp]
        public void SetUp()
        {
            enclaveObject = new GameObject("Test enclave");
            enclave = enclaveObject.AddComponent<FishEnclave>(); // builds its mesh on enable (edit mode)

            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            coralMesh = Object.Instantiate(cube.GetComponent<MeshFilter>().sharedMesh);
            Object.DestroyImmediate(cube);
            // Pivot at the base, like the coral models: a 0.5 m cube standing on the origin.
            coralMesh.vertices = System.Array.ConvertAll(coralMesh.vertices, v => v * 0.5f + new Vector3(0f, 0.25f, 0f));
            coralMesh.RecalculateBounds();
            material = new Material(Shader.Find("SeaSim/ReefInstanced"));

            reefObject = new GameObject("Test reef");
            reef = reefObject.AddComponent<ReefScatter>();
            var so = new SerializedObject(reef);
            so.FindProperty("enclave").objectReferenceValue = enclave;
            var list = so.FindProperty("species");
            list.arraySize = 2;
            SetSpecies(list.GetArrayElementAtIndex(0), ReefKind.Coral, coralMesh, GeneratedShape.None);
            SetSpecies(list.GetArrayElementAtIndex(1), ReefKind.Algae, null, GeneratedShape.SeagrassTuft);
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        void SetSpecies(SerializedProperty e, ReefKind kind, Mesh mesh, GeneratedShape shape)
        {
            e.FindPropertyRelative("kind").enumValueIndex = (int)kind;
            e.FindPropertyRelative("mesh").objectReferenceValue = mesh;
            e.FindPropertyRelative("generatedShape").enumValueIndex = (int)shape;
            e.FindPropertyRelative("material").objectReferenceValue = material;
            e.FindPropertyRelative("surfaces").intValue = (int)(ReefSurface.Floor | ReefSurface.Walls);
            e.FindPropertyRelative("abundance").floatValue = 1f;
            e.FindPropertyRelative("slopeRange").vector2Value = new Vector2(-1f, 1f);
            e.FindPropertyRelative("alignToSurface").floatValue = 0.5f;
            e.FindPropertyRelative("scaleRange").vector2Value = new Vector2(0.8f, 1.6f);
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(reefObject);
            Object.DestroyImmediate(enclaveObject);
            Object.DestroyImmediate(material);
            Object.DestroyImmediate(coralMesh);
        }

        [Test]
        public void Reef_NeverReachesIntoTheSwimmingVolume()
        {
            reef.BuildNow();
            Assume.That(reef.CountOf(ReefKind.Coral), Is.GreaterThan(50), reef.Report);
            var swim = enclave.SwimVolume;
            foreach (var matrix in reef.Placed[0])
            {
                // Every corner of the colony's box stays outside the swimming volume.
                var b = coralMesh.bounds;
                for (int corner = 0; corner < 8; corner++)
                {
                    var local = new Vector3((corner & 1) == 0 ? b.min.x : b.max.x, (corner & 2) == 0 ? b.min.y : b.max.y,
                                            (corner & 4) == 0 ? b.min.z : b.max.z);
                    Assert.IsFalse(swim.Contains(matrix.MultiplyPoint3x4(local)), "a coral reaches into the swimming volume");
                }
            }
        }

        [Test]
        public void Reef_IsTheSameForTheSameSeed()
        {
            reef.BuildNow();
            var first = (Matrix4x4[])reef.Placed[0].Clone();
            reef.BuildNow();
            var second = reef.Placed[0];
            Assert.AreEqual(first.Length, second.Length);
            for (int i = 0; i < first.Length; i++) Assert.AreEqual(first[i], second[i]);
        }

        [Test]
        public void Reef_ZeroDensityGrowsNoCoral()
        {
            reef.FloorCoralDensity = 0f;
            reef.WallCoralDensity = 0f;
            reef.BuildNow();
            Assert.AreEqual(0, reef.CountOf(ReefKind.Coral));
            Assert.Greater(reef.CountOf(ReefKind.Algae), 0, "algae have their own density");
        }

        [Test]
        public void Reef_GrowsOnObjects()
        {
            // A flat slab lying on the sand, below the swimming volume.
            var slab = GameObject.CreatePrimitive(PrimitiveType.Cube);
            try
            {
                float bottom = enclave.SwimVolume.min.y;
                slab.transform.position = new Vector3(0f, bottom - 1.5f, 0f);
                slab.transform.localScale = new Vector3(10f, 0.5f, 10f);
                var so = new SerializedObject(reef);
                so.FindProperty("floorCoralDensity").floatValue = 0f;
                so.FindProperty("wallCoralDensity").floatValue = 0f;
                so.FindProperty("objectCoralDensity").floatValue = 100f;
                var grow = so.FindProperty("growOn");
                grow.arraySize = 1;
                grow.GetArrayElementAtIndex(0).objectReferenceValue = slab.GetComponent<MeshFilter>();
                so.FindProperty("species").GetArrayElementAtIndex(0).FindPropertyRelative("surfaces").intValue = (int)ReefSurface.Objects;
                so.ApplyModifiedPropertiesWithoutUndo();
                reef.BuildNow();
                Assert.Greater(reef.CountOf(ReefKind.Coral), 10, reef.Report);
                foreach (var matrix in reef.Placed[0])
                {
                    var p = matrix.MultiplyPoint3x4(Vector3.zero);
                    Assert.Less(Mathf.Abs(p.x), 5.5f, "corals grow on the slab only");
                    Assert.Less(Mathf.Abs(p.z), 5.5f, "corals grow on the slab only");
                }
            }
            finally { Object.DestroyImmediate(slab); }
        }

        [Test]
        public void Enclave_RockNeverEntersTheSwimmingVolume()
        {
            var swim = enclave.SwimVolume;
            var vertices = enclave.Mesh.vertices;
            Assume.That(vertices.Length, Is.GreaterThan(1000));
            int inside = 0;
            foreach (var v in vertices)
                if (swim.Contains(enclaveObject.transform.TransformPoint(v))) inside++;
            Assert.AreEqual(0, inside, "enclave vertices inside the swimming volume");
        }

        [Test]
        public void Reef_MoreDensityGrowsMoreCorals()
        {
            reef.WallCoralDensity = 5f;
            reef.BuildNow();
            int sparse = reef.CountOf(ReefKind.Coral);
            reef.WallCoralDensity = 40f;
            reef.BuildNow();
            Assert.Greater(reef.CountOf(ReefKind.Coral), sparse);
        }
    }
}
