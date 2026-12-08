using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.XR.Interaction.Toolkit;
using UnityEngine.XR.Interaction.Toolkit.Inputs.Readers;
using UnityEngine.XR.Interaction.Toolkit.Interactors;
using Debug = UnityEngine.Debug;

/// <summary>
/// Experimental optical hand tracking: draws the tracked hands, recognises pinch / open / fist /
/// point and lets them use XR Interaction Toolkit objects. Pinch close to an object to grab it;
/// point and pinch to use something farther away, including the settings panel.
/// </summary>
[DefaultExecutionOrder(-200)]   // move the interactors before XR Interaction Toolkit reads them
[RequireComponent(typeof(OdysseyPassthrough))]
public class OdysseyHands : MonoBehaviour
{
    public enum Gesture
    {
        None,
        Open,
        Fist,
        Pinch,
        Point
    }

    public enum Engine
    {
        /// <summary>All networks at once, picked up as soon as ready.</summary>
        Fast,
        /// <summary>The first implementation: one network after another. Slow, kept as a fallback.</summary>
        Original
    }

    [Header("Engine")]
    public Engine engine = Engine.Fast;

    [Header("Pinch (distances relative to palm length, about 9 cm)")]
    [Tooltip("Pinch starts when thumb and index tips are closer than this.")]
    [Range(0.15f, 0.8f)] public float pinchStart = 0.45f;
    [Tooltip("Pinch ends when they are farther apart than this.")]
    [Range(0.2f, 1.2f)] public float pinchRelease = 0.65f;
    [Tooltip("Fingers must stay together this long before it counts, so brief crossings do not grab.")]
    [Range(0f, 200f)] public float pinchHoldMs = 50f;
    [Range(0f, 300f)] public float releaseHoldMs = 90f;
    [Tooltip("Keep holding an object this long when the hand is lost.")]
    [Range(0f, 1f)] public float lostGrace = 0.35f;

    [Header("Other gestures (finger straightness, 1 = fully straight)")]
    [Range(0.6f, 1f)] public float straightAbove = 0.86f;
    [Range(0.3f, 0.9f)] public float curledBelow = 0.7f;

    [Header("Smoothing")]
    [Tooltip("Lower: steadier but laggier when still.")]
    [Range(0.5f, 10f)] public float smoothing = 2f;
    [Tooltip("How much smoothing is relaxed when the hand moves fast.")]
    [Range(0f, 60f)] public float speedResponse = 20f;
    [Tooltip("Extrapolate motion to hide delay, at most this far ahead.")]
    [Range(0f, 120f)] public float predictionMs = 50f;

    [Header("Interaction")]
    [Tooltip("Swap if your left hand is reported as the right one.")]
    public bool swapHandedness;
    [Tooltip("Point at far objects and menus and pinch to use them.")]
    public bool farPointing = true;
    [Tooltip("Show the recognised gesture above each hand.")]
    public bool showGestureLabel = true;

    /// <summary>Joint indices: 0 wrist, 1-4 thumb, 5-8 index, 9-12 middle, 13-16 ring, 17-20 little.</summary>
    public sealed class HandState
    {
        public bool tracked, stereo, pinching, holding;
        public Gesture gesture;
        public float pinchDistance;              // relative to palm length
        public Vector3 position;                 // palm centre, world space
        public Quaternion rotation;              // forward: toward the fingers, up: back of the hand
        public readonly Vector3[] joints = new Vector3[OdysseyHandTracker.Joints];   // world space
    }

    public HandState Left => slots[0].state;
    public HandState Right => slots[1].state;
    /// <summary>Raised when a hand starts (true) or stops (false) pinching. Argument: is right hand.</summary>
    public event Action<bool, bool> PinchChanged;

    [Header("Status (read only)")]
    public string status = "Off";
    public float updatesPerSecond;
    [Tooltip("Time from the camera frame to the hand update, milliseconds.")]
    public float latencyMs;
    public float prepareMs, networkMs;

    /// <summary>Counts finished analyses (for measurements).</summary>
    public int Updates { get; private set; }
    public int HandsFound { get; private set; }

