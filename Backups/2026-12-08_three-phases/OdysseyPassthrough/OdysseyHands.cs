using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR.Interaction.Toolkit;
using UnityEngine.XR.Interaction.Toolkit.Inputs.Readers;
using UnityEngine.XR.Interaction.Toolkit.Interactors;

/// <summary>
/// Experimental optical hand tracking: draws the tracked hands, recognises pinch / open / fist and
/// lets them use XR Interaction Toolkit objects. Pinch close to an object to grab it; point and
/// pinch to use something farther away, including the settings panel.
/// </summary>
[RequireComponent(typeof(OdysseyPassthrough))]
public class OdysseyHands : MonoBehaviour
{
    public enum Gesture
    {
        None,
        Open,
        Fist,
        Pinch
    }

    [Tooltip("Swap if your left hand is reported as the right one.")]
    public bool swapHandedness;
    [Tooltip("Point at far objects and menus and pinch to use them.")]
    public bool farPointing = true;

    /// <summary>Joint indices: 0 wrist, 1-4 thumb, 5-8 index, 9-12 middle, 13-16 ring, 17-20 little.</summary>
    public sealed class HandState
    {
        public bool tracked, stereo, pinching;
        public Gesture gesture;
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

    sealed class Slot
    {
        public readonly HandState state = new HandState();
        public readonly Vector3[] local = new Vector3[OdysseyHandTracker.Joints];   // tracking space
        public float lastSeen = -10f, rightVote = 0.5f;
        public GameObject root, grab, aim;
        public XRDirectInteractor direct;
        public XRRayInteractor ray;
        public LineRenderer pointer;
        public readonly Transform[] dots = new Transform[OdysseyHandTracker.Joints];
        public readonly LineRenderer[] bones = new LineRenderer[5];
    }

    readonly Slot[] slots = { new Slot(), new Slot() };
    readonly List<Material> materials = new List<Material>();
    OdysseyPassthrough passthrough;
    OdysseyHandTracker tracker;
    byte[] pixels;
    bool busy, failed;
    int lastFrame, analysed;
    float rateTime;

    void Awake() => passthrough = GetComponent<OdysseyPassthrough>();

    void OnDisable() => Shutdown();

    void Shutdown()
    {
        tracker?.Dispose();
        tracker = null;
        foreach (var slot in slots)
        {
            if (slot.root != null) Destroy(slot.root);
            slot.root = null;
            slot.state.tracked = slot.state.pinching = false;
            slot.lastSeen = -10f;
        }
        foreach (var m in materials) Destroy(m);
        materials.Clear();
        busy = false;
        status = "Off";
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
            if (!busy && passthrough.framesReceived != lastFrame) Analyse();
            Present();
        }
        catch (Exception e)
        {
            // An experimental feature must not take the passthrough down with it.
            Debug.LogException(e);
            failed = true;
            Shutdown();
            status = "Hand tracking stopped: " + e.Message;
        }
    }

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

            var hands = await current.Analyze(pixels, passthrough.Model);
            if (hands == null || current != tracker) return;
            Submit(hands, head);

