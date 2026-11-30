using System.Collections.Generic;
using SeaSim.CameraControl;
using SeaSim.Fish;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

namespace SeaSim.Menu
{
    /// <summary>
    /// The in-game settings menu: a side panel opened and closed with a key (Tab by default). While it is closed, only a
    /// small key hint shows, so the viewer always knows how to open it.
    ///
    /// The layout is in RuntimeMenu.uxml and the look in RuntimeMenu.uss; the settings themselves are a plain table
    /// (<see cref="MenuSettings"/>), turned here into rows of sliders. Each setting reaches the simulation in its own
    /// way (<see cref="ApplyMode"/>): at once, when the slider is let go, or with the Apply button for the slow rebuilds.
    /// The simulation keeps running behind the panel, so every change can be watched as it happens.
    /// - A setting moved away from the scene's value shows a small arrow that puts it back; "Reset all" puts
    ///   back all of them.
    /// - Hovering a setting shows a tooltip beside the panel, saying what it changes in the scene.
    /// - The bottom of the panel graphs the time taken by each frame and by the fish simulation.
    /// </summary>
    [RequireComponent(typeof(UIDocument))]
    public class RuntimeMenu : MonoBehaviour
    {
        [Tooltip("Key that opens and closes the menu (Escape also closes it).")]
        [SerializeField] Key toggleKey = Key.Tab;
        [Tooltip("Open the menu when the scene starts.")]
        [SerializeField] bool openAtStart;

        /// <summary>A change waits this long after the slider stops before it is applied (s), for settings applied on release.</summary>
        const float ReleaseDelay = 0.25f;
        /// <summary>How long the pointer rests on a setting before its tooltip shows (ms).</summary>
        const long TooltipDelay = 350;

        /// <summary>One setting's row in the panel, and the value it currently shows.</summary>
        sealed class Row
        {
            public MenuSetting setting;
            public VisualElement element, resetIcon;
            public Slider slider;
            public Toggle toggle;
            public Label value;
            public float shown;
        }

        VisualElement root, panel, keyHint, tabBar, applyBar;
        Button resetButton;
        ScrollView content;
        Label statsLabel, applyLabel, tooltip;
        FrameGraph graph;
        IVisualElementScheduledItem pendingTooltip;
        readonly List<(Button button, VisualElement page)> tabs = new List<(Button, VisualElement)>();
        readonly Dictionary<MenuSetting, Row> rows = new Dictionary<MenuSetting, Row>();
        readonly Dictionary<string, float> defaults = new Dictionary<string, float>();
        // Changes waiting to be applied: on release (with the time of the last move) or with the Apply button.
        readonly Dictionary<MenuSetting, float> pendingRelease = new Dictionary<MenuSetting, float>();
        readonly Dictionary<MenuSetting, float> pendingApply = new Dictionary<MenuSetting, float>();
        float lastMove;
        bool open;
        float fps, simulationMs, nextStats, startTimeScale = 1f;
        // Following an animal: the camera that does it, the kind chosen in the picker, and the key hints shown meanwhile.
        FollowCamera followCamera;
        int followKind;
        VisualElement followHud, crosshair, lookHint;
        Label followName;

        /// <summary>Finds the panel's elements (the UIDocument has built them by Start).</summary>
        void BindElements()
        {
            root = GetComponent<UIDocument>().rootVisualElement;
            panel = root.Q("panel");
            keyHint = root.Q("key-hint");
            tabBar = root.Q("tabs");
            applyBar = root.Q("apply-bar");
            resetButton = root.Q<Button>("reset");
            resetButton.clicked += ResetAll;
            content = root.Q<ScrollView>("content");
            statsLabel = root.Q<Label>("stats");
            applyLabel = root.Q<Label>("apply-label");
            tooltip = root.Q<Label>("tooltip");
            graph = new FrameGraph();
            root.Q("graph").Add(graph);
            root.Q<Label>("key-name").text = KeyName(toggleKey);
            root.Q<Label>("close-hint").text = KeyName(toggleKey) + " to close";
            root.Q<Button>("apply").clicked += ApplyPending;
            root.Q<Button>("close").clicked += () => SetOpen(false);
            keyHint.RegisterCallback<ClickEvent>(_ => SetOpen(true));
            followHud = root.Q("follow-hud");
            crosshair = root.Q("crosshair");
            lookHint = root.Q("look-hint");
            followName = root.Q<Label>("follow-name");
            followCamera = FindAnyObjectByType<FollowCamera>();
            // The mouse works the menu, not the camera, while over the panel (or the key hint).
            foreach (var element in new[] { panel, keyHint })
            {
                element.RegisterCallback<PointerEnterEvent>(_ => InterfaceFocus.PointerOver = true);
                element.RegisterCallback<PointerLeaveEvent>(_ => InterfaceFocus.PointerOver = false);
            }
            applyBar.style.display = DisplayStyle.None;
            tooltip.style.display = DisplayStyle.None;
        }

