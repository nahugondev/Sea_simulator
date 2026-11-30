using SeaSim.Environment;
using Unity.Mathematics;
using UnityEngine;

namespace SeaSim.CameraControl
{
    /// <summary>
    /// Keeps a camera in the water the fish swim in: out of the rock, the sand, the wreck and the corals (the swimming
    /// space's distance field), and below the top of the swimming zone. Beyond it the underwater effects stop and the
    /// back of the scenery shows.
    /// </summary>
    public static class CameraBounds
    {
        /// <summary>Closest the camera comes to a solid surface (m).</summary>
        public const float Clearance = 0.5f;

        static SwimSpace swimSpace;

        /// <summary>The nearest point to <paramref name="position"/> inside the swimming zone.</summary>
        public static Vector3 Keep(Vector3 position)
        {
            if (swimSpace == null) swimSpace = Object.FindAnyObjectByType<SwimSpace>();
            if (swimSpace == null || !swimSpace.isActiveAndEnabled || !swimSpace.TryGetField(out var field)) return position;

            // Within the water's box first (its top is the top of the swimming zone)...
            var water = swimSpace.WaterBounds;
            position = Vector3.Max(water.min, Vector3.Min(water.max - Vector3.up * Clearance, position));
            // ...then out of anything solid, along the field's gradient (a few steps, for corners and deep inside).
            for (int k = 0; k < 4; k++)
            {
                float d = field.Sample(position, out float3 gradient);
                if (d >= Clearance) break;
                position += (Vector3)math.normalizesafe(gradient, new float3(0f, 1f, 0f)) * (Clearance - d);
            }
            return position;
        }

        // Domain reload is off when entering Play Mode, so statics survive from one session to the next: reset them.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() => swimSpace = null;
    }
}