            analysed++;
            if (Time.realtimeSinceStartup - rateTime > 1f)
            {
                status = "Tracking at " + Mathf.RoundToInt(analysed / (Time.realtimeSinceStartup - rateTime)) +
                         " Hz, hands: " + hands.Count;
                rateTime = Time.realtimeSinceStartup;
                analysed = 0;
            }
        }
        catch (Exception e)
        {
            if (current != tracker) return;   // shut down while a request was in flight
            Debug.LogException(e);
            failed = true;
            Shutdown();
            status = "Hand tracking stopped: " + e.Message;
        }
        finally
        {
            if (current == tracker) busy = false;
        }
    }

    /// <summary>
    /// Assigns hands (head space) to the left and right slots and smooths their joints.
    /// <paramref name="head"/> is the head pose in tracking space at which they were seen.
    /// </summary>
    public void Submit(List<OdysseyHandTracker.Hand> hands, Matrix4x4 head)
    {
        var now = Time.realtimeSinceStartup;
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
                var d = Vector3.Distance(slots[s].local[9], points[9]);
                if (d < nearest) { nearest = d; chosen = s; }
            }
            if (chosen < 0) chosen = right > 0.5f ? 1 : 0;
            if (taken[chosen]) chosen = 1 - chosen;
            if (taken[chosen]) continue;
            taken[chosen] = true;

            var slot = slots[chosen];
            var fresh = now - slot.lastSeen > 0.4f;
            slot.rightVote = fresh ? right : Mathf.Lerp(slot.rightVote, right, 0.1f);
            slot.lastSeen = now;
            slot.state.stereo = hand.stereo;
            for (var i = 0; i < points.Length; i++)
            {
                // Smooth jitter, follow real movement quickly.
                var blend = fresh ? 1f : Mathf.Clamp01(0.35f + Vector3.Distance(slot.local[i], points[i]) * 15f);
                slot.local[i] = Vector3.Lerp(slot.local[i], points[i], blend);
            }
        }
    }

    void Present()
    {
        var space = passthrough.EyeCamera.transform.parent;
        var toWorld = space != null ? space.localToWorldMatrix : Matrix4x4.identity;
        var head = passthrough.EyeCamera.transform;

        for (var s = 0; s < 2; s++)
        {
            var slot = slots[s];
            var state = slot.state;
            state.tracked = Time.realtimeSinceStartup - slot.lastSeen < 0.25f;
            var wasPinching = state.pinching;

            if (state.tracked)
            {
                var j = state.joints;
                for (var i = 0; i < j.Length; i++) j[i] = toWorld.MultiplyPoint3x4(slot.local[i]);

                var palm = Mathf.Max(Vector3.Distance(j[0], j[9]), 0.04f);
                var pinch = Vector3.Distance(j[4], j[8]) / palm;
                state.pinching = state.pinching ? pinch < 0.5f : pinch < 0.28f;

                var extended = 0;
                var curled = 0;
                foreach (var tip in new[] { 8, 12, 16, 20 })
                {
                    var reach = Vector3.Distance(j[0], j[tip]) / palm;
                    if (reach > 1.6f) extended++;
                    if (reach < 1.25f) curled++;
                }
                // A fist also brings thumb and index together; it is not a pinch.
                if (curled == 4) state.pinching = false;
                state.gesture = curled == 4 ? Gesture.Fist
                    : state.pinching ? Gesture.Pinch
                    : extended == 4 ? Gesture.Open
                    : Gesture.None;

                state.position = (j[0] + j[5] + j[17]) / 3f;
                var forward = (j[9] - j[0]).normalized;
                var across = (j[17] - j[5]).normalized;
                var back = Vector3.Cross(across, forward) * (s == 1 ? -1f : 1f);
                if (forward != Vector3.zero && back != Vector3.zero)
                    state.rotation = Quaternion.LookRotation(forward, back);
            }
            else
            {
                state.pinching = false;
                state.gesture = Gesture.None;
            }

            Drive(slot, head);
            if (wasPinching != state.pinching) PinchChanged?.Invoke(s == 1, state.pinching);
        }
    }

    // Moves the visuals and the interactors of one hand.
    void Drive(Slot slot, Transform head)
    {
        var state = slot.state;
        var holding = slot.direct.hasSelection || slot.ray.hasSelection;
        slot.direct.selectInput.QueueManualState(state.pinching, state.pinching ? 1f : 0f);
        slot.ray.selectInput.QueueManualState(state.pinching, state.pinching ? 1f : 0f);
        slot.ray.uiPressInput.QueueManualState(state.pinching, state.pinching ? 1f : 0f);

        // Keep the interactors alive for a moment after losing the hand, so that they can let go.
        var alive = Time.realtimeSinceStartup - slot.lastSeen < 0.6f;
        foreach (var dot in slot.dots) dot.gameObject.SetActive(state.tracked);
        foreach (var bone in slot.bones) bone.enabled = state.tracked;
        slot.grab.SetActive(alive);

        if (!state.tracked)
        {
            slot.aim.SetActive(alive && holding);
            slot.pointer.enabled = false;
            return;
        }

        var j = state.joints;
        var colour = state.pinching ? new Color(0.2f, 1f, 0.4f) : new Color(0.3f, 0.7f, 1f);
        slot.dots[0].GetComponent<Renderer>().sharedMaterial.color = colour;
        for (var i = 0; i < slot.dots.Length; i++) slot.dots[i].position = j[i];
        for (var f = 0; f < 5; f++)
        {
            slot.bones[f].SetPosition(0, j[0]);
            for (var k = 0; k < 4; k++) slot.bones[f].SetPosition(k + 1, j[1 + f * 4 + k]);
        }

        var pinchPoint = (j[4] + j[8]) * 0.5f;
        slot.grab.transform.SetPositionAndRotation(pinchPoint, state.rotation);

        // Pointing ray: from near the shoulder through the base of the index finger, which stays
        // steady while the fingers pinch.
        var side = slot == slots[1] ? 1f : -1f;
        var flatRight = Vector3.ProjectOnPlane(head.right, Vector3.up).normalized;
        var shoulder = head.position + flatRight * (0.16f * side) + Vector3.down * 0.18f;
        var direction = (j[5] - shoulder).normalized;
        slot.aim.transform.SetPositionAndRotation(j[5], Quaternion.LookRotation(direction, Vector3.up));

        var near = slot.direct.hasHover || slot.direct.hasSelection;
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

    void Build()
    {
        for (var s = 0; s < 2; s++)
        {
            var slot = slots[s];
            slot.root = new GameObject(s == 0 ? "Odyssey Left Hand" : "Odyssey Right Hand") { hideFlags = HideFlags.DontSave };
            var skin = Paint(new Color(0.3f, 0.7f, 1f));
            var wristMaterial = Paint(new Color(0.3f, 0.7f, 1f));

            for (var i = 0; i < slot.dots.Length; i++)
            {
                var dot = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                DestroyImmediate(dot.GetComponent<Collider>());
                dot.transform.SetParent(slot.root.transform, false);
                dot.transform.localScale = Vector3.one * (i == 0 ? 0.018f : 0.01f);
                var renderer = dot.GetComponent<Renderer>();
                renderer.sharedMaterial = i == 0 ? wristMaterial : skin;
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                dot.SetActive(false);
                slot.dots[i] = dot.transform;
            }
            for (var f = 0; f < 5; f++) slot.bones[f] = Line(slot.root.transform, "Finger " + f, 5, 0.004f, skin);
            slot.pointer = Line(slot.root.transform, "Pointer", 2, 0.002f, skin);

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
            sphere.radius = 0.04f;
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