    sealed class Slot
    {
        public readonly HandState state = new HandState();
        public readonly Vector3[] filtered = new Vector3[OdysseyHandTracker.Joints];   // tracking space
        public readonly Vector3[] velocity = new Vector3[OdysseyHandTracker.Joints];
        public float lastSeen = -10f, sampleTime, rightVote = 0.5f, changeSince = -1f;
        public bool pinch;
        public Gesture shape;
        public GameObject root, grab, aim;
        public XRDirectInteractor direct;
        public XRRayInteractor ray;
        public LineRenderer pointer;
        public Transform marker;
        public TextMesh label;
        public Material skin, markerMaterial;
        public readonly Transform[] dots = new Transform[OdysseyHandTracker.Joints];
        public readonly LineRenderer[] bones = new LineRenderer[5];
    }

    readonly Slot[] slots = { new Slot(), new Slot() };
    readonly List<Material> materials = new List<Material>();
    OdysseyPassthrough passthrough;
    OdysseyHandTracker tracker;
    byte[] pixels;
    bool busy, failed;
    int lastFrame, counted;
    float rateTime;

    // The frame the running batch looks at.
    Matrix4x4 batchHead;
    long batchExposure;

    void Awake() => passthrough = GetComponent<OdysseyPassthrough>();

    void OnEnable() => Application.onBeforeRender += Collect;

    void OnDisable()
    {
        Application.onBeforeRender -= Collect;
        Shutdown();
    }

    void Shutdown()
    {
        tracker?.Dispose();
        tracker = null;
        foreach (var slot in slots)
        {
            if (slot.root != null) Destroy(slot.root);
            slot.root = null;
            slot.state.tracked = slot.state.pinching = slot.state.holding = slot.pinch = false;
            slot.lastSeen = -10f;
        }
        foreach (var m in materials) Destroy(m);
        materials.Clear();
        busy = false;
        updatesPerSecond = 0;
        status = "Off";
    }

    void Fail(Exception e)
    {
        // An experimental feature must not take the passthrough down with it.
        Debug.LogException(e);
        failed = true;
        Shutdown();
        status = "Hand tracking stopped: " + e.Message;
    }

