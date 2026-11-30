using UnityEngine;

namespace SeaSim.Fish
{
    /// <summary>
    /// Everything that defines a fish species: look, swimming, schooling and predator response.
    /// Several <see cref="FishSchool"/> components can share a species, and a scene can mix species
    /// by using one school per species.
    /// Distances and speeds are expressed in body lengths (BL) whenever it makes biological sense,
    /// so a bigger species automatically swims faster and keeps proportionally larger gaps.
    /// </summary>
    [CreateAssetMenu(menuName = "SeaSim/Fish Species", fileName = "FishSpecies")]
    public class FishSpecies : ScriptableObject
    {
        [Tooltip("Name shown to the viewer (e.g. in the in-game menu). The asset name is used when left empty.")]
        public string displayName;
        [Tooltip("Scientific name shown under it: the species, or only the genus or family when the model is not identified for sure.")]
        public string scientificName;

        [Header("Look")]
        public Material material;
        [Tooltip("3D model of the fish (prefab or model asset, one static mesh). It is re-oriented, centred and scaled " +
                 "to a length of 1 automatically; the swimming wave is applied by the shader.")]
        public GameObject model;
        [Tooltip("Direction the fish's nose points to, in the model's own mesh space.")]
        public Vector3 modelForward = Vector3.forward;
        [Tooltip("Direction of the fish's back (dorsal side), in the model's own mesh space.")]
        public Vector3 modelUp = Vector3.up;
        [Tooltip("Average fish length in metres.")]
        [Min(0.01f)] public float length = 0.3f;
        [Tooltip("Size difference between adults (fraction of the length, both ways).")]
        [Range(0f, 0.5f)] public float sizeVariation = 0.2f;
        [Tooltip("Share of young fish in each school. Everything is set in body lengths (speed, spacing, collisions), " +
                 "so smaller fish automatically swim slower and keep smaller gaps.")]
        [Range(0f, 1f)] public float juvenileShare = 0.25f;
        [Tooltip("Size range of the young fish, as a fraction of the standard length (min, max).")]
        public Vector2 juvenileSize = new Vector2(0.3f, 0.45f);

        /// <summary>The name to show: <see cref="displayName"/>, or the asset name.</summary>
        public string DisplayName => string.IsNullOrWhiteSpace(displayName) ? name : displayName;

        /// <summary>Length (m) of the largest fish this species can have.</summary>
        public float MaxLength => length * Mathf.Max(1f + sizeVariation, juvenileSize.y);

        public SwimSettings swimming = SwimSettings.Default;
        public BoidSettings schooling = BoidSettings.Default;
        public EscapeSettings escape = EscapeSettings.Default;
        public HomeSettings home = HomeSettings.Default;

        /// <summary>The behaviour settings, packed for the simulation jobs.</summary>
        public SpeciesData ToData() => new SpeciesData
        {
            boids = schooling, swim = swimming, escape = escape, home = home,
            livesInAnemone = home.livesInAnemone ? 1 : 0,
        };

        /// <summary>
        /// Number of anemones a school of <paramref name="fishCount"/> of this species needs: one per group. The reef
        /// places that many, and the simulation spreads the school over them in the same number of groups.
        /// </summary>
        public int AnemoneGroups(int fishCount)
            => !home.livesInAnemone || fishCount <= 0 ? 0 : Mathf.Max(1, Mathf.CeilToInt(fishCount / Mathf.Max(1f, home.groupSize)));
    }

    /// <summary>Per-species settings as read by the jobs (one entry per species, indexed by each fish's species index).</summary>
    public struct SpeciesData
    {
        public BoidSettings boids;
        public SwimSettings swim;
        public EscapeSettings escape;
        public HomeSettings home;
        public int livesInAnemone; // home.livesInAnemone as an int (read in Burst jobs)
    }

    /// <summary>
    /// Fish that live in a sea anemone instead of schooling, like clownfish: each small group (a breeding pair and a
    /// few young) keeps to its own anemone, swims around it, and hides in its tentacles when a predator comes.
    /// </summary>
    [System.Serializable]
    public struct HomeSettings
    {
        [Tooltip("Lives in a sea anemone (like clownfish) instead of schooling. The reef grows one anemone per group.")]
        public bool livesInAnemone;
        [Tooltip("Average number of fish sharing one anemone (in the wild: a breeding pair and a few young, 2 to 6).")]
        [Range(1f, 8f)] public float groupSize;
        [Tooltip("How far from its anemone a fish ventures (BL).")]
        [Min(1f)] public float homeRange;
        [Tooltip("How strongly a fish is drawn back once beyond its range, and drawn into the tentacles when alarmed.")]
        [Min(0f)] public float homeWeight;
        [Tooltip("How much a fish still follows its group mates (0 = not at all, 1 = like a schooling fish).")]
        [Range(0f, 1f)] public float schooling;

        public static HomeSettings Default => new HomeSettings
        {
            livesInAnemone = false,
            groupSize = 3.5f,
            homeRange = 6f,
            homeWeight = 4f,
            schooling = 0.15f,
        };
    }

    /// <summary>How an individual fish moves. Speeds in body lengths per second (BL/s).</summary>
    [System.Serializable]
    public struct SwimSettings
    {
        [Header("Speed (BL/s)")]
        [Tooltip("Preferred cruising speed. Small fish typically cruise at 2-4 BL/s.")]
        [Min(0f)] public float cruiseSpeed;
        [Tooltip("Per-fish variation of the cruising speed (individual 'personality').")]
        [Range(0f, 0.5f)] public float speedVariation;
        [Min(0f)] public float minSpeed;
        [Tooltip("Top speed during an escape burst.")]
        [Min(0f)] public float burstSpeed;

