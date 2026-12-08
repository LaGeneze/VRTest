using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.XR.Interaction.Toolkit.UI;

/// <summary>
/// In-headset settings panel, built at runtime. Opens in front of you (C key or left thumbstick
/// click) and is operated by pointing with a controller or a hand, or with the mouse in the Game view.
/// What you change here is remembered and wins over the scene's values until "Use scene settings".
/// </summary>
[RequireComponent(typeof(OdysseyPassthrough))]
public class OdysseyPanel : MonoBehaviour
{
    const string Prefix = "OdysseyPassthrough.";
    const float Column = 590, Row = 48;

    sealed class Setting
    {
        public string key, label;       // no key: a heading
        public bool onOff;
        public float min, max, scene;   // scene: the value before anything saved was applied
        public Func<float> get;
        public Action<float> set;
        public int column;
    }

    readonly List<Setting> settings = new List<Setting>();
    OdysseyPassthrough passthrough;
    OdysseyHands hands;
    GameObject panel;
    Text status;
    Font font;
    float x, y;
    readonly List<Action> refresh = new List<Action>();

    void Awake() => passthrough = GetComponent<OdysseyPassthrough>();

    /// <summary>Applies the remembered choices. Called once the other components exist.</summary>
    public void Load()
    {
        if (settings.Count == 0) Define();
        // The depth surface became the default: a choice saved before that must not hide it. Choices
        // made from now on are saved under a new name and respected.
        PlayerPrefs.DeleteKey(Prefix + "depthReprojection");
        foreach (var s in settings)
            if (s.key != null && PlayerPrefs.HasKey(Prefix + s.key))
                s.set(PlayerPrefs.GetFloat(Prefix + s.key));
    }

