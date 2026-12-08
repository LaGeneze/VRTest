// PassthroughBridge: reads the headset cameras through SteamVR (OpenVR IVRTrackedCamera)
// and publishes them to Unity through named shared memory.
//
// Runs as its own process on purpose: Unity already talks to SteamVR through OpenXR, and a
// second VR API inside the editor process is an easy way to crash it.
//
// Rebuild with build.bat (uses the C# compiler that ships with Windows).
using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

static class PassthroughBridge
{
    // ---- Shared memory layout (keep in sync with OdysseyPassthrough.cs) ----
    const int Magic = 0x31544850;            // "PHT1"
    const int MapSize = 1024 + 4 * 1024 * 1024;
    const int OffMagic = 0, OffState = 4, OffLock = 8, OffSequence = 12;
    const int OffExposureQpc = 16, OffWrittenQpc = 24;
    const int OffWidth = 32, OffHeight = 36, OffPoseValid = 40, OffHeadPose = 44;
    const int OffCalib = 96;                 // 2 x (fx fy cx cy, k1..k4, cameraToHead 3x4)
    const int OffEyeCenter = 256, OffStatus = 272, StatusBytes = 240, OffStop = 512, OffPixels = 1024;
    const int StateStarting = 0, StateStreaming = 1, StateError = 2;

    // ---- OpenVR ----
    const int AppOverlay = 2;                // "background" apps get no camera frames
    const int FrameDistorted = 0, FrameUndistorted = 1;
    const int HeaderSize = 112;

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr LoadLibrary(string path);
    [DllImport("openvr_api", CallingConvention = CallingConvention.Cdecl)] static extern uint VR_InitInternal2(ref int error, int appType, string startupInfo);
    [DllImport("openvr_api", CallingConvention = CallingConvention.Cdecl)] static extern void VR_ShutdownInternal();
    [DllImport("openvr_api", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr VR_GetGenericInterface(string version, ref int error);

    [StructLayout(LayoutKind.Sequential)]
    struct Matrix34 { public float m0, m1, m2, m3, m4, m5, m6, m7, m8, m9, m10, m11; }

    delegate int HasCameraFn(uint device, [MarshalAs(UnmanagedType.I1)] ref bool has);
    delegate int FrameSizeFn(uint device, int type, ref uint width, ref uint height, ref uint bytes);
    delegate int IntrinsicsFn(uint device, uint camera, int type, [Out] float[] focal, [Out] float[] center);
    delegate int AcquireFn(uint device, ref ulong handle);
    delegate int ReleaseFn(ulong handle);
    delegate int FrameBufferFn(ulong handle, int type, IntPtr buffer, uint bufferSize, IntPtr header, uint headerSize);
    delegate Matrix34 EyeToHeadFn(int eye);
    delegate uint ArrayPropFn(uint device, int prop, uint tag, byte[] buffer, uint size, ref int error);
    [return: MarshalAs(UnmanagedType.I1)] delegate bool PollEventFn(IntPtr ev, uint size);
    [return: MarshalAs(UnmanagedType.I1)] delegate bool GetBoolFn(string section, string key, ref int error);

    static T Fn<T>(IntPtr table, int index)
    {
        return (T)(object)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, index * IntPtr.Size), typeof(T));
    }

    static MemoryMappedViewAccessor view;

    static void Status(int state, string text)
    {
        Console.WriteLine(text);
        var bytes = new byte[StatusBytes];
        var src = Encoding.UTF8.GetBytes(text);
        Array.Copy(src, bytes, Math.Min(src.Length, StatusBytes - 1));
        view.WriteArray(OffStatus, bytes, 0, bytes.Length);
        view.Write(OffState, state);
    }

    static IntPtr Interface(string name)
    {
        int error = 0;
        var p = VR_GetGenericInterface("FnTable:" + name, ref error);
        if (p == IntPtr.Zero || error != 0) throw new Exception("SteamVR interface unavailable: " + name + " (" + error + ")");
        return p;
    }

