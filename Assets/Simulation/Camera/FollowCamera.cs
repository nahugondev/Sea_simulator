using System.Collections.Generic;
using SeaSim.Environment;
using SeaSim.Fish;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.InputSystem;

namespace SeaSim.CameraControl
{
    /// <summary>
    /// Follows one fish or one shark from behind, on the same camera as the <see cref="FlyCamera"/> (which is switched
    /// off meanwhile).
    /// - Pick the animal by clicking on it in the scene (the one nearest the line under the pointer), or a random one
    ///   of a kind (<see cref="Kinds"/>: each species, then the sharks) with <see cref="FollowRandom"/>.
    /// - While following: the wheel sets the distance, moving the mouse turns around the animal, and Escape or a
    ///   movement key lets go (the free camera starts again from where this one is).
    /// The camera never goes into the rock: it is pulled toward the animal where the swimming space's distance field
    /// says there is rock.
    /// </summary>
    [DefaultExecutionOrder(1000)] // after the fish and the sharks have moved this frame
    [RequireComponent(typeof(Camera))]
    public class FollowCamera : MonoBehaviour
    {
        [Tooltip("Distance kept behind the animal at first, in its body lengths.")]
        [SerializeField, Min(1f)] float startDistance = 6f;
        [Tooltip("Height of the view above the animal's path at first (degrees).")]
        [SerializeField, Range(-30f, 60f)] float startPitch = 12f;
        [Tooltip("How quickly the camera catches up with the animal (1/s).")]
        [SerializeField, Min(0.1f)] float followSharpness = 5f;
        [Tooltip("How quickly the camera turns behind the animal when it changes course (1/s).")]
        [SerializeField, Min(0.1f)] float headingSharpness = 1.5f;
        [Tooltip("Largest angle (degrees) between the pointer and a fish for a click to pick it.")]
        [SerializeField, Range(0.2f, 5f)] float pickAngle = 1.2f;

        /// <summary>The kind of animals that can be followed: each species by name, then "Requin".</summary>
        public IReadOnlyList<string> Kinds { get { BuildKinds(); return kindNames; } }
        /// <summary>The scientific name of each kind in <see cref="Kinds"/> ("" when there is none).</summary>
        public IReadOnlyList<string> KindScientificNames { get { BuildKinds(); return kindScientific; } }
        /// <summary>True while an animal is followed.</summary>
        public bool Following => following;
        /// <summary>Name of the kind followed ("" when none).</summary>
        public string TargetName => following ? targetName : "";

        const string SharkName = "Shark";

        FlyCamera flyCamera;
        readonly List<string> kindNames = new List<string>();
        readonly List<string> kindScientific = new List<string>();
        readonly List<FishSpecies> kindSpecies = new List<FishSpecies>(); // null for the sharks

        bool following;
        string targetName;
        FishSchool school;      // the fish's school and index in it, or
        int fishIndex;
        FishPredator predator;  // the shark
        FishSpecies species;

        float distance, yawOffset, pitch;
        Vector3 heading = Vector3.forward;

        void Awake() => flyCamera = GetComponent<FlyCamera>();

        void OnDisable() => Release();

        // ------------------------------------------------------------------ choosing

        void BuildKinds()
        {
            kindNames.Clear();
            kindScientific.Clear();
            kindSpecies.Clear();
            var all = new List<FishSpecies>();
            foreach (var s in FishSchool.Active)
                if (s != null && s.Species != null && !all.Contains(s.Species)) all.Add(s.Species);
            all.Sort((a, b) => string.CompareOrdinal(a.DisplayName, b.DisplayName));
            foreach (var sp in all) { kindNames.Add(sp.DisplayName); kindScientific.Add(sp.scientificName ?? ""); kindSpecies.Add(sp); }
            if (FishPredator.Active.Count > 0) { kindNames.Add(SharkName); kindScientific.Add(""); kindSpecies.Add(null); }
        }

