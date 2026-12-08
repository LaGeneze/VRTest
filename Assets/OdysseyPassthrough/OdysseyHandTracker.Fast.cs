using System.Collections.Generic;
using System.Diagnostics;
using Unity.Burst;
using Unity.Collections;
using Unity.InferenceEngine;
using Unity.Jobs;
using UnityEngine;

/// <summary>
/// Low latency path. One "batch" analyses one camera frame: every crop is prepared at once, every
/// network is started at once, and the results are picked up as soon as all are ready. Nothing
/// waits for a Unity frame in between, and nothing blocks the main thread for the networks.
/// (<see cref="Analyze"/> in the other file is the original, one-after-another path.)
/// </summary>
public sealed partial class OdysseyHandTracker
{
    [BurstCompile]
    struct CropJob : IJob
    {
        [ReadOnly] public NativeArray<byte> pixels;
        public NativeArray<float> target;
        public float centreX, centreY, upX, upY, size, brightnessTarget, minGain;
        public int resolution, cam;

        public void Execute()
        {
            var rightX = -upY;
            var rightY = upX;
            var step = size / resolution;
            var offset = cam * CameraWidth;
            var sum = 0f;
            var inside = 0;
            for (var v = 0; v < resolution; v++)
            {
                var ry = (v + 0.5f - resolution * 0.5f) * step;
                for (var u = 0; u < resolution; u++)
                {
                    var rx = (u + 0.5f - resolution * 0.5f) * step;
                    var x = centreX + rightX * rx - upX * ry;
                    var y = centreY + rightY * rx - upY * ry;
                    var value = 0f;
                    if (x >= 0 && y >= 0 && x < CameraWidth - 1 && y < CameraHeight - 1)
                    {
                        var x0 = (int)x;
                        var y0 = (int)y;
                        var fx = x - x0;
                        var fy = y - y0;
                        var at = y0 * CameraWidth * 2 + offset + x0;
                        var below = at + CameraWidth * 2;
                        var top = pixels[at] + (pixels[at + 1] - pixels[at]) * fx;
                        var bottom = pixels[below] + (pixels[below + 1] - pixels[below]) * fx;
                        value = (top + (bottom - top) * fy) / 255f;
                        sum += value;
                        inside++;
                    }
                    target[(v * resolution + u) * 3] = value;
                }
            }

            var mean = inside > 0 ? sum / inside : 0.4f;
            var gain = Mathf.Clamp(0.4f / Mathf.Max(mean, 0.01f), minGain, 4f);
            var curve = Curve(mean * gain, brightnessTarget);
            for (var i = 0; i < resolution * resolution; i++)
            {
                var value = Mathf.Min(target[i * 3] * gain, 1f);
                if (curve != 1f) value = Mathf.Pow(value, curve);
                target[i * 3] = value;
                target[i * 3 + 1] = value;
                target[i * 3 + 2] = value;
            }
        }
    }

    // One network instance with its own input, so that all can run at the same time.
    sealed class Net
    {
        public Worker worker;
        public NativeArray<float> input;
        public Tensor<float> tensor;
        public Region region;
        public int cam, resolution;
        public bool active;
    }

    // CPU: runs on worker threads, leaves the graphics card to rendering, and the results can be
    // picked up the moment they exist.
    const BackendType FastBackend = BackendType.CPU;

    Net[] hands;          // [camera * 2 + hand]
    Net search;
    NativeArray<byte> image;
    int batch;
    long started;
    bool running;

    public bool Running => running;
    /// <summary>Timings of the last finished batch, milliseconds.</summary>
    public float PrepareMs { get; private set; }
    public float NetworkMs { get; private set; }
    public int NetworksRun { get; private set; }

    static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

    void CreateFast(ModelAsset detectorAsset, ModelAsset landmarkAsset)
    {
        var landmarkModel = ModelLoader.Load(landmarkAsset);
        hands = new Net[4];
        for (var i = 0; i < hands.Length; i++)
            hands[i] = new Net
            {
                worker = new Worker(landmarkModel, FastBackend),
                input = new NativeArray<float>(LandmarkSize * LandmarkSize * 3, Allocator.Persistent),
                cam = i / 2,
                resolution = LandmarkSize
            };
        search = new Net
        {
            worker = new Worker(ModelLoader.Load(detectorAsset), FastBackend),
            input = new NativeArray<float>(DetectorSize * DetectorSize * 3, Allocator.Persistent),
            resolution = DetectorSize
        };
    }

