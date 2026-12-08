using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Serialization;
using Debug = UnityEngine.Debug;

/// <summary>
/// Camera passthrough for Windows Mixed Reality headsets running on the Oasis SteamVR driver.
/// Starts the PassthroughBridge helper, reads camera frames from shared memory and draws them
/// behind the virtual scene.
/// P / right thumbstick click: passthrough on or off. C / left thumbstick click: settings panel.
/// </summary>
[DefaultExecutionOrder(1000)]
public class OdysseyPassthrough : MonoBehaviour
{
    public enum ViewMode
    {
        MonoLeftCamera,
        MonoRightCamera,
        Stereo
    }

    public enum PoseSource
    {
        DriverTimestamp,
        UnityHistory
    }

    [Header("Passthrough")]
    public bool passthroughOn = true;
    [Tooltip("Mono: both eyes see the same camera. Stereo: each eye gets the camera on its side.")]
    public ViewMode view = ViewMode.MonoLeftCamera;
    [Range(0.5f, 4f)] public float brightness = 1.4f;
    [Range(0.4f, 2f)] public float gamma = 0.9f;

    [Header("Spatial stabilisation")]
    [Tooltip("Keep the picture where the head was when it was taken. Off: the picture is glued to your head.")]
    public bool stabilise = true;
    [Tooltip("DriverTimestamp uses SteamVR's pose at the exact exposure time. UnityHistory guesses with Pose Prediction Ms.")]
    public PoseSource poseSource = PoseSource.DriverTimestamp;
    [Tooltip("How far ahead of 'now' the XR head pose is predicted.")]
    [Range(-50f, 100f)] public float posePredictionMs = 22f;

    [Tooltip("How much older the camera picture really is than its timestamp says. Tune until still objects " +
             "stay put while you turn your head.")]
    [Range(-50f, 200f)] public float cameraLatencyMs = 13.6f;   // measured on this headset, see README

    [Tooltip("Use the lens calibration refitted from a headset recording (StreamingAssets/OdysseyPassthrough/calibration.txt) " +
             "instead of the factory values SteamVR reports.")]
    public bool refinedCalibration = true;

    [Header("Depth (experimental)")]
    [Tooltip("Measure distances with the two cameras and draw the picture on a 3D surface. Places things at their " +
             "own distance, but visibly bends and flickers. Off: one stable distance.")]
    public bool depthReprojection = true;
    [Tooltip("Without depth reprojection: draw tracked hands at their own distance, so they line up with the " +
             "virtual hand. The rest of the picture stays at one distance.")]
    public bool handsAtTrueDepth = true;
    [Tooltip("Let real objects hide virtual ones. Rough edges. Needs depth reprojection.")]
    public bool realWorldOcclusion;
    [Tooltip("A real surface must be this much nearer than a virtual one to hide it, metres.")]
    [Range(-0.05f, 0.3f)] public float occlusionBias = 0.03f;
    [Tooltip("Trims this many depth cells (about 1.3 degrees each) off the outline of near objects.")]
    [Range(0f, 3f)] public float occlusionShrink = 0.5f;
    [Tooltip("Shape the occlusion of your hands from hand tracking instead of the stereo measurement.")]
    public bool handShapedOcclusion = true;
    [Tooltip("How much your hands hide virtual objects. 0: not at all.")]
    [Range(0f, 1f)] public float handOcclusion = 1f;
    [Tooltip("How much of what is measured around your forearm may hide things. 1: all of it, 0: none.")]
    [Range(0f, 1f)] public float forearmOcclusion = 0.5f;
    [Tooltip("How much the rest of the room hides virtual objects. 1: solid surfaces, gaps filled in. Lower: only nearer, directly measured things (patchier). 0: nothing.")]
    [Range(0f, 1f)] public float roomOcclusion = 1f;
    [Tooltip("The earlier occlusion method, for comparison.")]
    public bool classicOcclusion;
    [Tooltip("Distance assumed where depth is unknown, or everywhere when depth is off.")]
    [Range(0.4f, 10f)] public float distance = 1.5f;
    [Tooltip("Only without depth: treat everything below the horizon as lying on the floor. Stretches anything " +
             "that is not really on the floor.")]
    [FormerlySerializedAs("projectFloor")]
    public bool floorProjection;
    [Tooltip("Show both eyes the same flat picture, with no stereo depth. Things look large and far.")]
    public bool flatPicture;