        /// <summary>Follows a random animal of kind <paramref name="kind"/> (an index in <see cref="Kinds"/>).</summary>
        public bool FollowRandom(int kind)
        {
            BuildKinds();
            if (kind < 0 || kind >= kindNames.Count) return false;
            var sp = kindSpecies[kind];
            if (sp == null)
            {
                var sharks = FishPredator.Active;
                if (sharks.Count == 0) return false;
                return Begin(null, 0, sharks[UnityEngine.Random.Range(0, sharks.Count)]);
            }
            // A random fish among every school of that species.
            int total = 0;
            foreach (var s in FishSchool.Active) if (s.Species == sp) total += s.FishCount;
            if (total == 0) return false;
            int pick = UnityEngine.Random.Range(0, total);
            foreach (var s in FishSchool.Active)
            {
                if (s.Species != sp) continue;
                if (pick < s.FishCount) return Begin(s, pick, null);
                pick -= s.FishCount;
            }
            return false;
        }

        /// <summary>Follows the animal nearest the line through this screen point, if one is close enough to it.</summary>
        public bool TryPick(Vector2 screenPoint)
        {
            var cam = GetComponent<Camera>();
            var ray = cam.ScreenPointToRay(screenPoint);
            float3 o = ray.origin, d = ray.direction;
            float tan = math.tan(math.radians(pickAngle));
            float bestT = float.MaxValue;
            FishSchool bestSchool = null;
            int bestIndex = -1;
            FishPredator bestShark = null;

            bool Near(float3 p, float length, out float t)
            {
                t = math.dot(p - o, d);
                if (t <= 0.1f || t > cam.farClipPlane) return false;
                float off = math.length(p - o - d * t);
                return off < math.max(tan * t, 0.6f * length);
            }

            foreach (var s in FishSchool.Active)
            {
                if (s == null || s.FishCount == 0) continue;
                var positions = s.Positions;
                var lengths = s.Lengths;
                for (int i = 0; i < positions.Length; i++)
                    if (Near(positions[i], lengths[i], out float t) && t < bestT) { bestT = t; bestSchool = s; bestIndex = i; bestShark = null; }
            }
            foreach (var p in FishPredator.Active)
            {
                var state = p.State;
                if (Near(state.position, state.length, out float t) && t < bestT) { bestT = t; bestShark = p; bestSchool = null; }
            }
            if (bestShark != null) return Begin(null, 0, bestShark);
            if (bestSchool != null) return Begin(bestSchool, bestIndex, null);
            return false;
        }

        bool Begin(FishSchool fishSchool, int index, FishPredator shark)
        {
            bool wasFollowing = following;
            school = fishSchool;
            fishIndex = index;
            predator = shark;
            species = fishSchool != null ? fishSchool.Species : null;
            targetName = shark != null ? SharkName : species.DisplayName;
            if (!TryGetTarget(out _, out float3 velocity, out float length)) return false;
            following = true;
            if (flyCamera != null) flyCamera.enabled = false;
            // A new animal: start from behind it, at a distance suited to its size.
            distance = math.max(startDistance * length, 0.5f);
            yawOffset = 0f;
            pitch = startPitch;
            if (!wasFollowing || math.lengthsq(velocity) > 1e-6f) heading = math.normalizesafe(velocity, new float3(0, 0, 1));
            return true;
        }

        /// <summary>Lets go of the animal: the free camera takes over from where this one is.</summary>
        public void Release()
        {
            if (!following) return;
            following = false;
            school = null;
            predator = null;
            if (flyCamera != null) flyCamera.enabled = true;
        }

        bool TryGetTarget(out float3 position, out float3 velocity, out float length)
        {
            position = velocity = 0f;
            length = 1f;
            if (predator != null)
            {
                var state = predator.State;
                position = state.position;
                velocity = state.velocity;
                length = state.length;
                return true;
            }
            if (school == null || !school.isActiveAndEnabled) return false;
            // After a respawn (a new fish count) the index may be gone: follow another fish of the same school.
            if (fishIndex >= school.FishCount)
            {
                if (school.FishCount == 0) return false;
                fishIndex = UnityEngine.Random.Range(0, school.FishCount);
            }
            var positions = school.Positions;
            if (fishIndex >= positions.Length) return false;
            position = positions[fishIndex];
            velocity = school.Velocities[fishIndex];
            length = school.Lengths[fishIndex];
            return true;
        }

        // ------------------------------------------------------------------ every frame