    void Update()
    {
        if (!passthrough.handTracking)
        {
            if (tracker != null) Shutdown();
            failed = false;
            return;
        }
        if (failed || passthrough.Frame == null || passthrough.EyeCamera == null) return;

        try
        {
            if (tracker == null)
            {
                tracker = OdysseyHandTracker.TryCreate();
                if (tracker == null)
                {
                    status = "Hand models missing in Hands/Resources/OdysseyHands";
                    failed = true;
                    return;
                }
                Build();
            }
            Collect();
            Present();
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    // After the passthrough has read the newest camera frame.
    void LateUpdate()
    {
        if (tracker == null || failed || passthrough.Frame == null) return;
        try
        {
            Collect();
            // Always the newest frame; frames that arrive while busy are skipped, never queued.
            if (passthrough.framesReceived == lastFrame) return;
            if (engine == Engine.Original)
            {
                if (!busy && !tracker.Running) Analyse();
            }
            else if (!busy && !tracker.Running)
            {
                lastFrame = passthrough.framesReceived;
                batchHead = passthrough.ExposureHead;
                batchExposure = passthrough.ExposureQpc;
                tracker.Begin(passthrough.Frame.GetRawTextureData<byte>());
            }
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    // Picks up a finished batch. Called several times per rendered frame to keep the delay short.
    void Collect()
    {
        if (tracker == null || !tracker.Running) return;
        try
        {
            if (!tracker.TryFinish(passthrough.Model, out var hands)) return;
            prepareMs = tracker.PrepareMs;
            networkMs = tracker.NetworkMs;
            Finished(hands, batchHead, batchExposure);
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    // The original path, kept as a fallback.
    async void Analyse()
    {
        busy = true;
        var current = tracker;
        try
        {
            lastFrame = passthrough.framesReceived;
            var data = passthrough.Frame.GetRawTextureData<byte>();
            if (pixels == null || pixels.Length != data.Length) pixels = new byte[data.Length];
            data.CopyTo(pixels);
            var head = passthrough.ExposureHead;
            var exposure = passthrough.ExposureQpc;
            var start = Stopwatch.GetTimestamp();

            var hands = await current.Analyze(pixels, passthrough.Model);
            if (hands == null || current != tracker) return;
            prepareMs = 0;
            networkMs = (Stopwatch.GetTimestamp() - start) * 1000f / Stopwatch.Frequency;
            Finished(hands, head, exposure);
        }
        catch (Exception e)
        {
            if (current != tracker) return;   // shut down while a request was in flight
            Fail(e);
        }
        finally
        {
            if (current == tracker) busy = false;
        }
    }

    void Finished(List<OdysseyHandTracker.Hand> hands, Matrix4x4 head, long exposure)
    {
        var age = OdysseyPassthrough.SecondsSince(exposure) + passthrough.cameraLatencyMs * 0.001f;
        Submit(hands, head, age);

        Updates++;
        HandsFound = hands.Count;
        counted++;
        latencyMs = latencyMs <= 0 ? age * 1000f : Mathf.Lerp(latencyMs, age * 1000f, 0.1f);
        var elapsed = Time.realtimeSinceStartup - rateTime;
        if (elapsed < 1f) return;
        updatesPerSecond = counted / elapsed;
        rateTime = Time.realtimeSinceStartup;
        counted = 0;
        status = Mathf.RoundToInt(updatesPerSecond) + " Hz, " + Mathf.RoundToInt(latencyMs) + " ms behind, hands: " + hands.Count;
    }

    /// <summary>
    /// Assigns hands (head space) to the left and right slots, filters their joints and updates the
    /// gestures. <paramref name="head"/> is the head pose in tracking space at which they were seen,
    /// <paramref name="age"/> how long ago that was in seconds.
    /// </summary>
    public void Submit(List<OdysseyHandTracker.Hand> hands, Matrix4x4 head, float age = 0f)
    {
        var now = Time.realtimeSinceStartup;
        var sampleTime = now - age;
        // Same calibration as the picture, so the skeleton lines up with the hands you see.
        var scale = new Vector3(passthrough.imageScale, passthrough.imageScale, 1f) * passthrough.depthScale;
        var taken = new bool[2];

        foreach (var hand in hands)
        {
            var points = new Vector3[OdysseyHandTracker.Joints];
            for (var i = 0; i < points.Length; i++)
                points[i] = head.MultiplyPoint3x4(Vector3.Scale(hand.joints[i], scale));

            var right = swapHandedness ? 1f - hand.rightScore : hand.rightScore;
            var chosen = -1;
            var nearest = 0.2f;
            for (var s = 0; s < 2; s++)
            {
                if (taken[s] || now - slots[s].lastSeen > 0.4f) continue;
                var d = Vector3.Distance(slots[s].filtered[9], points[9]);
                if (d < nearest) { nearest = d; chosen = s; }
            }
            if (chosen < 0) chosen = right > 0.5f ? 1 : 0;
            if (taken[chosen]) chosen = 1 - chosen;
            if (taken[chosen]) continue;
            taken[chosen] = true;

            var slot = slots[chosen];
            var fresh = now - slot.lastSeen > 0.4f;
            var dt = Mathf.Clamp(sampleTime - slot.sampleTime, 0.005f, 0.2f);
            slot.rightVote = fresh ? right : Mathf.Lerp(slot.rightVote, right, 0.1f);
            slot.lastSeen = now;
            slot.sampleTime = sampleTime;
            slot.state.stereo = hand.stereo;
            for (var i = 0; i < points.Length; i++)
            {
                if (fresh)
                {
                    slot.filtered[i] = points[i];
                    slot.velocity[i] = Vector3.zero;
                    continue;
                }
                // "One euro" filter: heavy smoothing when still, light when moving fast.
                var previous = slot.filtered[i];
                var cutoff = smoothing + speedResponse * slot.velocity[i].magnitude;
                var alpha = 1f / (1f + 1f / (2f * Mathf.PI * cutoff * dt));
                slot.filtered[i] = Vector3.Lerp(previous, points[i], alpha);
                slot.velocity[i] = Vector3.Lerp(slot.velocity[i], (slot.filtered[i] - previous) / dt, 0.4f);
            }
            Recognise(slot, points, now);
        }
    }

    // Gestures from the unfiltered shape of the hand, with hysteresis and a minimum duration.
    void Recognise(Slot slot, Vector3[] j, float now)
    {
        var palm = Mathf.Max(Vector3.Distance(j[0], j[9]), 0.04f);
        var straight = 0;
        var curled = 0;
        var index = 0f;
        var others = 0;    // middle, ring, little that are curled
        for (var finger = 1; finger < 5; finger++)
        {
            var b = 1 + finger * 4;
            var length = Vector3.Distance(j[b], j[b + 1]) + Vector3.Distance(j[b + 1], j[b + 2]) + Vector3.Distance(j[b + 2], j[b + 3]);
            var value = Vector3.Distance(j[b], j[b + 3]) / Mathf.Max(length, 0.01f);
            if (value > straightAbove) straight++;
            if (value < curledBelow) curled++;
            if (finger == 1) index = value;
            else if (value < curledBelow) others++;
        }

        slot.state.pinchDistance = Vector3.Distance(j[4], j[8]) / palm;
        var fist = curled == 4;   // a fist also brings thumb and index together; it is not a pinch
        var wanted = slot.pinch
            ? !fist && slot.state.pinchDistance < Mathf.Max(pinchRelease, pinchStart + 0.05f)
            : !fist && slot.state.pinchDistance < pinchStart;
        if (wanted == slot.pinch) slot.changeSince = -1f;
        else
        {
            if (slot.changeSince < 0f) slot.changeSince = now;
            if (now - slot.changeSince >= (wanted ? pinchHoldMs : releaseHoldMs) * 0.001f)
            {
                slot.pinch = wanted;
                slot.changeSince = -1f;
            }
        }

        slot.shape = slot.pinch ? Gesture.Pinch
            : fist ? Gesture.Fist
            : index > straightAbove && others >= 2 ? Gesture.Point
            : straight >= 3 && curled == 0 ? Gesture.Open
            : Gesture.None;
    }

    void Present()
    {
        var space = passthrough.EyeCamera.transform.parent;
        var toWorld = space != null ? space.localToWorldMatrix : Matrix4x4.identity;
        var head = passthrough.EyeCamera.transform;
        var now = Time.realtimeSinceStartup;

        for (var s = 0; s < 2; s++)
        {
            var slot = slots[s];
            var state = slot.state;
            var unseen = now - slot.lastSeen;
            state.tracked = unseen < 0.2f;
            state.holding = slot.direct.hasSelection || slot.ray.hasSelection;
            var wasPinching = state.pinching;

            // A short dropout must not make a held object fall.
            if (!state.tracked && !(slot.pinch && state.holding && unseen < lostGrace)) slot.pinch = false;
            state.pinching = slot.pinch;
            state.gesture = state.tracked ? slot.shape : Gesture.None;

            if (state.tracked)
            {
                var j = state.joints;
                var ahead = Mathf.Clamp(now - slot.sampleTime, 0f, predictionMs * 0.001f);
                for (var i = 0; i < j.Length; i++)
                    j[i] = toWorld.MultiplyPoint3x4(slot.filtered[i] + Vector3.ClampMagnitude(slot.velocity[i] * ahead, 0.08f));

                state.position = (j[0] + j[5] + j[17]) / 3f;
                var forward = (j[9] - j[0]).normalized;
                var across = (j[17] - j[5]).normalized;
                var back = Vector3.Cross(across, forward) * (s == 1 ? -1f : 1f);
                if (forward != Vector3.zero && back != Vector3.zero)
                    state.rotation = Quaternion.LookRotation(forward, back);
            }

            Drive(slot, head);
            if (wasPinching != state.pinching) PinchChanged?.Invoke(s == 1, state.pinching);
        }
    }

    // Sets the button for this frame; XR Interaction Toolkit reads it after this script has run.
    // QueueManualState must not be used here: queuing again every frame pushes the change back forever.
    static void Press(XRInputButtonReader button, bool down)
    {
        if (down != button.manualPerformed)
        {
            if (down) button.manualFramePerformed = Time.frameCount;
            else button.manualFrameCompleted = Time.frameCount;
        }
        button.manualPerformed = down;
        button.manualValue = down ? 1f : 0f;
    }

    // Moves the visuals and the interactors of one hand.
    void Drive(Slot slot, Transform head)
    {
        var state = slot.state;
        Press(slot.direct.selectInput, state.pinching);
        Press(slot.ray.selectInput, state.pinching);
        Press(slot.ray.uiPressInput, state.pinching);

        // Keep the interactors alive for a moment after losing the hand, so that they can let go.
        var alive = Time.realtimeSinceStartup - slot.lastSeen < lostGrace + 0.3f;
        foreach (var dot in slot.dots) dot.gameObject.SetActive(state.tracked);
        foreach (var bone in slot.bones) bone.enabled = state.tracked;
        slot.marker.gameObject.SetActive(state.tracked);
        slot.label.gameObject.SetActive(state.tracked && showGestureLabel);
        slot.grab.SetActive(alive);

        if (!state.tracked)
        {
            slot.aim.SetActive(alive && state.holding);
            slot.pointer.enabled = false;
            return;
        }

        // Blue: nothing. Yellow: something in reach. Green: holding it. White: pinching air.
        var near = slot.direct.hasHover || slot.direct.hasSelection;
        var far = slot.aim.activeSelf && slot.ray.hasHover;
        var colour = state.holding ? new Color(0.15f, 1f, 0.3f)
            : near || far ? new Color(1f, 0.85f, 0.1f)
            : state.pinching ? Color.white
            : new Color(0.3f, 0.7f, 1f);
        slot.skin.color = colour;
        slot.markerMaterial.color = colour;

        var j = state.joints;
        for (var i = 0; i < slot.dots.Length; i++) slot.dots[i].position = j[i];
        for (var f = 0; f < 5; f++)
        {
            slot.bones[f].SetPosition(0, j[0]);
            for (var k = 0; k < 4; k++) slot.bones[f].SetPosition(k + 1, j[1 + f * 4 + k]);
        }

        var pinchPoint = (j[4] + j[8]) * 0.5f;
        slot.grab.transform.SetPositionAndRotation(pinchPoint, state.rotation);
        // The marker shrinks onto the pinch point as the fingers close.
        var closeness = Mathf.InverseLerp(1.2f, pinchStart, state.pinchDistance);
        slot.marker.position = pinchPoint;
        slot.marker.localScale = Vector3.one * (state.pinching ? 0.028f : Mathf.Lerp(0.004f, 0.016f, closeness));

        slot.label.text = state.holding ? "HOLDING" : state.gesture == Gesture.None ? "-" : state.gesture.ToString().ToUpperInvariant();
        slot.label.color = colour;
        slot.label.transform.position = j[12] + Vector3.up * 0.05f;
        slot.label.transform.rotation = Quaternion.LookRotation(slot.label.transform.position - head.position, Vector3.up);

        // Pointing ray: from near the shoulder through the base of the index finger, which stays
        // steady while the fingers pinch.
        var side = slot == slots[1] ? 1f : -1f;
        var flatRight = Vector3.ProjectOnPlane(head.right, Vector3.up).normalized;
        var shoulder = head.position + flatRight * (0.16f * side) + Vector3.down * 0.18f;
        var direction = (j[5] - shoulder).normalized;
        slot.aim.transform.SetPositionAndRotation(j[5], Quaternion.LookRotation(direction, Vector3.up));

        var useRay = farPointing && (!near || slot.ray.hasSelection);
        slot.aim.SetActive(useRay);
        slot.pointer.enabled = useRay && !slot.ray.hasSelection;
        if (slot.pointer.enabled)
        {
            var length = 1.5f;
            if (slot.ray.TryGetCurrentUIRaycastResult(out var ui)) length = ui.distance;
            else if (slot.ray.TryGetCurrent3DRaycastHit(out var hit)) length = hit.distance;
            slot.pointer.SetPosition(0, j[5] + direction * 0.03f);
            slot.pointer.SetPosition(1, j[5] + direction * length);
        }
    }

    Material Paint(Color colour)
    {
        var material = new Material(Shader.Find("Universal Render Pipeline/Unlit")) { color = colour };
        materials.Add(material);
        return material;
    }

    LineRenderer Line(Transform parent, string name, int count, float width, Material material)
    {
        var line = new GameObject(name).AddComponent<LineRenderer>();
        line.transform.SetParent(parent, false);
        line.useWorldSpace = true;
        line.positionCount = count;
        line.widthMultiplier = width;
        line.sharedMaterial = material;
        line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        line.enabled = false;
        return line;
    }

    static Transform Dot(Transform parent, float size, Material material)
    {
        var dot = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        DestroyImmediate(dot.GetComponent<Collider>());
        dot.transform.SetParent(parent, false);
        dot.transform.localScale = Vector3.one * size;
        var renderer = dot.GetComponent<Renderer>();
        renderer.sharedMaterial = material;
        renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        dot.SetActive(false);
        return dot.transform;
    }

    void Build()
    {
        for (var s = 0; s < 2; s++)
        {
            var slot = slots[s];
            slot.root = new GameObject(s == 0 ? "Odyssey Left Hand" : "Odyssey Right Hand") { hideFlags = HideFlags.DontSave };
            slot.skin = Paint(new Color(0.3f, 0.7f, 1f));
            slot.markerMaterial = Paint(new Color(0.3f, 0.7f, 1f));

            for (var i = 0; i < slot.dots.Length; i++)
                slot.dots[i] = Dot(slot.root.transform, i == 0 ? 0.018f : 0.01f, slot.skin);
            slot.marker = Dot(slot.root.transform, 0.01f, slot.markerMaterial);
            for (var f = 0; f < 5; f++) slot.bones[f] = Line(slot.root.transform, "Finger " + f, 5, 0.004f, slot.skin);
            slot.pointer = Line(slot.root.transform, "Pointer", 2, 0.002f, slot.skin);

            var font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            slot.label = new GameObject("Gesture").AddComponent<TextMesh>();
            slot.label.transform.SetParent(slot.root.transform, false);
            slot.label.font = font;
            slot.label.GetComponent<MeshRenderer>().sharedMaterial = font.material;
            slot.label.anchor = TextAnchor.LowerCenter;
            slot.label.fontSize = 60;
            slot.label.characterSize = 0.0025f;
            slot.label.gameObject.SetActive(false);

            // Only the Default interaction layer: a pinch must never trigger teleporting.
            var layers = InteractionLayerMask.GetMask("Default");

            slot.grab = new GameObject("Grab");
            slot.grab.SetActive(false);
            slot.grab.transform.SetParent(slot.root.transform, false);
            var body = slot.grab.AddComponent<Rigidbody>();
            body.isKinematic = true;
            body.useGravity = false;
            var sphere = slot.grab.AddComponent<SphereCollider>();
            sphere.isTrigger = true;
            sphere.radius = 0.055f;
            slot.direct = slot.grab.AddComponent<XRDirectInteractor>();
            slot.direct.interactionLayers = layers;
            slot.direct.selectInput.inputSourceMode = XRInputButtonReader.InputSourceMode.ManualValue;

            slot.aim = new GameObject("Aim");
            slot.aim.SetActive(false);
            slot.aim.transform.SetParent(slot.root.transform, false);
            slot.ray = slot.aim.AddComponent<XRRayInteractor>();
            slot.ray.interactionLayers = layers;
            slot.ray.maxRaycastDistance = 6f;
            slot.ray.enableUIInteraction = true;
            slot.ray.selectInput.inputSourceMode = XRInputButtonReader.InputSourceMode.ManualValue;
            slot.ray.uiPressInput.inputSourceMode = XRInputButtonReader.InputSourceMode.ManualValue;
        }
    }
}
