using System;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Guided 40 second test on the real headset (F9, or the button in the settings panel). Records the
/// raw camera frames and head poses (through the bridge) plus per-frame Unity data into
/// Diagnostics/ at the project root. Everything stays on this PC. About 800 MB per run.
/// </summary>
[RequireComponent(typeof(OdysseyPassthrough))]
public class OdysseyRecorder : MonoBehaviour
{
    static readonly (float until, string text)[] Steps =
    {
        (4f, "Get ready.\nLook at a still, detailed part of the room."),
        (14f, "Turn your head LEFT and RIGHT.\nSlowly first, then faster."),
        (20f, "Nod UP and DOWN."),
        (27f, "Move your head SIDEWAYS\nand FORWARD / BACK."),
        (32f, "Hands in front, slightly low.\nOPEN, then move them around."),
        (37f, "PINCH and release, several times."),
        (42f, "Make a FIST, then POINT.")
    };

    OdysseyPassthrough passthrough;
    InputAction key;
    StringBuilder rows;
    TextMesh text;
    string folder;
    float startTime;

    public bool Recording => folder != null;

    void Awake() => passthrough = GetComponent<OdysseyPassthrough>();

    void OnEnable()
    {
        key = new InputAction("Record test", InputActionType.Button, "<Keyboard>/f9");
        key.performed += OnKey;
        key.Enable();
        Application.onBeforeRender += Sample;
    }

    void OnDisable()
    {
        Application.onBeforeRender -= Sample;
        key.performed -= OnKey;
        key.Dispose();
        End();
    }

    void OnKey(InputAction.CallbackContext _)
    {
        if (Recording) End();
        else Begin();
    }

    public void Begin()
    {
        if (Recording || passthrough.EyeCamera == null) return;
        var target = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Diagnostics",
            DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture)));
        Directory.CreateDirectory(target);
        if (!passthrough.Record(target))
        {
            Debug.LogWarning("[OdysseyRecorder] The camera bridge is not running.");
            return;
        }
        folder = target;
        startTime = Time.realtimeSinceStartup;
        rows = new StringBuilder("qpc,frameMs,px,py,pz,qx,qy,qz,qw,exposureQpc,ex,ey,ez,eqx,eqy,eqz,eqw," +
                                 "synced,sx,sy,sz,sqx,sqy,sqz,sqw,handUpdates,handsFound,latencyMs,prepareMs,networkMs," +
                                 "leftGesture,rightGesture,leftHolding,rightHolding,step\n");

        var font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        text = new GameObject("Recorder Instructions").AddComponent<TextMesh>();
        text.gameObject.hideFlags = HideFlags.DontSave;
        text.transform.SetParent(passthrough.EyeCamera.transform, false);
        text.transform.localPosition = new Vector3(0f, 0.12f, 0.9f);
        text.font = font;
        text.GetComponent<MeshRenderer>().sharedMaterial = font.material;
        text.anchor = TextAnchor.MiddleCenter;
        text.alignment = TextAlignment.Center;
        text.fontSize = 60;
        text.characterSize = 0.004f;
        text.color = new Color(1f, 0.9f, 0.2f);
        Debug.Log("[OdysseyRecorder] Recording into " + folder);
    }

    void End()
    {
        if (!Recording) return;
        passthrough.Record(null);
        File.WriteAllText(Path.Combine(folder, "unity.csv"), rows.ToString());
        var scale = string.Format(CultureInfo.InvariantCulture, "imageScale {0}\ndepthScale {1}\ncameraLatencyMs {2}\nstabilise {3}\ndepth {4}\nrefined {5}\n",
            passthrough.imageScale, passthrough.depthScale, passthrough.cameraLatencyMs, passthrough.stabilise, passthrough.depthReprojection, passthrough.refinedCalibration);
        File.WriteAllText(Path.Combine(folder, "settings.txt"), scale);
        Debug.Log("[OdysseyRecorder] Saved " + folder);
        folder = null;
        rows = null;
        if (text != null) Destroy(text.gameObject);
    }

    void Update()
    {
        if (!Recording) return;
        var elapsed = Time.realtimeSinceStartup - startTime;
        foreach (var (until, message) in Steps)
        {
            if (elapsed >= until) continue;
            text.text = message + "\n" + Mathf.CeilToInt(until - elapsed);
            return;
        }
        End();
    }

    [BeforeRenderOrder(31000)]
    void Sample()
    {
        if (!Recording || passthrough.EyeCamera == null) return;
        var head = passthrough.EyeCamera.transform;
        var synced = passthrough.SteamVRSync(out var syncPosition, out var syncRotation);
        var anchor = passthrough.ExposureHead;
        TryGetComponent<OdysseyHands>(out var hands);

        var elapsed = Time.realtimeSinceStartup - startTime;
        var step = 0;
        while (step < Steps.Length - 1 && elapsed >= Steps[step].until) step++;

        var c = CultureInfo.InvariantCulture;
        void Add(float v) => rows.Append(v.ToString("R", c)).Append(',');
        void Vector(Vector3 v) { Add(v.x); Add(v.y); Add(v.z); }
        void Turn(Quaternion q) { Add(q.x); Add(q.y); Add(q.z); Add(q.w); }

        rows.Append(OdysseyPassthrough.Now).Append(',');
        Add(Time.unscaledDeltaTime * 1000f);
        Vector(head.localPosition);
        Turn(head.localRotation);
        rows.Append(passthrough.ExposureQpc).Append(',');
        Vector(anchor.GetColumn(3));
        Turn(anchor.rotation);
        rows.Append(synced ? 1 : 0).Append(',');
        Vector(syncPosition);
        Turn(syncRotation);
        rows.Append(hands.Updates).Append(',').Append(hands.HandsFound).Append(',');
        Add(hands.latencyMs);
        Add(hands.prepareMs);
        Add(hands.networkMs);
        rows.Append(hands.Left.gesture).Append(',').Append(hands.Right.gesture).Append(',')
            .Append(hands.Left.holding ? 1 : 0).Append(',').Append(hands.Right.holding ? 1 : 0).Append(',').Append(step).Append('\n');
    }
}
