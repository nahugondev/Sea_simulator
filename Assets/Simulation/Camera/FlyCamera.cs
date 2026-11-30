using UnityEngine;
using UnityEngine.InputSystem;

namespace SeaSim.CameraControl
{
    /// <summary>
    /// Simple free-fly camera for exploring the simulation.
    /// Hold right mouse button to look around; WASD/ZQSD (physical key positions) to move,
    /// E/Space up, Q/Ctrl down (physical positions), Shift to go faster, mouse wheel to change speed.
    /// </summary>
    public class FlyCamera : MonoBehaviour
    {
        [SerializeField] float moveSpeed = 6f;
        [SerializeField] float boostMultiplier = 3f;
        [SerializeField] float lookSensitivity = 0.12f;
        [SerializeField] float smoothing = 10f;

        Vector3 velocity;
        float yaw, pitch;

        /// <summary>Movement speed (m/s), also changed with the mouse wheel.</summary>
        public float MoveSpeed { get => moveSpeed; set => moveSpeed = Mathf.Clamp(value, 0.5f, 100f); }
        /// <summary>Degrees turned per pixel of mouse movement.</summary>
        public float LookSensitivity { get => lookSensitivity; set => lookSensitivity = Mathf.Max(0.01f, value); }
        bool looking;

        void OnEnable()
        {
            var e = transform.eulerAngles;
            yaw = e.y;
            pitch = e.x > 180f ? e.x - 360f : e.x;
        }

        void Update()
        {
            var kb = Keyboard.current;
            var mouse = Mouse.current;
            if (kb == null || mouse == null) return;

            // A look that started in the scene goes on over the interface; one cannot start over it.
            if (!mouse.rightButton.isPressed) looking = false;
            else if (mouse.rightButton.wasPressedThisFrame) looking = !InterfaceFocus.PointerOver;
            if (looking)
            {
                Vector2 d = mouse.delta.ReadValue() * lookSensitivity;
                yaw += d.x;
                pitch = Mathf.Clamp(pitch - d.y, -89f, 89f);
                transform.rotation = Quaternion.Euler(pitch, yaw, 0f);
            }

            float scroll = mouse.scroll.ReadValue().y;
            if (Mathf.Abs(scroll) > 0.01f && !InterfaceFocus.PointerOver)
                moveSpeed = Mathf.Clamp(moveSpeed * (scroll > 0 ? 1.15f : 1f / 1.15f), 0.5f, 100f);

            // Key bindings use physical positions, so WASD on QWERTY == ZQSD on AZERTY.
            Vector3 input = Vector3.zero;
            if (kb.wKey.isPressed) input.z += 1;
            if (kb.sKey.isPressed) input.z -= 1;
            if (kb.dKey.isPressed) input.x += 1;
            if (kb.aKey.isPressed) input.x -= 1;
            if (kb.eKey.isPressed || kb.spaceKey.isPressed) input.y += 1;
            if (kb.qKey.isPressed || kb.leftCtrlKey.isPressed) input.y -= 1;

            float speed = moveSpeed * (kb.leftShiftKey.isPressed ? boostMultiplier : 1f);
            Vector3 target = transform.TransformDirection(input.normalized) * speed;
            velocity = Vector3.Lerp(velocity, target, 1f - Mathf.Exp(-smoothing * Time.unscaledDeltaTime));
            // Never out of the water the fish swim in: it slides along the rock and stops at the top of the zone.
            Vector3 wanted = transform.position + velocity * Time.unscaledDeltaTime;
            Vector3 kept = CameraBounds.Keep(wanted);
            if (kept != wanted) velocity -= Vector3.Project(velocity, wanted - kept); // no pushing on against the edge
            transform.position = kept;
        }
    }
}
