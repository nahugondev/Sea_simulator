using NUnit.Framework;
using SeaSim.Fish;
using UnityEngine;

namespace SeaSim.Tests
{
    /// <summary>How a school of fish living in anemones is split into groups (one anemone per group).</summary>
    public class AnemoneHomeTests
    {
        FishSpecies species;

        [SetUp]
        public void SetUp()
        {
            species = ScriptableObject.CreateInstance<FishSpecies>();
            species.home = HomeSettings.Default;
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(species);

        [Test]
        public void SchoolingSpecies_NeedNoAnemone()
        {
            species.home.livesInAnemone = false;
            Assert.AreEqual(0, species.AnemoneGroups(500));
        }

        [Test]
        public void Groups_AverageTheGroupSize()
        {
            species.home.livesInAnemone = true;
            species.home.groupSize = 3.5f;
            int groups = species.AnemoneGroups(700);
            Assert.AreEqual(200, groups);
            // The simulation gives fish k the group k * groups / count: every group gets 3 or 4 fish.
            var sizes = new int[groups];
            for (int k = 0; k < 700; k++) sizes[(int)((long)k * groups / 700)]++;
            foreach (int size in sizes) Assert.That(size, Is.InRange(3, 4));
        }

        [Test]
        public void SmallSchool_StillGetsOneAnemone()
        {
            species.home.livesInAnemone = true;
            Assert.AreEqual(1, species.AnemoneGroups(1));
            Assert.AreEqual(0, species.AnemoneGroups(0));
        }
    }
}