    [Header("Scale calibration")]
    [Tooltip("Apparent size of the real world. 1 = the camera calibration as measured.")]
    [Range(0.6f, 1.4f)] public float imageScale = 1f;
    [Tooltip("Apparent distance of the real world (stereo depth). 1 = as measured.")]
    [Range(0.5f, 2f)] public float depthScale = 1f;

    [Header("Hands (experimental)")]
    [Tooltip("Optical hand tracking from the cameras, with pinch to grab and click.")]
    public bool handTracking = true;

    [Header("Debug")]
    [Tooltip("Colour pixels by source, left camera red and right camera green.")]
    public bool tintByCamera;

    [Header("Scene")]
    [Tooltip("Renderers under these objects are hidden while passthrough is on (colliders stay active).")]
    public GameObject[] hideWhilePassthrough;
    public Shader shader;

    [Header("Status (read only)")]
    public string status = "Not started";
    public int framesReceived;

    // Used by the settings panel and the hand tracker.
    public Texture2D Frame => haveFrame ? frame : null;
    public OdysseyCameraModel Model => model;
    public bool Showing { get; private set; }
    /// <summary>Head pose, in the camera's parent space, at which the current frame was exposed.</summary>
    public Matrix4x4 ExposureHead { get; private set; } = Matrix4x4.identity;
    public Camera EyeCamera => eyeCamera;
    public bool PoseSynced => synced;
    public Texture DepthTexture => depthReady && depth != null ? depth.Depth : null;
    /// <summary>Timestamp (Windows performance counter) of the current camera frame.</summary>
    public long ExposureQpc => exposureQpc;
    public static float SecondsSince(long timestamp)
    {
        QueryPerformanceFrequency(out var frequency);
        return (float)((Now - timestamp) / (double)frequency);
    }
    /// <summary>The clock the camera timestamps use. (Stopwatch in Unity has a different origin.)</summary>
    public static long Now
    {
        get
        {
            QueryPerformanceCounter(out var now);
            return now;
        }
    }
    /// <summary>Seconds since the current camera frame was taken, including the latency correction.</summary>
    public float FrameAge
    {
        get
        {
            QueryPerformanceCounter(out var now);
            return (float)((now - exposureQpc) / (double)qpcFrequency) + cameraLatencyMs * 0.001f;
        }
    }
    public bool SteamVRSync(out Vector3 position, out Quaternion rotation)
    {
        position = syncPosition;
        rotation = syncRotation;
        return synced;
    }