        void OnDisable()
        {
            InterfaceFocus.PointerOver = false;
            InterfaceFocus.MenuOpen = false;
            Time.timeScale = startTimeScale; // the menu may have slowed down or paused the scene
        }

        void Start()
        {
            startTimeScale = Time.timeScale;
            BindElements();
            // Built once the scene's components are awake (the simulation, the reef...).
            foreach (var tab in MenuSettings.Build()) AddTab(tab);
            // The scene's own values, to come back to.
            foreach (var row in rows.Values) defaults[row.setting.id] = row.shown = row.setting.get();
            UpdateModified();
            SelectTab(0);
            SetOpen(openAtStart);
        }

        // ------------------------------------------------------------------ building the panel

        void AddTab(MenuTab tab)
        {
            var page = new VisualElement();
            page.AddToClassList("page");
            if (tab.followPicker && followCamera != null) page.Add(BuildFollowPicker());
            foreach (var setting in tab.settings)
            {
                if (setting.group != null)
                {
                    var heading = new Label(setting.group);
                    heading.AddToClassList("group");
                    page.Add(heading);
                }
                page.Add(BuildRow(setting));
            }
            if (tab.button.HasValue)
            {
                var (label, action) = tab.button.Value;
                var button = new Button(action) { text = label, focusable = false };
                button.AddToClassList("action");
                page.Add(button);
            }
            content.Add(page);

            int index = tabs.Count;
            var tabButton = new Button(() => SelectTab(index)) { text = tab.title, focusable = false };
            tabButton.AddToClassList("tab");
            tabBar.Add(tabButton);
            tabs.Add((tabButton, page));
        }

        /// <summary>"Follow an animal": arrows to go through the species and the sharks, and a button to follow one.</summary>
        VisualElement BuildFollowPicker()
        {
            var block = new VisualElement();
            var heading = new Label("Follow an animal");
            heading.AddToClassList("group");
            heading.AddToClassList("group--first");
            block.Add(heading);

            var picker = new VisualElement();
            picker.AddToClassList("picker");
            var previous = new Button { text = "‹", focusable = false };
            var names = new VisualElement();
            var name = new Label();
            var scientific = new Label();
            var next = new Button { text = "›", focusable = false };
            previous.AddToClassList("picker-arrow");
            next.AddToClassList("picker-arrow");
            names.AddToClassList("picker-names");
            name.AddToClassList("picker-name");
            scientific.AddToClassList("scientific-name");
            scientific.AddToClassList("picker-scientific");
            void ShowKind()
            {
                var kinds = followCamera.Kinds;
                if (kinds.Count == 0) { name.text = "No animal"; scientific.text = ""; return; }
                followKind = (followKind % kinds.Count + kinds.Count) % kinds.Count;
                name.text = kinds[followKind];
                scientific.text = followCamera.KindScientificNames[followKind];
                scientific.style.display = string.IsNullOrEmpty(scientific.text) ? DisplayStyle.None : DisplayStyle.Flex;
            }
            previous.clicked += () => { followKind--; ShowKind(); };
            next.clicked += () => { followKind++; ShowKind(); };
            names.Add(name);
            names.Add(scientific);
            picker.Add(previous);
            picker.Add(names);
            picker.Add(next);
            block.Add(picker);
            ShowKind();

            var follow = new Button(() => followCamera.FollowRandom(followKind)) { text = "Follow one at random", focusable = false };
            follow.AddToClassList("action");
            follow.AddToClassList("action--follow");
            block.Add(follow);
            var help = new Label("Or click on a fish in the scene.");
            help.AddToClassList("picker-help");
            block.Add(help);
            return block;
        }

