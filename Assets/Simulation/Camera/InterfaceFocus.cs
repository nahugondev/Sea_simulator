using UnityEngine;

namespace SeaSim.CameraControl
{
    /// <summary>
    /// What the on-screen interface (the in-game menu) tells the cameras, so a click, the wheel or Escape goes to one
    /// or the other, never to both.
    /// </summary>
    public static class InterfaceFocus
    {
        /// <summary>The pointer is over a panel: the mouse works the interface, not the camera.</summary>
        public static bool PointerOver { get; set; }
        /// <summary>The menu is open: Escape closes it rather than doing anything else.</summary>
        public static bool MenuOpen { get; set; }
        /// <summary>The frame in which the interface used Escape (so a camera does not use the same press).</summary>
        public static int EscapeUsedFrame { get; set; } = -1;

        /// <summary>True when Escape, pressed this frame, is free for a camera to use.</summary>
        public static bool EscapeFree => !MenuOpen && EscapeUsedFrame != Time.frameCount;

        // Domain reload is off when entering Play Mode, so statics survive from one session to the next: reset them.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            PointerOver = false;
            MenuOpen = false;
            EscapeUsedFrame = -1;
        }
    }
}
