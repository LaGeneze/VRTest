using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.XR.Interaction.Toolkit.UI;

/// <summary>
/// In-headset settings panel, built at runtime. Opens in front of you (C key or left thumbstick
/// click) and is operated by pointing with a controller, or with the mouse in the Game view.
/// The scale calibration is remembered between sessions.
/// </summary>
[RequireComponent(typeof(OdysseyPassthrough))]
public class OdysseyPanel : MonoBehaviour
{
    const string ImageScaleKey = "OdysseyPassthrough.imageScale";
    const string DepthScaleKey = "OdysseyPassthrough.depthScale";
    const string LatencyKey = "OdysseyPassthrough.cameraDelayMs";
    const float Width = 620, Row = 54;

    OdysseyPassthrough passthrough;
    GameObject panel;
    Text status;
    Font font;
    float y;
    readonly List<Action> refresh = new List<Action>();

    public static void LoadCalibration(OdysseyPassthrough target)
    {
        target.imageScale = PlayerPrefs.GetFloat(ImageScaleKey, target.imageScale);
        target.depthScale = PlayerPrefs.GetFloat(DepthScaleKey, target.depthScale);
        target.cameraLatencyMs = PlayerPrefs.GetFloat(LatencyKey, target.cameraLatencyMs);
    }

    void Awake() => passthrough = GetComponent<OdysseyPassthrough>();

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
        panel.transform.position = eye.transform.position + forward * 0.8f + Vector3.down * 0.1f;
        panel.transform.rotation = Quaternion.LookRotation(forward, Vector3.up);
        panel.GetComponent<Canvas>().worldCamera = eye;
    }

    void Update()
    {
        if (panel == null || !panel.activeSelf) return;
        foreach (var r in refresh) r();
        status.text = passthrough.status + "\n" +
                      (passthrough.PoseSynced ? "Tracking sync: on" : "Tracking sync: waiting for a still moment") +
                      (passthrough.DepthTexture != null ? "   Depth: on" : "   Depth: off") +
                      "\nHands: " + (TryGetComponent<OdysseyHands>(out var hands) ? hands.status : "not available");
    }

    void Build()
    {
        font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        panel = new GameObject("Passthrough Settings", typeof(Canvas), typeof(CanvasScaler),
            typeof(GraphicRaycaster), typeof(TrackedDeviceGraphicRaycaster)) { hideFlags = HideFlags.DontSave };
        panel.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
        panel.GetComponent<CanvasScaler>().dynamicPixelsPerUnit = 2f;
        var rect = (RectTransform)panel.transform;
        rect.localScale = Vector3.one * 0.0009f;

        var background = new GameObject("Background", typeof(Image)).GetComponent<Image>();
        background.transform.SetParent(rect, false);
        background.color = new Color(0.08f, 0.09f, 0.11f, 0.94f);

        y = 16;
        Label("Passthrough settings", 30, 44);
        status = Label("", 18, 100);

        Slider("World size", 0.6f, 1.4f, () => passthrough.imageScale,
            v => { passthrough.imageScale = v; PlayerPrefs.SetFloat(ImageScaleKey, v); });
        Slider("World distance", 0.5f, 2f, () => passthrough.depthScale,
            v => { passthrough.depthScale = v; PlayerPrefs.SetFloat(DepthScaleKey, v); });
        Slider("Camera delay (ms)", 0f, 60f, () => passthrough.cameraLatencyMs,
            v => { passthrough.cameraLatencyMs = v; PlayerPrefs.SetFloat(LatencyKey, v); });
        Slider("Picture distance (m)", 0.4f, 5f, () => passthrough.distance, v => passthrough.distance = v);
        Slider("Brightness", 0.5f, 4f, () => passthrough.brightness, v => passthrough.brightness = v);

        Check("Spatial stabilisation", () => passthrough.stabilise, v => passthrough.stabilise = v);
        Check("Refined lens calibration", () => passthrough.refinedCalibration, v => passthrough.refinedCalibration = v);
        Check("Depth surface (bends the picture)", () => passthrough.depthReprojection, v => passthrough.depthReprojection = v);
        Check("Hands at their own distance", () => passthrough.handsAtTrueDepth, v => passthrough.handsAtTrueDepth = v);
        Check("Flat picture (no stereo depth)", () => passthrough.flatPicture, v => passthrough.flatPicture = v);
        Check("Real objects hide virtual ones", () => passthrough.realWorldOcclusion, v => passthrough.realWorldOcclusion = v);
        Check("Hand tracking", () => passthrough.handTracking, v => passthrough.handTracking = v);

        Push("Reset scale", () =>
        {
            passthrough.imageScale = passthrough.depthScale = 1f;
            PlayerPrefs.DeleteKey(ImageScaleKey);
            PlayerPrefs.DeleteKey(DepthScaleKey);
        });
        Push("Record 40 s test", () =>
        {
            Toggle();
            if (TryGetComponent<OdysseyRecorder>(out var recorder)) recorder.Begin();
        });
        Push("Close", Toggle);

        rect.sizeDelta = new Vector2(Width, y + 12);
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
        rect.anchoredPosition = new Vector2(x, -y);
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
        var text = MakeText(content, size, 24, Width - 48, height);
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
        MakeText(name, 22, 24, 230, Row);
        var value = MakeText("", 22, Width - 90, 70, Row);

        var root = new GameObject(name, typeof(RectTransform), typeof(Slider));
        Put(root, 262, Width - 370, Row);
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
        Put(root, 24, Width - 48, 44);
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
        y += 46;
    }

    void Push(string name, Action action)
    {
        var image = new GameObject(name, typeof(Image), typeof(Button)).GetComponent<Image>();
        Put(image.gameObject, 24, Width - 48, 46);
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