    void DisposeFast()
    {
        if (hands == null) return;
        foreach (var net in new[] { hands[0], hands[1], hands[2], hands[3], search })
        {
            net.tensor?.Dispose();    // waits for the network if it is still running
            net.worker.Dispose();
            net.input.Dispose();
        }
        if (image.IsCreated) image.Dispose();
        hands = null;
        running = false;
    }

    /// <summary>Starts analysing a frame. Only call when <see cref="Running"/> is false.</summary>
    public void Begin(NativeArray<byte> frame)
    {
        if (hands == null) CreateFast(detectorSource, landmarkSource);
        var t0 = Stopwatch.GetTimestamp();
        if (!image.IsCreated || image.Length != frame.Length)
        {
            if (image.IsCreated) image.Dispose();
            image = new NativeArray<byte>(frame.Length, Allocator.Persistent);
        }
        image.CopyFrom(frame);
        batch++;

        // Search one camera per batch, and only while it may be missing a hand.
        var searchCam = batch & 1;
        var known = (hands[searchCam * 2].active ? 1 : 0) + (hands[searchCam * 2 + 1].active ? 1 : 0);
        search.active = known == 0 || (known == 1 && batch % 10 < 2);
        if (search.active)
        {
            search.cam = searchCam;
            // Every other search of a camera looks with the contrast curve.
            // Each camera takes turns: whole picture, then the hand area enlarged; each also darkened.
            var turn = batch >> 1;
            var zoomed = zoomSearch && (turn & 1) != 0;
            search.region = new Region
            {
                centre = zoomed ? new Vector2(CameraWidth * 0.5f, CameraHeight * 0.64f) : new Vector2(CameraWidth, CameraHeight) * 0.5f,
                up = new Vector2(0, -1),
                size = zoomed ? CameraWidth * 0.6f : CameraWidth,
                dark = (turn & 2) != 0
            };
        }

        var jobs = new NativeList<JobHandle>(5, Allocator.Temp);
        foreach (var net in hands)
            if (net.active) jobs.Add(Crop(net));
        if (search.active) jobs.Add(Crop(search));
        JobHandle.CompleteAll(jobs.AsArray());
        NetworksRun = jobs.Length;
        jobs.Dispose();
        var t1 = Stopwatch.GetTimestamp();
        PrepareMs = (float)Ms(t0, t1);

        foreach (var net in hands)
            if (net.active) Start(net, "Identity", "Identity_1", "Identity_2", "Identity_3");
        if (search.active) Start(search, "Identity", "Identity_1");
        JobHandle.ScheduleBatchedJobs();
        started = t1;
        running = true;
    }

    JobHandle Crop(Net net) => new CropJob
    {
        pixels = image,
        target = net.input,
        centreX = net.region.centre.x,
        centreY = net.region.centre.y,
        upX = net.region.up.x,
        upY = net.region.up.y,
        size = net.region.size,
        resolution = net.resolution,
        cam = net.cam,
        brightnessTarget = net.region.dark ? brightnessTarget : 0f,
        minGain = minGain
    }.Schedule();

    static void Start(Net net, params string[] outputs)
    {
        net.tensor?.Dispose();
        net.tensor = new Tensor<float>(new TensorShape(1, net.resolution, net.resolution, 3), net.input);
        net.worker.Schedule(net.tensor);
        foreach (var name in outputs) ((Tensor<float>)net.worker.PeekOutput(name)).ReadbackRequest();
    }

    static bool Done(Net net, params string[] outputs)
    {
        foreach (var name in outputs)
            if (!((Tensor<float>)net.worker.PeekOutput(name)).IsReadbackRequestDone()) return false;
        return true;
    }

    static float[] Output(Net net, string name)
    {
        using (var copy = ((Tensor<float>)net.worker.PeekOutput(name)).ReadbackAndClone())
            return copy.DownloadToArray();
    }