        VisualElement BuildRow(MenuSetting setting)
        {
            var row = new Row { setting = setting, element = new VisualElement() };
            row.element.AddToClassList("row");
            var header = new VisualElement();
            header.AddToClassList("row-header");
            // The label, with the species' scientific name under it in italics when there is one.
            var names = new VisualElement();
            names.AddToClassList("row-names");
            var name = new Label(setting.label);
            name.AddToClassList("row-label");
            names.Add(name);
            if (!string.IsNullOrEmpty(setting.sublabel))
            {
                var sub = new Label(setting.sublabel);
                sub.AddToClassList("scientific-name");
                names.Add(sub);
            }
            row.resetIcon = new ResetIcon();
            row.resetIcon.AddToClassList("row-reset");
            row.resetIcon.RegisterCallback<ClickEvent>(_ => ResetOne(row));
            row.value = new Label(setting.Show(setting.get()));
            row.value.AddToClassList("row-value");
            header.Add(names);
            header.Add(row.resetIcon);
            header.Add(row.value);
            row.element.Add(header);
            rows[setting] = row;

            if (setting.help != null)
            {
                row.element.RegisterCallback<PointerEnterEvent>(_ => ScheduleTooltip(row));
                row.element.RegisterCallback<PointerLeaveEvent>(_ => HideTooltip());
            }

            if (setting.isSwitch)
            {
                row.toggle = new Toggle { value = setting.get() > 0.5f, focusable = false };
                row.toggle.AddToClassList("switch");
                header.Add(row.toggle);
                row.value.style.display = DisplayStyle.None;
                row.toggle.RegisterValueChangedCallback(e => OnChanged(row, e.newValue ? 1f : 0f));
                return row.element;
            }

            row.slider = new Slider(setting.min, setting.max) { value = setting.get(), focusable = false };
            row.slider.AddToClassList("slider");
            row.slider.RegisterValueChangedCallback(e =>
            {
                float v = setting.Snap(e.newValue);
                if (!Mathf.Approximately(v, e.newValue)) row.slider.SetValueWithoutNotify(v);
                OnChanged(row, v);
            });
            row.element.Add(row.slider);
            if (setting.apply == ApplyMode.OnApply) row.element.AddToClassList("row--slow");
            return row.element;
        }

        void SelectTab(int index)
        {
            for (int t = 0; t < tabs.Count; t++)
            {
                tabs[t].page.style.display = t == index ? DisplayStyle.Flex : DisplayStyle.None;
                tabs[t].button.EnableInClassList("tab--selected", t == index);
            }
            content.scrollOffset = Vector2.zero;
            HideTooltip();
        }

        // ------------------------------------------------------------------ changes

        void OnChanged(Row row, float value)
        {
            Show(row, value);
            var setting = row.setting;
            switch (setting.apply)
            {
                case ApplyMode.Instant: setting.set(value); break;
                case ApplyMode.OnRelease: pendingRelease[setting] = value; lastMove = Time.unscaledTime; break;
                case ApplyMode.OnApply: pendingApply[setting] = value; UpdateApplyBar(); break;
            }
            UpdateModified();
        }

        void UpdateApplyBar()
        {
            applyBar.style.display = pendingApply.Count > 0 ? DisplayStyle.Flex : DisplayStyle.None;
            applyLabel.text = pendingApply.Count == 1 ? "1 change to apply (about 1 s)"
                                                      : pendingApply.Count + " changes to apply (about 1 s)";
        }

        void ApplyPending()
        {
            foreach (var kv in pendingApply) kv.Key.set(kv.Value);
            pendingApply.Clear();
            UpdateApplyBar();
        }

        /// <summary>Puts one setting back to the scene's value, at once (even one that otherwise waits for Apply).</summary>
        void ResetOne(Row row)
        {
            var setting = row.setting;
            pendingRelease.Remove(setting);
            pendingApply.Remove(setting);
            UpdateApplyBar();
            float target = defaults[setting.id];
            if (!Mathf.Approximately(setting.get(), target)) setting.set(target);
            Show(row, target);
            if (setting.id == "fish.total" || setting.id.StartsWith("species.")) RefreshValues(); // they follow each other
            UpdateModified();
        }

        /// <summary>Puts every setting back to the scene's value (pending changes are dropped).</summary>
        void ResetAll()
        {
            pendingRelease.Clear();
            pendingApply.Clear();
            UpdateApplyBar();
            foreach (var row in rows.Values)
            {
                float target = defaults[row.setting.id];
                if (!Mathf.Approximately(row.setting.get(), target)) row.setting.set(target);
            }
            RefreshValues();
        }

        void Show(Row row, float value)
        {
            row.shown = value;
            row.value.text = row.setting.Show(value);
            row.slider?.SetValueWithoutNotify(value);
            row.toggle?.SetValueWithoutNotify(value > 0.5f);
        }

