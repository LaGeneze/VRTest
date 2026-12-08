using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.InputSystem;
using Debug = UnityEngine.Debug;

/// <summary>
/// Camera passthrough for Windows Mixed Reality headsets running on the Oasis SteamVR driver.
/// Starts the PassthroughBridge helper, reads camera frames from shared memory and draws them
/// behind the virtual scene. Toggle with P or a click of the right thumbstick.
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

    [Header("Passthrough")]
    public bool passthroughOn = true;
    [Tooltip("Mono shows both eyes the same picture. Stereo gives each eye its own camera: it adds " +
             "depth, but anything not at the assumed distance looks different in each eye.")]
    public ViewMode view = ViewMode.MonoLeftCamera;
    [Tooltip("Assumed distance of the real world, in metres. Things at this distance line up best.")]
    [Range(0.4f, 10f)] public float distance = 1.5f;
    [Tooltip("Treat everything below the horizon as lying on the floor, which improves its depth.")]
    public bool projectFloor = true;
    [Range(0.5f, 4f)] public float brightness = 1.4f;
    [Range(0.4f, 2f)] public float gamma = 0.9f;
    [Tooltip("How far ahead of 'now' the XR head pose is predicted. Tune if the image swims when you turn.")]
    [Range(-50f, 100f)] public float posePredictionMs = 22f;
    [Tooltip("Debug: colour pixels by source, left camera red and right camera green.")]
    public bool tintByCamera;

    [Header("Scene")]
    [Tooltip("Renderers under these objects are hidden while passthrough is on (colliders stay active).")]
    public GameObject[] hideWhilePassthrough;
    public Shader shader;

    [Header("Status (read only)")]
    public string status = "Not started";
    public int framesReceived;

    // Shared memory layout, see Bridge~/PassthroughBridge.cs
    const string MapName = "OdysseyPassthrough";
    const int Magic = 0x31544850;
    const int OffState = 4, OffLock = 8, OffSequence = 12, OffExposureQpc = 16;
    const int OffWidth = 32, OffHeight = 36, OffCalib = 96, OffEyeCenter = 256;
    const int OffStatus = 272, StatusBytes = 240, OffStop = 512, OffPixels = 1024;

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
    readonly Matrix4x4[] cameraToHead = new Matrix4x4[2];
    readonly Vector4[] intrinsics = new Vector4[2];
    readonly Vector4[] distortion = new Vector4[2];
    readonly Dictionary<Renderer, bool> hidden = new Dictionary<Renderer, bool>();

    Process bridge;
    IntPtr mapping, memory;
    Texture2D frame;
    Material material;
    Mesh cube;
    GameObject screen;
    MeshRenderer screenRenderer;
    Camera eyeCamera;
    XROrigin origin;
    InputAction toggle;
    CameraClearFlags savedClearFlags;
    Color savedBackground;
    bool sceneSwapped, haveFrame;
    int lastSequence;
    long exposureQpc, qpcFrequency;
    Vector3 eyeCenter;
    float nextBridgeStart;
    string lastLogged;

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

        screen = new GameObject("Passthrough Screen") { hideFlags = HideFlags.DontSave };
        screen.transform.SetParent(transform, false);
        screen.AddComponent<MeshFilter>().sharedMesh = cube;
        screenRenderer = screen.AddComponent<MeshRenderer>();
        screenRenderer.sharedMaterial = material;
        screenRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        screenRenderer.receiveShadows = false;
        screenRenderer.enabled = false;

        toggle = new InputAction("Toggle passthrough", InputActionType.Button);
        toggle.AddBinding("<Keyboard>/p");
        toggle.AddBinding("<XRController>{RightHand}/thumbstickClicked");
        toggle.performed += OnToggle;
        toggle.Enable();

        Application.onBeforeRender += BeforeRender;
        StartBridge();
    }

    void OnDisable()
    {
        Application.onBeforeRender -= BeforeRender;
        if (toggle != null) { toggle.performed -= OnToggle; toggle.Dispose(); toggle = null; }
        SwapScene(false);

        if (memory != IntPtr.Zero) Marshal.WriteInt32(memory, OffStop, 1);   // ask the bridge to exit cleanly
        CloseMapping();
        if (bridge != null)
        {
            try { if (!bridge.WaitForExit(1500)) bridge.Kill(); }
            catch (InvalidOperationException) { }
            bridge.Dispose();
            bridge = null;
        }

        if (screen != null) Destroy(screen);
        if (material != null) Destroy(material);
        if (cube != null) Destroy(cube);
        if (frame != null) Destroy(frame);
        frame = null;
        haveFrame = false;
        history.Clear();
    }

    void OnToggle(InputAction.CallbackContext _) => passthroughOn = !passthroughOn;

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

        ReadFrame();

        if (eyeCamera == null) eyeCamera = Camera.main;
        if (origin == null) origin = FindFirstObjectByType<XROrigin>();

        var show = passthroughOn && haveFrame && eyeCamera != null;
        SwapScene(show);
        screenRenderer.enabled = show;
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

    void ReadFrame()
    {
        if (!OpenMapping()) return;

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
        frame.LoadRawTextureData(IntPtr.Add(memory, OffPixels), width * height);
        if (Marshal.ReadInt32(memory, OffLock) != before) return;   // torn read, take the next one
        frame.Apply(false);

        lastSequence = sequence;
        exposureQpc = exposure;
        framesReceived++;
        if (!haveFrame) ReadCalibration();
        haveFrame = true;
    }

    void ReadCalibration()
    {
        var values = new float[40];
        Marshal.Copy(IntPtr.Add(memory, OffCalib), values, 0, 40);
        for (var cam = 0; cam < 2; cam++)
        {
            var at = cam * 20;
            intrinsics[cam] = new Vector4(values[at], values[at + 1], values[at + 2], values[at + 3]);
            distortion[cam] = new Vector4(values[at + 4], values[at + 5], values[at + 6], values[at + 7]);
            var m = Matrix4x4.identity;
            for (var r = 0; r < 3; r++)
                for (var c = 0; c < 4; c++)
                    m[r, c] = values[at + 8 + r * 4 + c];
            cameraToHead[cam] = m;
        }

        var eye = new float[3];
        Marshal.Copy(IntPtr.Add(memory, OffEyeCenter), eye, 0, 3);
        eyeCenter = new Vector3(eye[0], eye[1], -eye[2]);   // OpenVR -> Unity handedness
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

        if (!haveFrame || frame == null) return;

        // Send everything every frame: Unity can drop values set on a runtime material, and
        // without the lens calibration the whole background turns black.
        material.SetTexture("_MainTex", frame);
        material.SetVector("_FrameSize", new Vector4(frame.width, frame.height, 0, 0));
        for (var cam = 0; cam < 2; cam++)
        {
            material.SetVector("_Intr" + cam, intrinsics[cam]);
            material.SetVector("_Dist" + cam, distortion[cam]);
        }

        // The picture is a little old: anchor it where the head was when it was taken.
        var pose = PoseAt(exposureQpc - (long)(posePredictionMs * 0.001 * qpcFrequency));
        var parent = head.parent != null ? head.parent.localToWorldMatrix : Matrix4x4.identity;
        var eyes = parent * Matrix4x4.TRS(pose.position, pose.rotation, Vector3.one);
        var headToWorld = eyes * Matrix4x4.Translate(-eyeCenter) * Matrix4x4.Scale(new Vector3(1, 1, -1));

        material.SetMatrix("_WorldToCam0", (headToWorld * cameraToHead[0]).inverse);
        material.SetMatrix("_WorldToCam1", (headToWorld * cameraToHead[1]).inverse);
        material.SetVector("_Center", eyes.GetColumn(3));
        var current = head.localToWorldMatrix;
        material.SetVector("_HeadPosition", current.GetColumn(3));
        material.SetVector("_HeadRight", ((Vector3)current.GetColumn(0)).normalized);
        material.SetFloat("_TintByCamera", tintByCamera ? 1f : 0f);
        material.SetFloat("_ViewMode", (float)view);
        material.SetFloat("_Radius", distance);
        material.SetFloat("_FloorY", origin != null && origin.Origin != null ? origin.Origin.transform.position.y : 0f);
        material.SetFloat("_UseFloor", projectFloor ? 1f : 0f);
        material.SetFloat("_Gain", brightness);
        material.SetFloat("_Gamma", gamma);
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
}