    void Define()
    {
        var p = passthrough != null ? passthrough : passthrough = GetComponent<OdysseyPassthrough>();
        hands = GetComponent<OdysseyHands>();
        var column = 0;

        void Heading(string label) => settings.Add(new Setting { label = label, column = column });
        void Value(string key, string label, float min, float max, Func<float> get, Action<float> set) =>
            settings.Add(new Setting { key = key, label = label, min = min, max = max, get = get, set = set, scene = get(), column = column });
        void Switch(string key, string label, Func<bool> get, Action<bool> set) =>
            settings.Add(new Setting
            {
                key = key, label = label, onOff = true, column = column,
                get = () => get() ? 1f : 0f, set = v => set(v > 0.5f), scene = get() ? 1f : 0f
            });

        Heading("Picture");
        Value("imageScale", "World size", 0.6f, 1.4f, () => p.imageScale, v => p.imageScale = v);
        Value("depthScale", "World distance", 0.5f, 2f, () => p.depthScale, v => p.depthScale = v);
        Value("cameraDelayMs", "Camera delay (ms)", 0f, 60f, () => p.cameraLatencyMs, v => p.cameraLatencyMs = v);
        Value("brightness", "Brightness", 0.5f, 4f, () => p.brightness, v => p.brightness = v);
        Switch("stabilise", "Spatial stabilisation", () => p.stabilise, v => p.stabilise = v);
        Switch("refinedCalibration", "Refined lens calibration", () => p.refinedCalibration, v => p.refinedCalibration = v);
        Switch("flatPicture", "Flat picture (no stereo depth)", () => p.flatPicture, v => p.flatPicture = v);
        Heading("Shape of the picture: depth, or floor + distance");
        Switch("depthSurface", "Depth surface (right distances, default)", () => p.depthReprojection, v => p.depthReprojection = v);
        Switch("floorProjection", "Floor projection (when depth is off)", () => p.floorProjection, v => p.floorProjection = v);
        Value("distance", "Picture distance (m)", 0.4f, 5f, () => p.distance, v => p.distance = v);
        Switch("handsAtTrueDepth", "Hands at own distance (without depth)", () => p.handsAtTrueDepth, v => p.handsAtTrueDepth = v);

        column = 1;
        Heading("Occlusion (needs the depth surface)");
        Switch("realWorldOcclusion", "Real objects hide virtual ones", () => p.realWorldOcclusion, v => p.realWorldOcclusion = v);
        Value("occlusionBias", "Bias (m): higher hides less", -0.05f, 0.3f, () => p.occlusionBias, v => p.occlusionBias = v);
        Value("occlusionShrink", "Trim edges (cells)", 0f, 3f, () => p.occlusionShrink, v => p.occlusionShrink = v);
        Switch("handShapedOcclusion", "Hand outline from hand tracking", () => p.handShapedOcclusion, v => p.handShapedOcclusion = v);
        Value("handOcclusion", "Hand occlusion strength", 0f, 1f, () => p.handOcclusion, v => p.handOcclusion = v);
        Value("forearmOcclusion", "Forearm occlusion strength", 0f, 1f, () => p.forearmOcclusion, v => p.forearmOcclusion = v);
        Value("roomOcclusion", "Room occlusion strength", 0f, 1f, () => p.roomOcclusion, v => p.roomOcclusion = v);
        Switch("classicOcclusion", "Earlier occlusion method", () => p.classicOcclusion, v => p.classicOcclusion = v);
        Heading("Hands");
        Switch("handTracking", "Hand tracking", () => p.handTracking, v => p.handTracking = v);
        if (hands == null) return;
        Switch("farPointing", "Pointing ray", () => hands.farPointing, v => hands.farPointing = v);
        Switch("rayFromArm", "Aim with the arm (steadier)", () => hands.rayAim == OdysseyHandRay.Aim.Arm,
            v => hands.rayAim = v ? OdysseyHandRay.Aim.Arm : OdysseyHandRay.Aim.IndexFinger);
        Value("raySmoothing", "Ray smoothing (s)", 0.02f, 0.4f, () => hands.raySmoothing, v => hands.raySmoothing = v);
        Value("rayGrace", "Ray hold when lost (s)", 0.1f, 2f, () => hands.rayGrace, v => hands.rayGrace = v);
        Switch("showRayVectors", "Show ray debug vectors", () => hands.showRayVectors, v => hands.showRayVectors = v);
        Value("rayPitchOffset", "Ray tilt (degrees)", -30f, 30f, () => hands.rayPitchOffset, v => hands.rayPitchOffset = v);
    }

    void OnDisable()
    {
        if (panel != null) Destroy(panel);
        refresh.Clear();
        PlayerPrefs.Save();
    }

    public void Toggle()
    {
        if (panel != null && panel.activeSelf)
        {
            panel.SetActive(false);
            PlayerPrefs.Save();
            return;
        }
        if (panel == null) Build();
        Place();
        panel.SetActive(true);
    }

    void Place()
    {
        var eye = passthrough.EyeCamera != null ? passthrough.EyeCamera : Camera.main;
        if (eye == null) return;
        var forward = Vector3.ProjectOnPlane(eye.transform.forward, Vector3.up);
        if (forward.sqrMagnitude < 0.05f) forward = Vector3.ProjectOnPlane(eye.transform.up, Vector3.up);
        forward.Normalize();
        panel.transform.position = eye.transform.position + forward * 0.85f + Vector3.down * 0.1f;
        panel.transform.rotation = Quaternion.LookRotation(forward, Vector3.up);
        panel.GetComponent<Canvas>().worldCamera = eye;
    }

    void Update()
    {
        if (panel == null || !panel.activeSelf) return;
        foreach (var r in refresh) r();
        var surface = passthrough.depthReprojection
            ? "Picture drawn on: measured depth (floor projection not used)"
            : "Picture drawn on: " + (passthrough.floorProjection ? "floor + sphere" : "sphere") +
              (passthrough.realWorldOcclusion ? "   Occlusion off: needs depth" : "");
        var saved = 0;
        foreach (var s in settings)
            if (s.key != null && PlayerPrefs.HasKey(Prefix + s.key)) saved++;
        status.text = passthrough.status + "\n" +
                      (passthrough.PoseSynced ? "Tracking sync: on" : "Tracking sync: waiting for a still moment") +
                      "   Hands: " + (hands != null ? hands.status : "not available") + "\n" + surface +
                      (saved > 0 ? "\n" + saved + " saved choices override the scene" : "\nUsing the scene's settings");
    }