        [Header("Burst and glide")]
        [Tooltip("Acceleration while the tail is beating (BL/s²).")]
        [Min(0f)] public float thrustAcceleration;
        [Tooltip("Speed lost per second while gliding (fraction of the current speed).")]
        [Range(0f, 3f)] public float glideDrag;
        [Tooltip("Speed band around the desired speed: beat up to +band, glide down to -band. 0 = continuous swimming.")]
        [Range(0f, 0.5f)] public float glideBand;
        [Tooltip("Distance travelled per tail beat (BL). Tail beat frequency = speed / stride.")]
        [Range(0.3f, 1.5f)] public float strideLength;

        [Header("Turning (BL)")]
        [Tooltip("Minimum turning radius while cruising.")]
        [Min(0.01f)] public float cruiseTurnRadius;
        [Tooltip("Minimum turning radius when panicked (fish are much more agile when escaping).")]
        [Min(0.01f)] public float escapeTurnRadius;

        public static SwimSettings Default => new SwimSettings
        {
            cruiseSpeed = 3f,
            speedVariation = 0.15f,
            minSpeed = 1f,
            burstSpeed = 10f,
            thrustAcceleration = 6f,
            glideDrag = 0.8f,
            glideBand = 0.1f,
            strideLength = 0.7f,
            cruiseTurnRadius = 1f,
            escapeTurnRadius = 0.2f,
        };
    }

    /// <summary>Schooling rules (boids) shared by a species.</summary>
    [System.Serializable]
    public struct BoidSettings
    {
        [Header("Perception")]
        [Tooltip("Max distance (m) at which neighbours can be noticed.")]
        [Min(0.1f)] public float perceptionRadius;
        [Range(30f, 360f)] public float fieldOfView;
        [Tooltip("Number of nearest neighbours each fish follows. Real schools and flocks interact with a fixed number " +
                 "of neighbours (about 7) rather than with everyone within a distance (topological interaction).")]
        [Range(1, 16)] public int topologicalNeighbours;
        [Tooltip("Max fish inspected per neighbour search (performance safety net).")]
        [Range(8, 256)] public int maxCandidates;

        [Header("Body (in fish lengths)")]
        [Tooltip("Radius of the capsule approximating the body.")]
        [Range(0.01f, 0.5f)] public float bodyRadius;
        [Tooltip("Height of the body section relative to its width (1 = round section). Deep-bodied fish or fish with " +
                 "large dorsal and anal fins need more than 1, so they never overlap vertically while still swimming " +
                 "close side by side. Values below 1 are treated as 1.")]
        [Range(1f, 10f)] public float bodyHeightRatio;
        [Tooltip("Free space each fish tries to keep around its body.")]
        [Range(0f, 2f)] public float personalSpace;
        [Tooltip("How much of an overlap between two bodies is pushed out each frame (0 = none, 1 = all).")]
        [Range(0f, 1f)] public float collisionStiffness;

        [Header("Weights")]
        [Tooltip("Max steering acceleration (BL/s²).")]
        [Min(0f)] public float maxSteerForce;
        public float separationWeight;
        public float alignmentWeight;
        public float cohesionWeight;
        [Tooltip("How much a fish adopts the average speed of its neighbours (0..1).")]
        [Range(0f, 1f)] public float speedMatching;
        public float wanderWeight;
        [Tooltip("Fish prefer swimming horizontally: damps vertical velocity.")]
        public float levelingWeight;
        public float boundsWeight;

        [Header("Other species")]
        [Tooltip("Distance (BL) within which fish of another species are steered away from. Schools only form within a " +
                 "species, so this is what makes two schools of different species avoid or cross each other instead of merging.")]
        [Min(0f)] public float otherSpeciesDistance;
        public float otherSpeciesWeight;

        public static BoidSettings Default => new BoidSettings
        {
            otherSpeciesDistance = 2.5f,
            otherSpeciesWeight = 2.5f,
            perceptionRadius = 2.2f,
            fieldOfView = 290f,
            topologicalNeighbours = 7,
            maxCandidates = 96,
            bodyRadius = 0.09f,
            bodyHeightRatio = 1f,
            personalSpace = 0.8f,
            collisionStiffness = 0.9f,
            maxSteerForce = 12f,
            separationWeight = 3.5f,
            alignmentWeight = 1.8f,
            cohesionWeight = 0.7f,
            speedMatching = 0.5f,
            wanderWeight = 0.1f,
            levelingWeight = 0.8f,
            boundsWeight = 3f,
        };
    }

    /// <summary>How fish detect predators and how the alarm spreads through the school.</summary>
    [System.Serializable]
    public struct EscapeSettings
    {
        [Tooltip("Distance (m) from the predator's body at which a fish notices it. In metres, not body lengths: the " +
                 "predator's size and silhouette, not the prey's size, set how far away it can be seen.")]
        [Min(0f)] public float alarmRange;
        [Tooltip("Fraction of a neighbour's panic passed on (must be < 1 so the alarm dies out).")]
        [Range(0f, 0.99f)] public float alarmTransmission;
        [Tooltip("How fast panic rises when neighbours panic (1/s). Sets the speed of the escape wave.")]
        [Min(0f)] public float alarmSpreadRate;
        [Tooltip("Seconds for panic to fade from 1 to 0 once the threat is gone.")]
        [Min(0.01f)] public float panicDecayTime;
        public float fleeWeight;
        [Tooltip("How much cohesion is dropped when panicked (the school opens up, 'flash expansion').")]
        [Range(0f, 1f)] public float cohesionDrop;

        public static EscapeSettings Default => new EscapeSettings
        {
            alarmRange = 4f,
            alarmTransmission = 0.9f,
            alarmSpreadRate = 12f,
            panicDecayTime = 2.5f,
            fleeWeight = 3f,
            cohesionDrop = 0.7f,
        };
    }
}
