using System;
using System.Collections.Generic;
using System.Globalization;
using SeaSim.CameraControl;
using SeaSim.Environment;
using SeaSim.Fish;
using SeaSim.Water;
using UnityEngine;

namespace SeaSim.Menu
{
    /// <summary>When a change made in the menu reaches the simulation.</summary>
    public enum ApplyMode
    {
        /// <summary>At once, while the slider moves (cheap: lighting, behaviour weights, camera).</summary>
        Instant,
        /// <summary>When the slider is let go (a short rebuild: the reef, or all fish spawned again).</summary>
        OnRelease,
        /// <summary>With the Apply button (a long rebuild: the enclave, the reef and the swimming space, about a second).</summary>
        OnApply,
    }

    /// <summary>One setting of the menu: a slider (or a switch) bound to a value of the simulation.</summary>
    public sealed class MenuSetting
    {
        public string id, label, unit = "", format = "0.#";
        /// <summary>Optional second line under the label, in italics (a species' scientific name).</summary>
        public string sublabel;
        public float min, max, step;
        public bool isSwitch;
        public ApplyMode apply = ApplyMode.Instant;
        public Func<float> get;
        public Action<float> set;
        /// <summary>Optional heading shown above this setting (starts a group).</summary>
        public string group;
        /// <summary>One or two plain sentences shown in a tooltip: what the setting changes in the scene.</summary>
        public string help;

        public float Snap(float v)
        {
            v = Mathf.Clamp(v, min, max);
            return step > 0f ? Mathf.Round(v / step) * step : v;
        }

        /// <summary>The value as shown, written the English way (12,550 and 0.5) whatever the computer's language.</summary>
        public string Show(float v) => isSwitch ? (v > 0.5f ? "On" : "Off") : v.ToString(format, CultureInfo.InvariantCulture) + unit;
    }

    /// <summary>One tab of the menu and its settings.</summary>
    public sealed class MenuTab
    {
        public string title;
        public readonly List<MenuSetting> settings = new List<MenuSetting>();
        /// <summary>Optional action button at the bottom of the tab (label, action).</summary>
        public (string label, Action action)? button;
        /// <summary>Shows the "follow an animal" picker at the top of this tab.</summary>
        public bool followPicker;
    }