    static string FindOpenVrDll()
    {
        var paths = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"openvr\openvrpaths.vrpath");
        var m = Regex.Match(File.ReadAllText(paths), "\"runtime\"\\s*:\\s*\\[\\s*\"([^\"]+)\"");
        if (!m.Success) throw new Exception("SteamVR runtime path not found in " + paths);
        return Path.Combine(m.Groups[1].Value.Replace(@"\\", @"\"), @"bin\win64\openvr_api.dll");
    }

    static bool ParentAlive(Process parent)
    {
        return parent == null || !parent.HasExited;
    }

    static int Main(string[] args)
    {
        string mapName = "OdysseyPassthrough";
        Process parent = null;
        int seconds = 0;                     // 0 = run until told otherwise (test option)
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            if (args[i] == "--map") mapName = args[i + 1];
            if (args[i] == "--parent") parent = Process.GetProcessById(int.Parse(args[i + 1]));
            if (args[i] == "--seconds") seconds = int.Parse(args[i + 1]);
        }

        bool first;
        using (var mutex = new Mutex(true, mapName + ".bridge", out first))
        {
            // A previous bridge may still be shutting down.
            try { if (!first && !mutex.WaitOne(5000)) { Console.WriteLine("A bridge is already running."); return 0; } }
            catch (AbandonedMutexException) { }
            using (var map = MemoryMappedFile.CreateOrOpen(mapName, MapSize))
            using (view = map.CreateViewAccessor())
            {
                view.Write(OffMagic, Magic);
                view.Write(OffSequence, 0);
                view.Write(OffStop, 0);
                try { Run(parent, seconds); return 0; }
                catch (Exception e) { Status(StateError, e.Message); Thread.Sleep(3000); return 1; }
            }
        }
    }

    static void Run(Process parent, int seconds)
    {
        Status(StateStarting, "Waiting for SteamVR...");
        while (Process.GetProcessesByName("vrserver").Length == 0)
        {
            if (!ParentAlive(parent) || view.ReadInt32(OffStop) != 0) return;
            Thread.Sleep(500);
        }

        if (LoadLibrary(FindOpenVrDll()) == IntPtr.Zero) throw new Exception("Could not load openvr_api.dll");
        int error = 0;
        VR_InitInternal2(ref error, AppOverlay, null);
        if (error != 0) throw new Exception("VR_Init failed: " + error);
        try { Stream(parent, seconds); }
        finally { VR_ShutdownInternal(); }
    }

    static void Stream(Process parent, int seconds)
    {
        var camera = Interface("IVRTrackedCamera_006");
        var system = Interface("IVRSystem_022");
        var settings = Interface("IVRSettings_003");

        int se = 0;
        if (!Fn<GetBoolFn>(settings, 5)("camera", "enableCamera", ref se))
            throw new Exception("Camera is disabled: enable it in SteamVR Settings > Camera, then restart SteamVR.");

        var hasCamera = false;
        Fn<HasCameraFn>(camera, 1)(0, ref hasCamera);
        if (!hasCamera) throw new Exception("SteamVR reports no headset camera.");

        uint width = 0, height = 0, bytes = 0;
        int err = Fn<FrameSizeFn>(camera, 2)(0, FrameDistorted, ref width, ref height, ref bytes);
        if (err != 0 || bytes == 0 || width * height > MapSize - OffPixels) throw new Exception("Bad camera frame size, error " + err);

        WriteCalibration(camera, system);
        view.Write(OffWidth, (int)width);
        view.Write(OffHeight, (int)height);

        ulong handle = 0;
        err = Fn<AcquireFn>(camera, 5)(0, ref handle);
        if (err != 0) throw new Exception("AcquireVideoStreamingService failed: " + err);

        var getFrame = Fn<FrameBufferFn>(camera, 7);
        var pollEvent = Fn<PollEventFn>(system, 29);
        var frame = Marshal.AllocHGlobal((int)bytes);
        var header = Marshal.AllocHGlobal(HeaderSize);
        var ev = Marshal.AllocHGlobal(256);
        var rgba = new byte[bytes];
        var gray = new byte[width * height];
        var pose = new float[12];

        try
        {
            Status(StateStarting, "Waiting for the first camera frame...");
            uint last = uint.MaxValue;
            int frames = 0, total = 0, guard = 0;
            var clock = Stopwatch.StartNew();
            var rate = Stopwatch.StartNew();
            var alive = Stopwatch.StartNew();
            double ageSum = 0;

            while ((seconds == 0 || clock.Elapsed.TotalSeconds < seconds) && view.ReadInt32(OffStop) == 0)
            {
                if (alive.ElapsedMilliseconds > 500)
                {
                    alive.Restart();
                    if (!ParentAlive(parent) || Process.GetProcessesByName("vrserver").Length == 0) break;
                    while (pollEvent(ev, 64))
                        if (Marshal.ReadInt32(ev) == 700) return;   // VREvent_Quit
                }

                // Header-only query first; copy the pixels only when the frame is new.
                if (getFrame(handle, FrameDistorted, IntPtr.Zero, 0, header, HeaderSize) != 0 ||
                    (uint)Marshal.ReadInt32(header, 16) == last ||
                    getFrame(handle, FrameDistorted, frame, bytes, header, HeaderSize) != 0)
                {
                    Thread.Sleep(2);
                    continue;
                }
                last = (uint)Marshal.ReadInt32(header, 16);

                Marshal.Copy(frame, rgba, 0, (int)bytes);
                for (int i = 0, j = 0; i < gray.Length; i++, j += 4) gray[i] = rgba[j];   // monochrome cameras
                Marshal.Copy(IntPtr.Add(header, 20), pose, 0, 12);
                long exposure = Marshal.ReadInt64(header, 104);
                long now = Stopwatch.GetTimestamp();
                double age = (now - exposure) * 1000.0 / Stopwatch.Frequency;
                if (age > 1000) continue;            // leftover from an earlier streaming session
                ageSum += age;

                // Seqlock: odd while writing.
                view.Write(OffLock, ++guard);
                Thread.MemoryBarrier();
                view.Write(OffExposureQpc, exposure);
                view.Write(OffWrittenQpc, now);
                view.Write(OffPoseValid, (int)Marshal.ReadByte(header, 20 + 76));
                view.WriteArray(OffHeadPose, pose, 0, 12);
                view.WriteArray(OffPixels, gray, 0, gray.Length);
                view.Write(OffSequence, ++total);
                Thread.MemoryBarrier();
                view.Write(OffLock, ++guard);

                frames++;
                if (total == 1 || rate.ElapsedMilliseconds >= 2000)
                {
                    Status(StateStreaming, string.Format("Streaming {0}x{1}, {2:0} fps, frame age {3:0} ms",
                        width, height, frames / Math.Max(rate.Elapsed.TotalSeconds, 0.001), ageSum / frames));
                    if (total > 1) { frames = 0; ageSum = 0; rate.Restart(); }
                }
            }
        }
        finally
        {
            Fn<ReleaseFn>(camera, 6)(handle);
            Marshal.FreeHGlobal(frame);
            Marshal.FreeHGlobal(header);
            Marshal.FreeHGlobal(ev);
        }
    }

