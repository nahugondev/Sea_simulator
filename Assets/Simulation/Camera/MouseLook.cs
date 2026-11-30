using UnityEngine;
using UnityEngine.InputSystem;

namespace SeaSim.CameraControl
{
    /// <summary>
    /// The mouse turns the camera directly, as in a game: the cursor is captured (hidden, locked to the centre of the
    /// screen) and every mouse movement turns the view. No button to hold.
    /// - Captured when the scene starts and on a click in the scene.
    /// - Freed while the menu is open (to use it), and with Escape.
    /// While captured, a click aims at the centre of the screen (see <see cref="FollowCamera"/>, which follows the fish
    /// there); the menu shows a small dot there.
    /// </summary>
    public static class MouseLook
    {
        /// <summary>True while the mouse turns the camera (the cursor is captured).</summary>
        public static bool Active => Cursor.lockState == CursorLockMode.Locked;

        /// <summary>The frame in which a click only captured the cursor (it should not also pick a fish).</summary>
        public static int CaptureClickFrame { get; private set; } = -1;

        static bool menuWasOpen, started;

        /// <summary>Called every frame by the active camera, before it reads the mouse.</summary>
        public static void UpdateCursor()
        {
            var mouse = Mouse.current;
            var keyboard = Keyboard.current;
            if (!started) { started = true; Capture(true); }

            if (InterfaceFocus.MenuOpen) { if (!menuWasOpen) Capture(false); menuWasOpen = true; return; }
            if (menuWasOpen) { menuWasOpen = false; Capture(true); } // the menu was just closed: back to looking

            if (keyboard != null && keyboard.escapeKey.wasPressedThisFrame && InterfaceFocus.EscapeFree) Capture(false);
            else if (!Active && mouse != null && mouse.leftButton.wasPressedThisFrame && !InterfaceFocus.PointerOver)
            {
                Capture(true);
                CaptureClickFrame = Time.frameCount;
            }
        }

        /// <summary>How much the view turns this frame (degrees: x = yaw, y = pitch), zero while the cursor is free.</summary>
        public static Vector2 Delta(float sensitivity)
        {
            var mouse = Mouse.current;
            if (!Active || mouse == null) return Vector2.zero;
            return mouse.delta.ReadValue() * sensitivity;
        }

        static void Capture(bool on)
        {
            Cursor.lockState = on ? CursorLockMode.Locked : CursorLockMode.None;
            Cursor.visible = !on;
        }

        /// <summary>Frees the cursor (e.g. when the camera component is switched off).</summary>
        public static void Release() => Capture(false);

        // Domain reload is off when entering Play Mode, so statics survive from one session to the next: reset them.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            menuWasOpen = started = false;
            CaptureClickFrame = -1;
        }
    }
}