    void Build()
    {
        if (settings.Count == 0) Define();
        font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        panel = new GameObject("Passthrough Settings", typeof(Canvas), typeof(CanvasScaler),
            typeof(GraphicRaycaster), typeof(TrackedDeviceGraphicRaycaster)) { hideFlags = HideFlags.DontSave };
        panel.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
        panel.GetComponent<CanvasScaler>().dynamicPixelsPerUnit = 2f;
        var rect = (RectTransform)panel.transform;
        rect.localScale = Vector3.one * 0.0008f;

        var background = new GameObject("Background", typeof(Image)).GetComponent<Image>();
        background.transform.SetParent(rect, false);
        background.color = new Color(0.08f, 0.09f, 0.11f, 0.94f);

        x = 0;
        y = 12;
        Label("Passthrough settings", 30, 40);
        status = Label("", 18, 96);

        var top = y;
        var bottom = y;
        for (var column = 0; column < 2; column++)
        {
            x = column * Column;
            y = top;
            foreach (var s in settings)
            {
                if (s.column != column) continue;
                var setting = s;
                void Save(float v)
                {
                    setting.set(v);
                    PlayerPrefs.SetFloat(Prefix + setting.key, v);
                }
                if (s.key == null) Label(s.label, 19, 34).color = new Color(0.55f, 0.75f, 1f);
                else if (s.onOff) Check(s.label, () => setting.get() > 0.5f, v => Save(v ? 1f : 0f));
                else Slider(s.label, s.min, s.max, s.get, Save);
            }
            bottom = Mathf.Max(bottom, y);
        }

        y = bottom + 8;
        x = 0;
        Push("Reset scale", () =>
        {
            passthrough.imageScale = passthrough.depthScale = 1f;
            PlayerPrefs.DeleteKey(Prefix + "imageScale");
            PlayerPrefs.DeleteKey(Prefix + "depthScale");
        });
        y -= 52;
        x = Column;
        Push("Use scene settings (forget saved)", () =>
        {
            foreach (var s in settings)
            {
                if (s.key == null) continue;
                s.set(s.scene);
                PlayerPrefs.DeleteKey(Prefix + s.key);
            }
        });
        x = 0;
        Push("Record 40 s test", () =>
        {
            Toggle();
            if (TryGetComponent<OdysseyRecorder>(out var recorder)) recorder.Begin();
        });
        y -= 52;
        x = Column;
        Push("Close", Toggle);

        rect.sizeDelta = new Vector2(2 * Column, y + 12);
        var back = background.rectTransform;
        back.anchorMin = Vector2.zero;
        back.anchorMax = Vector2.one;
        back.offsetMin = back.offsetMax = Vector2.zero;

        panel.SetActive(false);
    }