    // Shared memory layout, see Bridge~/PassthroughBridge.cs
    const string MapName = "OdysseyPassthrough";
    const int Magic = 0x31544850;
    const int OffState = 4, OffLock = 8, OffSequence = 12, OffExposureQpc = 16;
    const int OffWidth = 32, OffHeight = 36, OffCalib = 96, OffEyeCenter = 256;
    const int OffStatus = 272, StatusBytes = 240, OffStop = 512, OffPixels = 1024;
    const int OffExposurePose = 520, OffExposurePoseValid = 572;
    const int OffNowLock = 576, OffNowQpc = 584, OffNowPose = 592, OffNowValid = 640;
    const int OffLatencyMs = 644, OffRecord = 648, OffRecordPath = 700, RecordPathBytes = 300;

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr OpenFileMapping(uint access, bool inherit, string name);
    [DllImport("kernel32", SetLastError = true)]
    static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint offsetHigh, uint offsetLow, UIntPtr bytes);
    [DllImport("kernel32")] static extern bool UnmapViewOfFile(IntPtr address);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32")] static extern bool QueryPerformanceCounter(out long value);
    [DllImport("kernel32")] static extern bool QueryPerformanceFrequency(out long value);

    struct PoseSample
    {
        public long time;
        public Vector3 position;
        public Quaternion rotation;
    }

    readonly List<PoseSample> history = new List<PoseSample>(256);
    readonly OdysseyCameraModel model = new OdysseyCameraModel();
    readonly Dictionary<Renderer, bool> hidden = new Dictionary<Renderer, bool>();
    readonly float[] exposurePose = new float[12];
    readonly float[] livePose = new float[12];

    Process bridge;
    IntPtr mapping, memory;
    Texture2D frame;
    Material material, surfaceMaterial;
    Mesh cube, grid;
    GameObject screen, surface;
    MeshRenderer screenRenderer, surfaceRenderer;
    OdysseyDepth depth;
    Camera eyeCamera;
    XROrigin origin;
    InputAction toggle, panelToggle;
    CameraClearFlags savedClearFlags;
    Color savedBackground;
    bool sceneSwapped, haveFrame, synced, depthReady, calibrationRefined;
    readonly Vector4[] handPatch = new Vector4[2];
    readonly Vector4[] handJoints = new Vector4[42];
    OdysseyHands hands;
    int lastSequence;
    long exposureQpc, qpcFrequency;
    Vector3 eyeCenter;
    float nextBridgeStart;
    string lastLogged;

    // SteamVR standing space -> Unity tracking space.
    Vector3 syncPosition;
    Quaternion syncRotation = Quaternion.identity;

    void OnEnable()
    {
        if (Application.platform != RuntimePlatform.WindowsEditor && Application.platform != RuntimePlatform.WindowsPlayer)
        {
            status = "Windows only";
            enabled = false;
            return;
        }

        QueryPerformanceFrequency(out qpcFrequency);
        if (shader == null) shader = Shader.Find("Hidden/OdysseyPassthrough");
        material = new Material(shader);
        cube = BuildCube();
        screen = BuildRenderer("Passthrough Screen", cube, material, out screenRenderer);

        var surfaceShader = Resources.Load<Shader>("OdysseySurface");
        depth = surfaceShader != null ? OdysseyDepth.TryCreate() : null;
        if (depth != null)
        {
            surfaceMaterial = new Material(surfaceShader);
            grid = BuildGrid(OdysseyDepth.Width, OdysseyDepth.Height);
            surface = BuildRenderer("Passthrough Surface", grid, surfaceMaterial, out surfaceRenderer);
        }

        toggle = Button("Toggle passthrough", "<Keyboard>/p", "<XRController>{RightHand}/thumbstickClicked");
        toggle.performed += OnToggle;
        panelToggle = Button("Passthrough settings", "<Keyboard>/c", "<XRController>{LeftHand}/thumbstickClicked");
        panelToggle.performed += OnPanel;

        if (GetComponent<OdysseyPanel>() == null) gameObject.AddComponent<OdysseyPanel>();
        if (GetComponent<OdysseyHands>() == null) gameObject.AddComponent<OdysseyHands>();
        if (GetComponent<OdysseyRecorder>() == null) gameObject.AddComponent<OdysseyRecorder>();
        GetComponent<OdysseyPanel>().Load();   // the choices made in the panel, over the scene's values

        Application.onBeforeRender += BeforeRender;
        StartBridge();
    }

    static InputAction Button(string name, params string[] bindings)
    {
        var action = new InputAction(name, InputActionType.Button);
        foreach (var binding in bindings) action.AddBinding(binding);
        action.Enable();
        return action;
    }

    GameObject BuildRenderer(string name, Mesh mesh, Material mat, out MeshRenderer meshRenderer)
    {
        var go = new GameObject(name) { hideFlags = HideFlags.DontSave };
        go.transform.SetParent(transform, false);
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        meshRenderer = go.AddComponent<MeshRenderer>();
        meshRenderer.sharedMaterial = mat;
        meshRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        meshRenderer.receiveShadows = false;
        meshRenderer.enabled = false;
        return go;
    }

    void OnDisable()
    {
        Application.onBeforeRender -= BeforeRender;
        if (toggle != null) { toggle.performed -= OnToggle; toggle.Dispose(); toggle = null; }
        if (panelToggle != null) { panelToggle.performed -= OnPanel; panelToggle.Dispose(); panelToggle = null; }
        SwapScene(false);
        Showing = false;

        if (memory != IntPtr.Zero) Marshal.WriteInt32(memory, OffStop, 1);   // ask the bridge to exit cleanly
        CloseMapping();
        if (bridge != null)
        {
            try { if (!bridge.WaitForExit(1500)) bridge.Kill(); }
            catch (InvalidOperationException) { }
            bridge.Dispose();
            bridge = null;
        }

        depth?.Dispose();
        depth = null;
        foreach (var o in new UnityEngine.Object[] { screen, surface, material, surfaceMaterial, cube, grid, frame })
            if (o != null) Destroy(o);
        frame = null;
        haveFrame = synced = depthReady = false;
        history.Clear();
    }

    void OnToggle(InputAction.CallbackContext _) => passthroughOn = !passthroughOn;

    void OnPanel(InputAction.CallbackContext _)
    {
        var panel = GetComponent<OdysseyPanel>();
        if (panel != null) panel.Toggle();
    }

    void StartBridge()
    {
        nextBridgeStart = Time.realtimeSinceStartup + 5f;
        var exe = Path.Combine(Application.streamingAssetsPath, "OdysseyPassthrough", "PassthroughBridge.exe");
        if (!File.Exists(exe))
        {
            SetStatus("Bridge not built: run Assets/OdysseyPassthrough/Bridge~/build.bat");
            return;
        }
        try
        {
            bridge?.Dispose();
            bridge = Process.Start(new ProcessStartInfo(exe, "--parent " + Process.GetCurrentProcess().Id)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch (Exception e)
        {
            SetStatus("Could not start bridge: " + e.Message);
        }
    }

    void Update()
    {
        if (bridge != null && bridge.HasExited && Time.realtimeSinceStartup > nextBridgeStart)
        {
            CloseMapping();
            StartBridge();
        }

        if (eyeCamera == null) eyeCamera = Camera.main;
        if (origin == null) origin = FindFirstObjectByType<XROrigin>();

        ReadFrame();

        Showing = passthroughOn && haveFrame && eyeCamera != null;
        SwapScene(Showing);
        var useDepth = Showing && depthReprojection && depthReady;
        screenRenderer.enabled = Showing && !useDepth;
        if (surfaceRenderer != null) surfaceRenderer.enabled = useDepth;
    }

    bool OpenMapping()
    {
        if (memory != IntPtr.Zero) return true;
        const uint readWrite = 0x0002 | 0x0004;
        mapping = OpenFileMapping(readWrite, false, MapName);
        if (mapping == IntPtr.Zero) return false;
        memory = MapViewOfFile(mapping, readWrite, 0, 0, UIntPtr.Zero);
        if (memory != IntPtr.Zero && Marshal.ReadInt32(memory) == Magic) return true;
        CloseMapping();
        return false;
    }

    void CloseMapping()
    {
        if (memory != IntPtr.Zero) UnmapViewOfFile(memory);
        if (mapping != IntPtr.Zero) CloseHandle(mapping);
        memory = mapping = IntPtr.Zero;
        lastSequence = 0;
    }

    /// <summary>Asks the bridge to record raw frames and head poses into a folder, or to stop (null).</summary>
    public bool Record(string folder)
    {
        if (memory == IntPtr.Zero) return false;
        if (folder != null)
        {
            var path = new byte[RecordPathBytes];
            var text = Encoding.UTF8.GetBytes(folder);
            if (text.Length >= RecordPathBytes) return false;
            text.CopyTo(path, 0);
            Marshal.Copy(path, 0, IntPtr.Add(memory, OffRecordPath), RecordPathBytes);
        }
        Marshal.WriteInt32(memory, OffRecord, folder != null ? 1 : 0);
        return true;
    }

    void ReadFrame()
    {
        if (!OpenMapping()) return;
        Marshal.WriteInt32(memory, OffLatencyMs, BitConverter.ToInt32(BitConverter.GetBytes(cameraLatencyMs), 0));

        var bytes = new byte[StatusBytes];
        Marshal.Copy(IntPtr.Add(memory, OffStatus), bytes, 0, StatusBytes);
        SetStatus(Encoding.UTF8.GetString(bytes).TrimEnd('\0'));
        if (Marshal.ReadInt32(memory, OffState) == 2) return;

        var before = Marshal.ReadInt32(memory, OffLock);
        var sequence = Marshal.ReadInt32(memory, OffSequence);
        if ((before & 1) != 0 || sequence == 0 || sequence == lastSequence) return;

        var width = Marshal.ReadInt32(memory, OffWidth);
        var height = Marshal.ReadInt32(memory, OffHeight);
        if (frame == null || frame.width != width || frame.height != height)
        {
            if (frame != null) Destroy(frame);
            frame = new Texture2D(width, height, TextureFormat.R8, false, true)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
        }

        var exposure = Marshal.ReadInt64(memory, OffExposureQpc);
        var poseValid = Marshal.ReadInt32(memory, OffExposurePoseValid) != 0;
        Marshal.Copy(IntPtr.Add(memory, OffExposurePose), exposurePose, 0, 12);
        frame.LoadRawTextureData(IntPtr.Add(memory, OffPixels), width * height);
        if (Marshal.ReadInt32(memory, OffLock) != before) return;   // torn read, take the next one
        frame.Apply(false);

        lastSequence = sequence;
        exposureQpc = exposure;
        framesReceived++;
        if (!haveFrame || calibrationRefined != refinedCalibration) ReadCalibration();
        haveFrame = true;

        if (history.Count == 0) return;

        // Where was the head when this picture was taken?
        if (poseSource == PoseSource.DriverTimestamp && synced && poseValid)
        {
            FromSteamVR(exposurePose, out var p, out var q);
            ExposureHead = Matrix4x4.TRS(syncPosition + syncRotation * p, syncRotation * q, Vector3.one);
        }
        else
        {
            var pose = PoseAt(exposureQpc - Ticks(posePredictionMs + cameraLatencyMs));
            ExposureHead = Matrix4x4.TRS(pose.position, pose.rotation, Vector3.one) * Matrix4x4.Translate(-eyeCenter);
        }

        if (depth != null && depthReprojection)
        {
            depth.Process(frame, model, ExposureHead, distance);
            if (realWorldOcclusion)
            {
                if (hands == null) TryGetComponent(out hands);
                var count = handShapedOcclusion && handTracking && hands != null
                    ? hands.JointsAt(FrameAge, ExposureHead, handJoints) : 0;
                depth.Occlude(occlusionShrink, handJoints, count, handOcclusion, forearmOcclusion, roomOcclusion, classicOcclusion);
            }
            depthReady = true;
        }
        else
        {
            depthReady = false;
        }
    }

    long Ticks(float milliseconds) => (long)(milliseconds * 0.001 * qpcFrequency);

    // 3x4 SteamVR pose (right handed, -z forward) to a Unity position and rotation.
    static void FromSteamVR(float[] m, out Vector3 position, out Quaternion rotation)
    {
        position = new Vector3(m[3], m[7], -m[11]);
        var forward = new Vector3(-m[2], -m[6], m[10]);
        var up = new Vector3(m[1], m[5], -m[9]);
        rotation = Quaternion.LookRotation(forward, up);
    }

    void ReadCalibration()
    {
        var values = new float[40];
        Marshal.Copy(IntPtr.Add(memory, OffCalib), values, 0, 40);
        var eye = new float[3];
        Marshal.Copy(IntPtr.Add(memory, OffEyeCenter), eye, 0, 3);
        eyeCenter = new Vector3(eye[0], eye[1], -eye[2]);   // OpenVR -> Unity handedness

        for (var cam = 0; cam < 2; cam++)
        {
            var at = cam * 20;
            model.intrinsics[cam] = new Vector4(values[at], values[at + 1], values[at + 2], values[at + 3]);
            model.distortion[cam] = new Vector4(values[at + 4], values[at + 5], values[at + 6], values[at + 7]);
            var cameraToHead = Matrix4x4.identity;
            for (var r = 0; r < 3; r++)
                for (var c = 0; c < 4; c++)
                    cameraToHead[r, c] = values[at + 8 + r * 4 + c];
            model.headToCamera[cam] = cameraToHead.inverse * Matrix4x4.Scale(new Vector3(1, 1, -1));
        }

        calibrationRefined = refinedCalibration;
        if (!refinedCalibration) return;
        var file = Path.Combine(Application.streamingAssetsPath, "OdysseyPassthrough", "calibration.txt");
        if (File.Exists(file) && !model.Refine(File.ReadAllLines(file)))
            Debug.LogWarning("[OdysseyPassthrough] calibration.txt belongs to another headset; using factory values.");
    }

    // Runs after the tracked pose drivers have written the final head pose of this frame.
    [BeforeRenderOrder(30000)]
    void BeforeRender()
    {
        if (eyeCamera == null) return;

        QueryPerformanceCounter(out var now);
        var head = eyeCamera.transform;
        history.Add(new PoseSample { time = now, position = head.localPosition, rotation = head.localRotation });
        if (history.Count > 200) history.RemoveRange(0, 50);

        UpdateSync();

        if (!haveFrame || frame == null) return;

        var parent = head.parent != null ? head.parent.localToWorldMatrix : Matrix4x4.identity;
        var current = head.localToWorldMatrix;
        var anchor = stabilise
            ? parent * ExposureHead
            : parent * Matrix4x4.TRS(head.localPosition, head.localRotation, Vector3.one) * Matrix4x4.Translate(-eyeCenter);

        // Send everything every frame: Unity can drop values set on a runtime material, and
        // without the lens calibration the whole background turns black.
        Apply(material, current);
        material.SetMatrix("_WorldToHead", anchor.inverse);
        material.SetVector("_Center", anchor.MultiplyPoint3x4(eyeCenter));
        material.SetFloat("_Radius", distance);
        material.SetFloat("_FloorY", origin != null && origin.Origin != null ? origin.Origin.transform.position.y : 0f);
        material.SetFloat("_UseFloor", floorProjection ? 1f : 0f);
        PlaceHandPatches();

        if (surfaceMaterial != null && depthReady)
        {
            Apply(surfaceMaterial, current);
            surfaceMaterial.SetTexture("_DepthTex", depth.Depth);
            surfaceMaterial.SetVector("_GridSize", OdysseyDepth.GridSize);
            surfaceMaterial.SetVector("_AngleRange", OdysseyDepth.AngleRange);
            surfaceMaterial.SetMatrix("_HeadToWorld", anchor);
            surfaceMaterial.SetFloat("_Occlusion", realWorldOcclusion ? 1f : 0f);
            surfaceMaterial.SetTexture("_OccludeTex", depth.Occlusion);
            surfaceMaterial.SetFloat("_OcclusionBias", occlusionBias);
        }
    }

    // Tells the picture shader where the hands are, fading in and out so that nothing pops.
    void PlaceHandPatches()
    {
        if (hands == null) TryGetComponent(out hands);
        for (var i = 0; i < 2; i++)
        {
            var state = hands == null ? null : i == 0 ? hands.Left : hands.Right;
            var wanted = handsAtTrueDepth && handTracking && state != null && state.tracked;
            var weight = Mathf.MoveTowards(handPatch[i].w, wanted ? 1f : 0f, Time.unscaledDeltaTime / 0.15f);
            var position = wanted ? state.position : (Vector3)handPatch[i];
            handPatch[i] = new Vector4(position.x, position.y, position.z, weight);
            material.SetVector(i == 0 ? "_Hand0" : "_Hand1", handPatch[i]);
        }
    }

    void Apply(Material target, Matrix4x4 currentHead)
    {
        target.SetTexture("_MainTex", frame);
        model.Apply(target, frame.width, frame.height);
        target.SetVector("_HeadPosition", currentHead.GetColumn(3));
        target.SetVector("_HeadRight", ((Vector3)currentHead.GetColumn(0)).normalized);
        target.SetFloat("_ViewMode", (float)view);
        target.SetFloat("_TintByCamera", tintByCamera ? 1f : 0f);
        target.SetFloat("_Gain", brightness);
        target.SetFloat("_Gamma", gamma);
        target.SetFloat("_ImageScale", imageScale);
        target.SetFloat("_DepthScale", depthScale);
        target.SetFloat("_Flat", flatPicture ? 1f : 0f);
    }

    // Relates SteamVR's tracking space to Unity's by comparing the same head pose seen by both,
    // only while the head is nearly still, so that timing differences do not matter.
    void UpdateSync()
    {
        if (memory == IntPtr.Zero || history.Count < 12 || framesReceived == 0) return;
        var before = Marshal.ReadInt32(memory, OffNowLock);
        if ((before & 1) != 0 || Marshal.ReadInt32(memory, OffNowValid) == 0) return;
        var time = Marshal.ReadInt64(memory, OffNowQpc);
        Marshal.Copy(IntPtr.Add(memory, OffNowPose), livePose, 0, 12);
        if (Marshal.ReadInt32(memory, OffNowLock) != before) return;

        var latest = history[history.Count - 1];
        var earlier = history[history.Count - 10];
        var still = Quaternion.Angle(latest.rotation, earlier.rotation) < 0.6f &&
                    Vector3.Distance(latest.position, earlier.position) < 0.006f;
        if (synced && !still) return;

        var unity = PoseAt(time - Ticks(posePredictionMs));
        var originPosition = unity.position - unity.rotation * eyeCenter;
        FromSteamVR(livePose, out var p, out var q);
        var rotation = unity.rotation * Quaternion.Inverse(q);

        var jumped = !synced || Quaternion.Angle(rotation, syncRotation) > 8f ||
                     Vector3.Distance(syncPosition + syncRotation * p, originPosition) > 0.2f;
        var blend = jumped ? 1f : 0.03f;
        syncRotation = Quaternion.Slerp(syncRotation, rotation, blend);
        syncPosition = Vector3.Lerp(syncPosition, originPosition - syncRotation * p, blend);
        synced = true;
    }

    PoseSample PoseAt(long time)
    {
        for (var i = history.Count - 1; i > 0; i--)
        {
            var a = history[i - 1];
            var b = history[i];
            if (a.time > time) continue;
            var t = b.time > a.time ? Mathf.Clamp01((float)((double)(time - a.time) / (b.time - a.time))) : 1f;
            return new PoseSample
            {
                time = time,
                position = Vector3.Lerp(a.position, b.position, t),
                rotation = Quaternion.Slerp(a.rotation, b.rotation, t)
            };
        }
        return history[0];
    }

    // Passthrough replaces the sky and the virtual room; interactables and UI stay.
    void SwapScene(bool on)
    {
        if (on == sceneSwapped) return;
        sceneSwapped = on;

        if (on)
        {
            savedClearFlags = eyeCamera.clearFlags;
            savedBackground = eyeCamera.backgroundColor;
            eyeCamera.clearFlags = CameraClearFlags.SolidColor;
            eyeCamera.backgroundColor = Color.black;

            if (hideWhilePassthrough == null) return;
            foreach (var root in hideWhilePassthrough)
            {
                if (root == null) continue;
                foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                {
                    if (hidden.ContainsKey(r)) continue;
                    hidden[r] = r.forceRenderingOff;
                    r.forceRenderingOff = true;
                }
            }
        }
        else
        {
            if (eyeCamera != null)
            {
                eyeCamera.clearFlags = savedClearFlags;
                eyeCamera.backgroundColor = savedBackground;
            }
            foreach (var pair in hidden)
                if (pair.Key != null) pair.Key.forceRenderingOff = pair.Value;
            hidden.Clear();
        }
    }

    void SetStatus(string text)
    {
        status = text;
        // Log changes of state, not every fps update.
        var key = text.StartsWith("Streaming", StringComparison.Ordinal) ? "Streaming" : text;
        if (key == lastLogged) return;
        lastLogged = key;
        Debug.Log("[OdysseyPassthrough] " + text);
    }

    static Mesh BuildCube()
    {
        var v = new Vector3[8];
        for (var i = 0; i < 8; i++)
            v[i] = new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1) * 2f;
        var mesh = new Mesh { name = "PassthroughCube", hideFlags = HideFlags.DontSave };
        mesh.vertices = v;
        mesh.triangles = new[]
        {
            0, 2, 1, 1, 2, 3,  4, 5, 6, 5, 7, 6,  0, 1, 4, 1, 5, 4,
            2, 6, 3, 3, 6, 7,  0, 4, 2, 2, 4, 6,  1, 3, 5, 3, 7, 5
        };
        mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 100000f);   // never frustum-culled
        return mesh;
    }

    static Mesh BuildGrid(int width, int height)
    {
        var vertices = new Vector3[width * height];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                vertices[y * width + x] = new Vector3(x / (width - 1f), y / (height - 1f), 0);
        var triangles = new int[(width - 1) * (height - 1) * 6];
        var t = 0;
        for (var y = 0; y < height - 1; y++)
        {
            for (var x = 0; x < width - 1; x++)
            {
                var i = y * width + x;
                triangles[t++] = i; triangles[t++] = i + width; triangles[t++] = i + 1;
                triangles[t++] = i + 1; triangles[t++] = i + width; triangles[t++] = i + width + 1;
            }
        }
        var mesh = new Mesh { name = "PassthroughGrid", hideFlags = HideFlags.DontSave };
        mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
        mesh.vertices = vertices;
        mesh.triangles = triangles;
        mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 100000f);
        return mesh;
    }
}