    /// <summary>
    /// The settings the in-game menu exposes, read from and written to the scene's components. Only the settings that
    /// make sense to change live are here; everything else stays in the Inspector.
    /// </summary>
    public static class MenuSettings
    {
        public static List<MenuTab> Build()
        {
            var tabs = new List<MenuTab>();
            var simulation = FishSimulation.Instance;
            var schools = new List<FishSchool>(UnityEngine.Object.FindObjectsByType<FishSchool>(FindObjectsInactive.Exclude));
            schools.Sort((a, b) => string.CompareOrdinal(a.Species.DisplayName, b.Species.DisplayName));
            var predator = FirstPredator();
            var enclave = UnityEngine.Object.FindAnyObjectByType<FishEnclave>();
            var reef = UnityEngine.Object.FindAnyObjectByType<ReefScatter>();
            var light = UnityEngine.Object.FindAnyObjectByType<UnderwaterLight>();
            var flyCamera = UnityEngine.Object.FindAnyObjectByType<FlyCamera>();

            // ---- Fish ----
            var fish = new MenuTab { title = "Fish" };
            tabs.Add(fish);
            // The total keeps each species' share as set in the scene.
            var baseCounts = new Dictionary<FishSchool, int>();
            int baseTotal = 0;
            foreach (var s in schools) { baseCounts[s] = s.FishCountSetting; baseTotal += s.FishCountSetting; }
            fish.settings.Add(new MenuSetting
            {
                id = "fish.total", label = "Number of fish", min = 500, max = 20000, step = 50, format = "#,##0",
                apply = ApplyMode.OnRelease,
                get = () => { int n = 0; foreach (var s in schools) n += s.FishCountSetting; return n; },
                set = v =>
                {
                    foreach (var s in schools)
                        s.SetFishCount(Mathf.Max(1, Mathf.RoundToInt(baseCounts[s] * v / Mathf.Max(baseTotal, 1))));
                },
            });
            if (predator != null)
                fish.settings.Add(new MenuSetting
                {
                    id = "fish.sharks", label = "Sharks", min = 1, max = 5, step = 1, format = "0",
                    get = () => predator.Count, set = v => predator.Count = Mathf.RoundToInt(v),
                });
            if (simulation != null)
            {
                fish.settings.Add(new MenuSetting
                {
                    id = "fish.schooling", label = "School cohesion", min = 0, max = 2.5f, step = 0.05f, format = "0.00",
                    unit = " ×", get = () => simulation.SchoolingScale, set = v => simulation.SchoolingScale = v,
                });
                fish.settings.Add(new MenuSetting
                {
                    id = "fish.avoidance", label = "Distance from rocks", min = 0.5f, max = 6, step = 0.1f, unit = " m",
                    get = () => simulation.ObstacleAvoidance, set = v => simulation.ObstacleAvoidance = v,
                });
            }
            fish.settings.Add(new MenuSetting
            {
                id = "fish.shadows", label = "Fish shadows", isSwitch = true, min = 0, max = 1, step = 1,
                get = () => schools.Count > 0 && schools[0].CastShadows != UnityEngine.Rendering.ShadowCastingMode.Off ? 1 : 0,
                set = v =>
                {
                    var mode = v > 0.5f ? UnityEngine.Rendering.ShadowCastingMode.On : UnityEngine.Rendering.ShadowCastingMode.Off;
                    foreach (var s in schools) s.CastShadows = mode;
                },
            });
            bool first = true;
            foreach (var school in schools)
            {
                var s = school;
                var sp = s.Species;
                fish.settings.Add(new MenuSetting
                {
                    id = "species." + sp.name, label = sp.DisplayName, sublabel = sp.scientificName,
                    min = 1, max = 4000, step = 10, format = "#,##0", apply = ApplyMode.OnRelease,
                    group = first ? "Species" : null,
                    help = sp.home.livesInAnemone
                        ? "Number of fish of this species. They live in groups of 3 or 4 around an anemone: the reef grows as many anemones as they need."
                        : "Number of fish of this species. Every fish spawns again when the slider is let go.",
                    get = () => s.FishCountSetting, set = v => s.SetFishCount(Mathf.RoundToInt(v)),
                });
                first = false;
            }

            // ---- Scenery ----
            var scenery = new MenuTab { title = "Scenery" };
            tabs.Add(scenery);
            if (enclave != null)
            {
                scenery.settings.Add(new MenuSetting
                {
                    id = "env.width", label = "Zone width", min = 40, max = 90, step = 1, format = "0", unit = " m",
                    apply = ApplyMode.OnApply, group = "Swimming zone",
                    get = () => enclave.SwimSize.x,
                    set = v => { var size = enclave.SwimSize; enclave.SwimSize = new Vector3(v, size.y, v); },
                });
                scenery.settings.Add(new MenuSetting
                {
                    id = "env.height", label = "Zone height", min = 15, max = 35, step = 1, format = "0", unit = " m",
                    apply = ApplyMode.OnApply,
                    get = () => enclave.SwimSize.y,
                    set = v => { var size = enclave.SwimSize; enclave.SwimSize = new Vector3(size.x, v, size.z); },
                });
                scenery.settings.Add(new MenuSetting
                {
                    id = "env.cliffs", label = "Cliff height", min = 2, max = 14, step = 0.5f, unit = " m",
                    apply = ApplyMode.OnApply,
                    get = () => enclave.CliffHeight, set = v => enclave.CliffHeight = v,
                });
            }
            if (reef != null)
            {
                scenery.settings.Add(new MenuSetting
                {
                    id = "reef.floor", label = "Corals on the floor", min = 0, max = 100, step = 1, format = "0",
                    unit = " / 100 m²", apply = ApplyMode.OnRelease, group = "Reef",
                    get = () => reef.FloorCoralDensity, set = v => reef.FloorCoralDensity = v,
                });
                scenery.settings.Add(new MenuSetting
                {
                    id = "reef.walls", label = "Corals on the cliffs", min = 0, max = 100, step = 1, format = "0",
                    unit = " / 100 m²", apply = ApplyMode.OnRelease,
                    get = () => reef.WallCoralDensity, set = v => reef.WallCoralDensity = v,
                });
                scenery.settings.Add(new MenuSetting
                {
                    id = "reef.algae", label = "Seagrass and algae", min = 0, max = 1000, step = 10, format = "0",
                    unit = " / 100 m²", apply = ApplyMode.OnRelease,
                    get = () => reef.AlgaeDensity, set = v => reef.AlgaeDensity = v,
                });
                scenery.button = ("Grow another reef", () => reef.Seed = reef.Seed + 1);
            }

            // ---- Water and light ----
            var water = new MenuTab { title = "Water" };
            tabs.Add(water);
            if (light != null)
            {
                // Visibility: the distance over which green light fades; red and blue keep their ratio to it.
                Vector3 absorption = light.AbsorptionDistance;
                water.settings.Add(new MenuSetting
                {
                    id = "water.visibility", label = "Visibility", min = 15, max = 200, step = 1, format = "0", unit = " m",
                    get = () => light.AbsorptionDistance.y,
                    set = v => light.AbsorptionDistance = absorption * (v / Mathf.Max(absorption.y, 0.1f)),
                });
                water.settings.Add(new MenuSetting
                {
                    id = "water.shafts", label = "Light shafts", min = 0, max = 4, step = 0.05f, format = "0.00",
                    get = () => light.ShaftIntensity, set = v => light.ShaftIntensity = v,
                });
                water.settings.Add(new MenuSetting
                {
                    id = "water.caustics", label = "Caustics", min = 0, max = 4, step = 0.05f, format = "0.00",
                    get = () => light.CausticsIntensity, set = v => light.CausticsIntensity = v,
                });
                water.settings.Add(new MenuSetting
                {
                    id = "water.blur", label = "Distance blur", min = 0, max = 1, step = 0.01f, format = "0.00",
                    get = () => light.BlurStrength, set = v => light.BlurStrength = v,
                });
                water.settings.Add(new MenuSetting
                {
                    id = "water.glow", label = "Sun glow", min = 0, max = 4, step = 0.05f, format = "0.00",
                    get = () => light.SunGlow, set = v => light.SunGlow = v,
                });
            }

            // ---- Camera ----
            var view = new MenuTab { title = "Camera", followPicker = true };
            tabs.Add(view);
            if (flyCamera != null)
            {
                view.settings.Add(new MenuSetting
                {
                    id = "cam.speed", label = "Speed", min = 0.5f, max = 50, step = 0.5f, unit = " m/s", group = "Free camera",
                    get = () => flyCamera.MoveSpeed, set = v => flyCamera.MoveSpeed = v,
                });
                view.settings.Add(new MenuSetting
                {
                    id = "cam.sensitivity", label = "Mouse sensitivity", min = 0.02f, max = 0.5f, step = 0.01f, format = "0.00",
                    get = () => flyCamera.LookSensitivity, set = v => flyCamera.LookSensitivity = v,
                });
            }

            // Time: slows down or freezes everything that moves (fish, sharks, waves of light); the camera stays free.
            float speed = Time.timeScale;
            bool paused = false;
            void ApplyTime() => Time.timeScale = paused ? 0f : speed;
            view.settings.Add(new MenuSetting
            {
                id = "time.speed", label = "Simulation speed", min = 0.1f, max = 2f, step = 0.05f, format = "0.00",
                unit = " ×", group = "Time",
                get = () => speed, set = v => { speed = v; ApplyTime(); },
            });
            view.settings.Add(new MenuSetting
            {
                id = "time.pause", label = "Pause", isSwitch = true, min = 0, max = 1, step = 1,
                get = () => paused ? 1 : 0, set = v => { paused = v > 0.5f; ApplyTime(); },
            });

            foreach (var tab in tabs)
                foreach (var setting in tab.settings)
                    if (setting.help == null && Help.TryGetValue(setting.id, out var help)) setting.help = help;
            return tabs;
        }