        /// <summary>The small reset arrows, and the "Reset all" button, show where something differs from the scene.</summary>
        void UpdateModified()
        {
            bool any = false;
            foreach (var row in rows.Values)
            {
                bool modified = !Mathf.Approximately(row.shown, defaults[row.setting.id]);
                row.resetIcon.style.visibility = modified ? Visibility.Visible : Visibility.Hidden;
                any |= modified;
            }
            resetButton.EnableInClassList("reset--active", any);
        }

        /// <summary>Shows the current values (some change outside the menu: camera speed with the mouse wheel, counts).</summary>
        void RefreshValues()
        {
            foreach (var row in rows.Values)
            {
                if (pendingRelease.ContainsKey(row.setting) || pendingApply.ContainsKey(row.setting)) continue;
                Show(row, row.setting.get());
            }
            UpdateModified();
        }

        // ------------------------------------------------------------------ tooltip

        void ScheduleTooltip(Row row)
        {
            pendingTooltip?.Pause();
            pendingTooltip = root.schedule.Execute(() => ShowTooltip(row)).StartingIn(TooltipDelay);
        }

        /// <summary>Beside the panel, level with the setting.</summary>
        void ShowTooltip(Row row)
        {
            if (!open) return;
            tooltip.text = row.setting.help;
            tooltip.style.display = DisplayStyle.Flex;
            tooltip.style.right = root.layout.width - panel.worldBound.xMin + 12f;
            tooltip.style.top = row.element.worldBound.yMin - 4f;
        }

        void HideTooltip()
        {
            pendingTooltip?.Pause();
            if (tooltip != null) tooltip.style.display = DisplayStyle.None;
        }

        // ------------------------------------------------------------------ every frame

        void Update()
        {
            var keyboard = Keyboard.current;
            if (keyboard != null)
            {
                if (keyboard[toggleKey].wasPressedThisFrame) SetOpen(!open);
                else if (open && keyboard.escapeKey.wasPressedThisFrame)
                {
                    SetOpen(false);
                    InterfaceFocus.EscapeUsedFrame = Time.frameCount; // this press only closes the menu
                }
            }

            // While an animal is followed: what it is, and the keys that work.
            bool following = followCamera != null && followCamera.Following;
            followHud.EnableInClassList("follow-hud--hidden", !following);
            if (following) followName.text = followCamera.TargetName;

            // Mouse look: the aiming dot while the mouse turns the camera, the "click to look around" hint while it is free.
            bool looking = MouseLook.Active && !open;
            crosshair.EnableInClassList("crosshair--hidden", !looking || following);
            lookHint.EnableInClassList("look-hint--hidden", looking || open);

            // Settings applied on release: once the slider has stopped and the button is up.
            var mouse = Mouse.current;
            bool held = mouse != null && mouse.leftButton.isPressed;
            if (pendingRelease.Count > 0 && !held && Time.unscaledTime - lastMove > ReleaseDelay)
            {
                bool counts = false;
                foreach (var kv in pendingRelease)
                {
                    kv.Key.set(kv.Value);
                    counts |= kv.Key.id == "fish.total" || kv.Key.id.StartsWith("species.");
                }
                pendingRelease.Clear();
                if (counts) RefreshValues(); // the total and the species follow each other
            }

            UpdateStats();
        }

        void SetOpen(bool value)
        {
            open = value;
            InterfaceFocus.MenuOpen = open;
            panel.EnableInClassList("panel--closed", !open);
            keyHint.EnableInClassList("key-hint--hidden", open);
            if (!open) { InterfaceFocus.PointerOver = false; HideTooltip(); }
            else RefreshValues();
        }

        void UpdateStats()
        {
            float dt = Mathf.Max(Time.unscaledDeltaTime, 1e-4f);
            var simulation = FishSimulation.Instance;
            float simulationNow = simulation != null ? simulation.LastSimulationMilliseconds : 0f;
            graph.Push(dt * 1000f, simulationNow);
            if (open) graph.MarkDirtyRepaint();
            fps = Mathf.Lerp(fps, 1f / dt, 0.05f);
            simulationMs = Mathf.Lerp(simulationMs, simulationNow, 0.05f);
            if (Time.unscaledTime < nextStats) return;
            nextStats = Time.unscaledTime + 0.25f;
            int fishCount = simulation != null ? simulation.FishCount : 0;
            statsLabel.text = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0:#,##0} fish   ·   {1:0} fps   ·   simulation {2:0.0} ms", fishCount, fps, simulationMs);
        }

        static string KeyName(Key key) => key switch
        {
            Key.Tab => "Tab",
            Key.Escape => "Esc",
            Key.Space => "Space",
            _ => key.ToString(),
        };
    }
}