        void Update()
        {
            var mouse = Mouse.current;
            var keyboard = Keyboard.current;
            if (mouse == null || keyboard == null) return;

            // While following, this camera runs the cursor (the free camera is off).
            if (following) MouseLook.UpdateCursor();

            // A click in the scene picks an animal: the one at the centre of the screen while the mouse looks around
            // (the cursor is captured), the one under the pointer while the menu is open. A click that only captured
            // the cursor picks nothing.
            if (mouse.leftButton.wasPressedThisFrame && !InterfaceFocus.PointerOver && MouseLook.CaptureClickFrame != Time.frameCount)
            {
                if (MouseLook.Active) TryPick(new Vector2(Screen.width * 0.5f, Screen.height * 0.5f));
                else if (InterfaceFocus.MenuOpen) TryPick(mouse.position.ReadValue());
            }
            if (!following) return;

            // Escape or a movement key lets go.
            if (keyboard.escapeKey.wasPressedThisFrame && InterfaceFocus.EscapeFree) { Release(); return; }
            if (keyboard.wKey.isPressed || keyboard.aKey.isPressed || keyboard.sKey.isPressed || keyboard.dKey.isPressed
                || keyboard.qKey.isPressed || keyboard.eKey.isPressed) { Release(); return; }

            // Wheel: distance. Moving the mouse: turn around the animal.
            float scroll = mouse.scroll.ReadValue().y;
            if (Mathf.Abs(scroll) > 0.01f && !InterfaceFocus.PointerOver)
                distance *= scroll > 0f ? 1f / 1.15f : 1.15f;
            Vector2 delta = MouseLook.Delta(flyCamera != null ? flyCamera.LookSensitivity : 0.12f);
            yawOffset += delta.x;
            pitch = Mathf.Clamp(pitch - delta.y, -60f, 80f);
        }

        void LateUpdate()
        {
            if (!following) return;
            if (!TryGetTarget(out float3 p, out float3 v, out float length)) { Release(); return; }
            distance = Mathf.Clamp(distance, math.max(1.5f * length, 0.3f), math.max(60f * length, 20f));
            float dt = Time.unscaledDeltaTime;

            // Turn behind the animal gradually: fish change course all the time, the view should not jerk.
            if (math.lengthsq(v) > 1e-6f)
                heading = Vector3.Slerp(heading, math.normalize(v), 1f - Mathf.Exp(-headingSharpness * dt));
            float yaw = Mathf.Atan2(heading.x, heading.z) * Mathf.Rad2Deg;
            Vector3 target = (Vector3)p;
            Vector3 desired = target + Quaternion.Euler(pitch, yaw + yawOffset, 0f) * Vector3.back * distance;
            desired = OutOfRock(target, desired);

            float k = 1f - Mathf.Exp(-followSharpness * dt);
            transform.position = CameraBounds.Keep(PushOutOfRock(Vector3.Lerp(transform.position, desired, k)));
            var look = Quaternion.LookRotation(target - transform.position, Vector3.up);
            transform.rotation = Quaternion.Slerp(transform.rotation, look, 1f - Mathf.Exp(-3f * followSharpness * dt));
        }

        SwimSpace swimSpace;
        /// <summary>Closest the camera comes to the rock (m).</summary>
        const float RockClearance = 0.3f;

        bool TryGetField(out DistanceField field)
        {
            if (swimSpace == null) swimSpace = FindAnyObjectByType<SwimSpace>();
            field = default;
            return swimSpace != null && swimSpace.TryGetField(out field);
        }

        /// <summary>The place to aim for: pulled toward the animal while it would be in (or right against) the rock.</summary>
        Vector3 OutOfRock(Vector3 target, Vector3 desired)
        {
            if (!TryGetField(out var field)) return desired;
            for (int k = 0; k < 8 && field.Sample(desired, out _) < RockClearance; k++)
                desired = Vector3.Lerp(desired, target, 0.3f);
            return desired;
        }

        /// <summary>On the way there too: pushed out of the rock along the field's gradient.</summary>
        Vector3 PushOutOfRock(Vector3 position)
        {
            if (!TryGetField(out var field)) return position;
            float d = field.Sample(position, out float3 gradient);
            if (d < RockClearance) position += (Vector3)math.normalizesafe(gradient, new float3(0f, 1f, 0f)) * (RockClearance - d);
            return position;
        }
    }
}