        /// <summary>The tooltip of each setting: what it changes in the scene, in plain words.</summary>
        static readonly Dictionary<string, string> Help = new Dictionary<string, string>
        {
            ["fish.total"] = "Total number of fish. Each species keeps its share. Every fish spawns again when the slider is let go.",
            ["fish.sharks"] = "Number of hunting sharks. Nearby fish flee to the sides, and the alarm spreads through the school.",
            ["fish.schooling"] = "How closely fish follow their neighbours. Higher: tight schools that move as one. Lower: looser, scattered fish.",
            ["fish.avoidance"] = "Distance at which fish start turning away from the rock, the sand, the wreck and the corals.",
            ["fish.shadows"] = "Fish cast shadows on the scenery and on each other.",
            ["env.width"] = "Width of the water the fish swim in. The cliffs and the reef are rebuilt around it (about a second).",
            ["env.height"] = "Height of the water the fish swim in. The cliffs and the reef are rebuilt around it (about a second).",
            ["env.cliffs"] = "Typical height of the cliffs above the swimming zone. The scenery is rebuilt (about a second).",
            ["reef.floor"] = "Coral colonies on the sand, per 100 m² where conditions are ideal.",
            ["reef.walls"] = "Coral colonies on the cliffs, per 100 m² where conditions are ideal.",
            ["reef.algae"] = "Tufts of seagrass and algae per 100 m². They grow in meadows between the corals.",
            ["water.visibility"] = "Distance over which the water swallows green light. Red fades sooner, blue later.",
            ["water.shafts"] = "Strength of the rays of light coming down from the surface.",
            ["water.caustics"] = "Strength of the dancing net of light the waves cast on the sand, the rock and the fish.",
            ["water.blur"] = "Blur on distant things, as in water full of particles.",
            ["water.glow"] = "Halo around the sun when looking up toward the surface.",
            ["cam.speed"] = "How fast the camera moves. The mouse wheel changes it too, outside the menu.",
            ["cam.sensitivity"] = "How fast the camera turns when the mouse moves (right button held).",
            ["time.speed"] = "Slows down or speeds up everything that moves: fish, sharks, light. The camera stays free.",
            ["time.pause"] = "Freezes the scene. The camera can still move around to look at it.",
        };

        static FishPredator FirstPredator()
        {
            foreach (var p in FishPredator.Active) if (p != null && !p.IsCopy) return p;
            return null;
        }
    }
}