    // Places a control at the current row, measured from the top left of the panel.
    RectTransform Put(GameObject go, float x, float width, float height)
    {
        var rect = (RectTransform)go.transform;
        rect.SetParent(panel.transform, false);
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0, 1);
        rect.anchoredPosition = new Vector2(this.x + x, -y);
        rect.sizeDelta = new Vector2(width, height);
        return rect;
    }

    Text MakeText(string content, int size, float x, float width, float height)
    {
        var text = new GameObject("Text", typeof(Text)).GetComponent<Text>();
        Put(text.gameObject, x, width, height);
        text.font = font;
        text.fontSize = size;
        text.color = Color.white;
        text.alignment = TextAnchor.MiddleLeft;
        text.raycastTarget = false;
        text.text = content;
        return text;
    }

    Text Label(string content, int size, float height)
    {
        var text = MakeText(content, size, 24, Column - 48, height);
        y += height;
        return text;
    }

    static Image Box(Transform parent, string name, Color color, Vector2 min, Vector2 max)
    {
        var image = new GameObject(name, typeof(Image)).GetComponent<Image>();
        var rect = image.rectTransform;
        rect.SetParent(parent, false);
        rect.anchorMin = min;
        rect.anchorMax = max;
        rect.offsetMin = rect.offsetMax = Vector2.zero;
        image.color = color;
        return image;
    }

    void Slider(string name, float min, float max, Func<float> get, Action<float> set)
    {
        MakeText(name, 20, 24, 250, Row);
        var value = MakeText("", 20, Column - 90, 70, Row);

        var root = new GameObject(name, typeof(RectTransform), typeof(Slider));
        Put(root, 282, Column - 390, Row);
        // Slider stretches fill and handle to their parent's height, so give each a parent of the right height.
        Box(root.transform, "Track", new Color(0.3f, 0.32f, 0.36f), new Vector2(0, 0.4f), new Vector2(1, 0.6f));
        var fillArea = Box(root.transform, "Fill Area", Color.clear, new Vector2(0, 0.4f), new Vector2(1, 0.6f));
        var fill = Box(fillArea.transform, "Fill", new Color(0.2f, 0.6f, 1f), Vector2.zero, Vector2.one);
        var handleArea = Box(root.transform, "Handle Area", Color.clear, new Vector2(0, 0.15f), new Vector2(1, 0.85f));
        var handle = Box(handleArea.transform, "Handle", Color.white, Vector2.zero, new Vector2(0, 1));
        handle.rectTransform.sizeDelta = new Vector2(24, 0);

        var slider = root.GetComponent<Slider>();
        slider.fillRect = fill.rectTransform;
        slider.handleRect = handle.rectTransform;
        slider.targetGraphic = handle;
        slider.minValue = min;
        slider.maxValue = max;
        slider.SetValueWithoutNotify(get());
        slider.onValueChanged.AddListener(v => set(Mathf.Round(v * 100f) / 100f));
        refresh.Add(() =>
        {
            slider.SetValueWithoutNotify(get());
            value.text = get().ToString("0.00");
        });
        y += Row;
    }

    void Check(string name, Func<bool> get, Action<bool> set)
    {
        var root = new GameObject(name, typeof(RectTransform), typeof(Toggle));
        Put(root, 24, Column - 48, 44);
        var box = Box(root.transform, "Box", new Color(0.3f, 0.32f, 0.36f), new Vector2(0, 0.1f), new Vector2(0, 0.9f));
        box.rectTransform.offsetMax = new Vector2(36, 0);
        var mark = Box(box.transform, "Mark", new Color(0.2f, 0.8f, 0.5f), new Vector2(0.18f, 0.18f), new Vector2(0.82f, 0.82f));
        var label = MakeText(name, 22, 0, 0, 44);
        var rect = label.rectTransform;
        rect.SetParent(root.transform, false);
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.offsetMin = new Vector2(52, 0);
        rect.offsetMax = Vector2.zero;
        label.raycastTarget = true;   // the whole row is clickable

        var toggle = root.GetComponent<Toggle>();
        toggle.targetGraphic = box;
        toggle.graphic = mark;
        toggle.SetIsOnWithoutNotify(get());
        toggle.onValueChanged.AddListener(v => set(v));
        refresh.Add(() => toggle.SetIsOnWithoutNotify(get()));
        y += 42;
    }

    void Push(string name, Action action)
    {
        var image = new GameObject(name, typeof(Image), typeof(Button)).GetComponent<Image>();
        Put(image.gameObject, 24, Column - 48, 46);
        image.color = new Color(0.25f, 0.27f, 0.32f);
        var label = MakeText(name, 22, 0, 0, 46);
        var rect = label.rectTransform;
        rect.SetParent(image.transform, false);
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.offsetMin = rect.offsetMax = Vector2.zero;
        label.alignment = TextAnchor.MiddleCenter;
        image.GetComponent<Button>().onClick.AddListener(() => action());
        y += 52;
    }
}