    static void WriteCalibration(IntPtr camera, IntPtr system)
    {
        var getArray = Fn<ArrayPropFn>(system, 26);

        // Prop_CameraToHeadTransforms_Matrix34_Array (2055): two 3x4 float matrices.
        var transforms = new byte[96];
        int pe = 0;
        if (getArray(0, 2055, 20, transforms, 96, ref pe) != 96) throw new Exception("No camera-to-head transforms, error " + pe);

        // Prop_CameraDistortionCoefficients_Float_Array (2073): 8 doubles per camera.
        var distortion = new byte[128];
        pe = 0;
        if (getArray(0, 2073, 1, distortion, 128, ref pe) != 128) throw new Exception("No camera distortion coefficients, error " + pe);

        for (int cam = 0; cam < 2; cam++)
        {
            // The intrinsics reported for the "undistorted" frame type are those of the lens itself;
            // together with the distortion coefficients they describe the raw frame.
            var focal = new float[2];
            var center = new float[2];
            int err = Fn<IntrinsicsFn>(camera, 3)(0, (uint)cam, FrameUndistorted, focal, center);
            if (err != 0) throw new Exception("GetCameraIntrinsics failed: " + err);

            int at = OffCalib + cam * 80;
            view.Write(at, focal[0]);
            view.Write(at + 4, focal[1]);
            view.Write(at + 8, center[0]);
            view.Write(at + 12, center[1]);
            for (int k = 0; k < 4; k++) view.Write(at + 16 + k * 4, (float)BitConverter.ToDouble(distortion, cam * 64 + k * 8));
            for (int m = 0; m < 12; m++) view.Write(at + 32 + m * 4, BitConverter.ToSingle(transforms, cam * 48 + m * 4));
        }

        var eyeToHead = Fn<EyeToHeadFn>(system, 4);
        var l = eyeToHead(0);
        var r = eyeToHead(1);
        view.Write(OffEyeCenter, (l.m3 + r.m3) * 0.5f);
        view.Write(OffEyeCenter + 4, (l.m7 + r.m7) * 0.5f);
        view.Write(OffEyeCenter + 8, (l.m11 + r.m11) * 0.5f);
        Console.WriteLine("Eyes (head space): L=({0:0.0000},{1:0.0000},{2:0.0000}) R=({3:0.0000},{4:0.0000},{5:0.0000})",
            l.m3, l.m7, l.m11, r.m3, r.m7, r.m11);
    }
}