    /// <summary>Returns true, with the hands found, once the current batch is ready. Never waits.</summary>
    public bool TryFinish(OdysseyCameraModel model, out List<Hand> result)
    {
        result = null;
        if (!running) return false;
        var late = Ms(started, Stopwatch.GetTimestamp()) > 500;   // never hang on a lost request
        if (!late)
        {
            foreach (var net in hands)
                if (net.active && !Done(net, "Identity", "Identity_1", "Identity_2", "Identity_3")) return false;
            if (search.active && !Done(search, "Identity", "Identity_1")) return false;
        }
        NetworkMs = (float)Ms(started, Stopwatch.GetTimestamp());
        running = false;

        var found = new[] { new List<Flat>(), new List<Flat>() };
        var following = new[] { new List<Region>(), new List<Region>() };
        for (var cam = 0; cam < 2; cam++)
        {
            var follow = following[cam];
            for (var i = 0; i < 2; i++)
            {
                var net = hands[cam * 2 + i];
                if (!net.active) continue;
                net.active = false;
                var presence = Output(net, "Identity_1")[0];
                if (presence < minPresence)
                {
                    // Look at the same place once more the other way before giving up on it.
                    var again = net.region;
                    again.dark = !again.dark && brightnessTarget > 0f;
                    again.age = 0;
                    if (++again.misses < 2 && brightnessTarget > 0f && !follow.Exists(r => (r.centre - again.centre).magnitude < 0.4f * r.size))
                        follow.Add(again);
                    continue;
                }
                var hand = new Flat();
                Fill(hand, net.region, Output(net, "Identity"), Output(net, "Identity_3"), presence, Output(net, "Identity_2")[0]);
                var next = RegionFrom(hand);
                if (follow.Exists(r => (r.centre - next.centre).magnitude < 0.4f * r.size)) continue;
                // After half a second in the rescue mode, try the normal picture again.
                next.dark = net.region.dark && net.region.age < 15;
                next.age = next.dark ? net.region.age + 1 : 0;
                follow.Add(next);
                found[cam].Add(hand);
            }

            if (search.active && search.cam == cam)
                foreach (var region in Decode(Output(search, "Identity"), Output(search, "Identity_1"), search.region))
                    if (follow.Count < 2 && !follow.Exists(r => (r.centre - region.centre).magnitude < 0.4f * r.size))
                        follow.Add(region);
        }

        // A camera that has lost (or never found) a hand the other one sees: look where it must be.
        if (crossSeed)
            for (var cam = 0; cam < 2; cam++)
                foreach (var seen in found[1 - cam])
                {
                    if (following[cam].Count >= 2 || seen.presence < 0.5f) continue;
                    var there = Project(seen, 1 - cam, cam, model);
                    if (there.HasValue && !following[cam].Exists(r => (r.centre - there.Value.centre).magnitude < 0.5f * Mathf.Max(r.size, there.Value.size)))
                        following[cam].Add(there.Value);
                }

        for (var cam = 0; cam < 2; cam++)
            for (var i = 0; i < following[cam].Count; i++)
            {
                hands[cam * 2 + i].region = following[cam][i];
                hands[cam * 2 + i].active = true;
            }
        search.active = false;
        result = Reconstruct(found, model);
        return true;
    }

    // Where a hand seen by one camera lands in the other, taking its distance from its apparent size.
    static Region? Project(Flat seen, int from, int to, OdysseyCameraModel model)
    {
        var rays = new Ray[Joints];
        for (var i = 0; i < Joints; i++) rays[i] = model.Unproject(seen.pixels[i], from);
        var distance = PalmDistance(rays);
        var there = new Flat();
        for (var i = 0; i < Joints; i++)
        {
            if (!model.Project(rays[i].GetPoint(distance), to, out there.pixels[i])) return null;
        }
        var centre = there.pixels[9];
        if (centre.x < 0 || centre.y < 0 || centre.x >= CameraWidth || centre.y >= CameraHeight) return null;
        var region = RegionFrom(there);
        region.size *= 1.15f;                       // the distance is only a guess
        return region;
    }
}
