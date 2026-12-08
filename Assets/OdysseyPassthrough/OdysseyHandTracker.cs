using System;
using System.Collections.Generic;
using Unity.InferenceEngine;
using UnityEngine;

/// <summary>
/// Finds hands in the two headset camera images with the BlazeHand (MediaPipe) networks and places
/// their 21 joints in head space: by triangulation when both cameras see the hand, otherwise from
/// its apparent size. Knows nothing about the scene.
/// </summary>
public sealed partial class OdysseyHandTracker : IDisposable
{
    public const int Joints = 21;

    public sealed class Hand
    {
        public readonly Vector3[] joints = new Vector3[Joints];   // head space, metres
        public float rightScore;                                  // 0 = left hand, 1 = right hand
        public bool stereo;                                       // triangulated
        /// <summary>
        /// Joints both cameras agree on (bit per joint): measured. The rest are placed from one camera
        /// or by guesswork: inferred, and not to be relied on for directions.
        /// </summary>
        public int measured;
        public bool Measured(int joint) => (measured & (1 << joint)) != 0;
        public float confidence;
        /// <summary>The landmark network's own confidence in its best view of this hand, 0..1.</summary>
        public float presence = 1f;
        /// <summary>
        /// The shape of the hand as each camera's network sees it (metres, relative to the hand, axes of
        /// head space). Better for gestures and finger directions than the joints above, which add the
        /// errors of both cameras.
        /// </summary>
        public readonly List<Vector3[]> shapes = new List<Vector3[]>(2);
        public readonly List<float> shapeWeights = new List<float>(2);
    }

    struct Region
    {
        public Vector2 centre, up;
        public float size;
        public bool dark;       // analyse with the contrast curve (only after a normal look failed)
        public int age, misses;
    }

    sealed class Flat
    {
        public readonly Vector2[] pixels = new Vector2[Joints];
        public readonly float[] depth = new float[Joints];        // relative, in image pixels
        public readonly Vector3[] shape = new Vector3[Joints];     // metres, relative to the hand
        public float presence, rightScore;
    }

    const int CameraWidth = 640, CameraHeight = 480, DetectorSize = 192, LandmarkSize = 224;

    /// <summary>
    /// How sure the networks must be: to start following a new hand, and to keep following it. Keeping
    /// is deliberately lenient: at 0.5 hands in hard poses (fists, edge-on) were dropped although the
    /// landmarks were usable. Whether a gesture may act on them is decided separately.
    /// </summary>
    public float minScore = 0.5f, minPresence = 0.3f;
    /// <summary>
    /// Second chance for hands the networks cannot make out (overexposed, odd poses): pictures brighter
    /// than this on average are darkened toward it with a contrast curve. Only used after a normal look
    /// failed, because it makes the finger shapes of well-seen hands less accurate. 0 turns it off.
    /// </summary>
    public float brightnessTarget = 0.3f;
    /// <summary>
    /// Every other search looks only at the part of the picture where hands usually are, at nearly
    /// twice the size: in the whole picture a hand is only about 25 pixels wide to the detector.
    /// </summary>
    public bool zoomSearch = true;
    /// <summary>When one camera has a hand and the other does not, tell the other where to look.</summary>
    public bool crossSeed = true;
    /// <summary>Lowest brightness gain; below 1 also tames overexposed pictures.</summary>
    public float minGain = 1f;

    readonly Worker detector, landmarks;
    readonly ModelAsset detectorSource, landmarkSource;
    readonly Vector2[] anchors;
    readonly float[] detectorInput = new float[DetectorSize * DetectorSize * 3];
    readonly float[] landmarkInput = new float[LandmarkSize * LandmarkSize * 3];
    readonly List<Region>[] tracked = { new List<Region>(), new List<Region>() };
    int frameNumber;
    bool disposed;

    /// <summary>For tests: run everything at once on the calling thread.</summary>
    public bool synchronous;

    public static OdysseyHandTracker TryCreate()
    {
        var detectorAsset = Resources.Load<ModelAsset>("OdysseyHands/hand_detector");
        var landmarkAsset = Resources.Load<ModelAsset>("OdysseyHands/hand_landmarks_detector");
        var anchorAsset = Resources.Load<TextAsset>("OdysseyHands/anchors");
        if (detectorAsset == null || landmarkAsset == null || anchorAsset == null) return null;
        return new OdysseyHandTracker(detectorAsset, landmarkAsset, anchorAsset.text);
    }

    OdysseyHandTracker(ModelAsset detectorAsset, ModelAsset landmarkAsset, string anchorCsv)
    {
        detectorSource = detectorAsset;
        landmarkSource = landmarkAsset;
        var backend = SystemInfo.supportsComputeShaders ? BackendType.GPUCompute : BackendType.CPU;
        detector = new Worker(ModelLoader.Load(detectorAsset), backend);
        landmarks = new Worker(ModelLoader.Load(landmarkAsset), backend);

        var list = new List<Vector2>();
        foreach (var line in anchorCsv.Split('\n'))
        {
            var parts = line.Trim().Split(',');
            if (parts.Length < 2) continue;
            list.Add(new Vector2(float.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture),
                float.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture)));
        }
        anchors = list.ToArray();
    }

    public void Dispose()
    {
        disposed = true;
        DisposeFast();
        detector.Dispose();
        landmarks.Dispose();
    }

    /// <param name="pixels">Both camera images side by side, 8 bit grey, row 0 at the top.</param>
    public async Awaitable<List<Hand>> Analyze(byte[] pixels, OdysseyCameraModel model)
    {
        frameNumber++;
        var found = new List<Flat>[] { new List<Flat>(), new List<Flat>() };

        for (var cam = 0; cam < 2; cam++)
        {
            // Look for new hands now and then; known hands are followed from their last position.
            var search = synchronous || (tracked[cam].Count < 2 && (frameNumber + cam * 2) % 4 == 0);
            if (search)
            {
                var fresh = await Detect(pixels, cam);
                if (disposed) return null;
                foreach (var region in fresh)
                    if (tracked[cam].Count < 2 && !tracked[cam].Exists(r => (r.centre - region.centre).magnitude < 0.4f * r.size))
                        tracked[cam].Add(region);
            }

            var next = new List<Region>();
            foreach (var region in tracked[cam])
            {
                var hand = await Landmarks(pixels, cam, region);
                if (disposed) return null;
                if (hand.presence < minPresence) continue;
                var follow = RegionFrom(hand);
                // Two regions that converged onto one hand count once.
                if (next.Exists(r => (r.centre - follow.centre).magnitude < 0.4f * r.size)) continue;
                next.Add(follow);
                found[cam].Add(hand);
            }
            tracked[cam].Clear();
            tracked[cam].AddRange(next);
        }

        return Reconstruct(found, model);
    }

    async Awaitable<float[]> Read(Worker worker, string output)
    {
        var tensor = (Tensor<float>)worker.PeekOutput(output);
        using (var copy = synchronous ? tensor.ReadbackAndClone() : await tensor.ReadbackAndCloneAsync())
            return copy.DownloadToArray();
    }

    // The exponent that brings an average brightness down to the target.
    static float Curve(float mean, float target) =>
        target <= 0f || mean <= target ? 1f : Mathf.Min(Mathf.Log(target) / Mathf.Log(Mathf.Min(mean, 0.95f)), 2.2f);

    // Fills a network input from a (rotated) square of one camera image, with automatic gain.
    void Sample(byte[] pixels, int cam, Region region, int size, float[] target)
    {
        var right = new Vector2(-region.up.y, region.up.x);
        var step = region.size / size;
        var offset = cam * CameraWidth;
        double sum = 0;
        var inside = 0;
        for (var v = 0; v < size; v++)
        {
            var ry = (v + 0.5f - size * 0.5f) * step;
            for (var u = 0; u < size; u++)
            {
                var rx = (u + 0.5f - size * 0.5f) * step;
                var x = region.centre.x + right.x * rx - region.up.x * ry;
                var y = region.centre.y + right.y * rx - region.up.y * ry;
                var value = 0f;
                if (x >= 0 && y >= 0 && x < CameraWidth - 1 && y < CameraHeight - 1)
                {
                    var x0 = (int)x;
                    var y0 = (int)y;
                    var fx = x - x0;
                    var fy = y - y0;
                    var at = y0 * CameraWidth * 2 + offset + x0;
                    var top = pixels[at] + (pixels[at + 1] - pixels[at]) * fx;
                    var bottom = pixels[at + CameraWidth * 2] + (pixels[at + CameraWidth * 2 + 1] - pixels[at + CameraWidth * 2]) * fx;
                    value = (top + (bottom - top) * fy) / 255f;
                    sum += value;
                    inside++;
                }
                target[(v * size + u) * 3] = value;
            }
        }

        var mean = inside > 0 ? (float)(sum / inside) : 0.4f;
        var gain = Mathf.Clamp(0.4f / Mathf.Max(mean, 0.01f), minGain, 4f);
        for (var i = 0; i < size * size; i++)
        {
            var value = Mathf.Min(target[i * 3] * gain, 1f);
            target[i * 3] = target[i * 3 + 1] = target[i * 3 + 2] = value;
        }
    }

    async Awaitable<List<Region>> Detect(byte[] pixels, int cam)
    {
        var whole = new Region { centre = new Vector2(CameraWidth, CameraHeight) * 0.5f, up = new Vector2(0, -1), size = CameraWidth };
        if (!synchronous) await Awaitable.BackgroundThreadAsync();
        Sample(pixels, cam, whole, DetectorSize, detectorInput);
        if (!synchronous) await Awaitable.MainThreadAsync();

        var result = new List<Region>();
        if (disposed) return result;
        float[] boxes, scores;
        using (var input = new Tensor<float>(new TensorShape(1, DetectorSize, DetectorSize, 3), detectorInput))
        {
            detector.Schedule(input);
            scores = await Read(detector, "Identity_1");
            if (disposed) return result;
            boxes = await Read(detector, "Identity");
        }
        return Decode(boxes, scores, whole);
    }

    // Detector output to the areas of (up to two) hands in one camera image.
    List<Region> Decode(float[] boxes, float[] scores, Region window)
    {
        var result = new List<Region>();
        var scale = window.size / DetectorSize;
        var origin = window.centre - Vector2.one * (window.size * 0.5f);
        for (var n = 0; n < 2; n++)
        {
            var best = -1;
            var bestScore = minScore;
            for (var i = 0; i < anchors.Length; i++)
            {
                var score = 1f / (1f + Mathf.Exp(-Mathf.Clamp(scores[i], -100f, 100f)));
                if (score <= bestScore) continue;
                var c = origin + (anchors[i] * DetectorSize + new Vector2(boxes[i * 18], boxes[i * 18 + 1])) * scale;
                if (result.Exists(r => (r.centre - c).magnitude < 0.5f * r.size)) continue;
                best = i;
                bestScore = score;
            }
            if (best < 0) break;

            var anchor = anchors[best] * DetectorSize;
            var b = best * 18;
            var centre = origin + (anchor + new Vector2(boxes[b], boxes[b + 1])) * scale;
            var size = Mathf.Max(boxes[b + 2], boxes[b + 3]) * scale;
            var wrist = new Vector2(boxes[b + 4], boxes[b + 5]);
            var middle = new Vector2(boxes[b + 8], boxes[b + 9]);
            var up = (middle - wrist).normalized;
            if (up == Vector2.zero) up = new Vector2(0, -1);
            result.Add(new Region { centre = centre + up * (0.5f * size), up = up, size = size * 2.6f });
        }
        return result;
    }

    async Awaitable<Flat> Landmarks(byte[] pixels, int cam, Region region)
    {
        var hand = new Flat();
        if (!synchronous) await Awaitable.BackgroundThreadAsync();
        Sample(pixels, cam, region, LandmarkSize, landmarkInput);
        if (!synchronous) await Awaitable.MainThreadAsync();
        if (disposed) return hand;

        float[] points, presence, handedness, shape;
        using (var input = new Tensor<float>(new TensorShape(1, LandmarkSize, LandmarkSize, 3), landmarkInput))
        {
            landmarks.Schedule(input);
            presence = await Read(landmarks, "Identity_1");
            if (disposed || presence[0] < minPresence) return hand;
            handedness = await Read(landmarks, "Identity_2");
            if (disposed) return hand;
            points = await Read(landmarks, "Identity");
            if (disposed) return hand;
            shape = await Read(landmarks, "Identity_3");
        }

        Fill(hand, region, points, shape, presence[0], handedness[0]);
        return hand;
    }

    static void Fill(Flat hand, Region region, float[] points, float[] shape, float presence, float handedness)
    {
        // The network works on an upright crop: turn its x/y back to the camera picture's axes.
        for (var i = 0; i < Joints; i++)
        {
            float x = shape[i * 3], y = shape[i * 3 + 1];
            hand.shape[i] = new Vector3(-region.up.y * x - region.up.x * y, region.up.x * x - region.up.y * y, shape[i * 3 + 2]);
        }
        hand.presence = presence;
        // Close to 1 for right hands (checked with rendered hands through these camera models).
        hand.rightScore = handedness;
        var right = new Vector2(-region.up.y, region.up.x);
        var step = region.size / LandmarkSize;
        for (var i = 0; i < Joints; i++)
        {
            var r = new Vector2(points[i * 3] - LandmarkSize * 0.5f, points[i * 3 + 1] - LandmarkSize * 0.5f) * step;
            hand.pixels[i] = region.centre + right * r.x - region.up * r.y;
            hand.depth[i] = points[i * 3 + 2] * step;
        }
    }

    // The area to search in the next frame, from this frame's joints.
    static Region RegionFrom(Flat hand)
    {
        var up = (hand.pixels[9] - hand.pixels[0]).normalized;
        if (up == Vector2.zero) up = new Vector2(0, -1);
        var right = new Vector2(-up.y, up.x);
        var min = new Vector2(float.MaxValue, float.MaxValue);
        var max = -min;
        foreach (var i in new[] { 0, 1, 2, 3, 5, 6, 9, 10, 13, 14, 17, 18 })
        {
            var local = new Vector2(Vector2.Dot(hand.pixels[i], right), Vector2.Dot(hand.pixels[i], up));
            min = Vector2.Min(min, local);
            max = Vector2.Max(max, local);
        }
        var middle = (min + max) * 0.5f;
        var extent = max - min;
        return new Region
        {
            centre = right * middle.x + up * (middle.y + 0.1f * extent.y),
            up = up,
            size = Mathf.Clamp(2f * Mathf.Max(extent.x, extent.y), 60f, 700f)
        };
    }

    // How much to trust one camera's view: sure of the hand, and the hand well inside the picture.
    static void AddShape(Hand hand, Flat view, int cam, OdysseyCameraModel model)
    {
        var inside = 0;
        foreach (var p in view.pixels)
            if (p.x > 4 && p.y > 4 && p.x < CameraWidth - 5 && p.y < CameraHeight - 5) inside++;
        var centre = (view.pixels[0] + view.pixels[5] + view.pixels[17]) / 3f;
        var off = (centre - new Vector2(CameraWidth, CameraHeight) * 0.5f).magnitude / (CameraWidth * 0.5f);
        var share = inside / (float)Joints;
        // Picture axes (x right, y down, z away) to head space, tilted onto the line of sight to the hand.
        // The depth of this shape is the network's guess from one picture and must not be used for
        // directions: against known poses it aimed forward pointing 17-33 degrees too high. Distances
        // between joints (gestures) are far less affected.
        var toHead = model.headToCamera[cam].inverse;
        var sight = model.headToCamera[cam].MultiplyVector(model.Unproject(view.pixels[9], cam).direction).normalized;
        var tilt = Quaternion.FromToRotation(Vector3.back, sight);
        var shape = new Vector3[Joints];
        for (var i = 0; i < Joints; i++)
            shape[i] = toHead.MultiplyVector(tilt * new Vector3(view.shape[i].x, -view.shape[i].y, -view.shape[i].z));
        hand.shapes.Add(shape);
        hand.shapeWeights.Add(view.presence * share * share * share * Mathf.Clamp(1.2f - off, 0.15f, 1f));
    }

    // Closest points of two rays: returns the midpoint and how far apart they pass.
    static Vector3 Triangulate(Ray a, Ray b, out float gap)
    {
        var w = a.origin - b.origin;
        var d = Vector3.Dot(a.direction, b.direction);
        var denominator = Mathf.Max(1f - d * d, 1e-5f);
        var da = Vector3.Dot(a.direction, w);
        var db = Vector3.Dot(b.direction, w);
        var s = (d * db - da) / denominator;
        var t = (db - d * da) / denominator;
        var pa = a.GetPoint(Mathf.Max(s, 0.02f));
        var pb = b.GetPoint(Mathf.Max(t, 0.02f));
        gap = Vector3.Distance(pa, pb);
        return (pa + pb) * 0.5f;
    }

    // Distance of a hand from how large its palm appears. Foreshortening only makes a length look
    // shorter, so the smallest estimate is the best one.
    static float PalmDistance(Ray[] rays)
    {
        var distance = float.MaxValue;
        foreach (var (from, to, metres) in new[] { (0, 9, 0.092f), (0, 5, 0.09f), (5, 17, 0.065f) })
        {
            var angle = Vector3.Angle(rays[from].direction, rays[to].direction) * Mathf.Deg2Rad;
            if (angle > 0.01f) distance = Mathf.Min(distance, metres / angle);
        }
        return Mathf.Clamp(distance, 0.12f, 1.2f);
    }

    static List<Hand> Reconstruct(List<Flat>[] found, OdysseyCameraModel model)
    {
        var hands = new List<Hand>();
        var used = new HashSet<Flat>();
        var palm = new[] { 0, 5, 9, 17 };

        // Pair up views of the same hand: their rays must (nearly) cross at arm's length.
        while (true)
        {
            Flat left = null, right = null;
            var bestGap = 0.04f;
            foreach (var a in found[0])
            {
                foreach (var b in found[1])
                {
                    if (used.Contains(a) || used.Contains(b)) continue;
                    float total = 0, reach = 0;
                    foreach (var i in palm)
                    {
                        var point = Triangulate(model.Unproject(a.pixels[i], 0), model.Unproject(b.pixels[i], 1), out var gap);
                        total += gap;
                        reach += point.magnitude;
                    }
                    total /= palm.Length;
                    reach /= palm.Length;
                    if (total < bestGap && reach > 0.1f && reach < 1.3f)
                    {
                        bestGap = total;
                        left = a;
                        right = b;
                    }
                }
            }
            if (left == null) break;
            used.Add(left);
            used.Add(right);

            var hand = new Hand
            {
                stereo = true,
                confidence = Mathf.Min(left.presence, right.presence),
                presence = Mathf.Max(left.presence, right.presence),
                rightScore = (left.rightScore + right.rightScore) * 0.5f
            };
            float palmDistance = 0;
            foreach (var i in palm)
                palmDistance += Triangulate(model.Unproject(left.pixels[i], 0), model.Unproject(right.pixels[i], 1), out _).magnitude;
            palmDistance /= palm.Length;

            for (var i = 0; i < Joints; i++)
            {
                var a = model.Unproject(left.pixels[i], 0);
                var b = model.Unproject(right.pixels[i], 1);
                var point = Triangulate(a, b, out var gap);
                // A joint hidden from one camera triangulates badly: keep it at the palm's distance.
                if (gap > 0.035f || Mathf.Abs(point.magnitude - palmDistance) > 0.13f)
                    point = a.GetPoint(Mathf.Max(palmDistance - (a.origin.magnitude * 0.3f), 0.05f));
                else if (gap < 0.018f) hand.measured |= 1 << i;
                hand.joints[i] = point;
            }
            AddShape(hand, left, 0, model);
            AddShape(hand, right, 1, model);
            hands.Add(hand);
        }

        // Hands seen by one camera only: distance from the apparent size of the palm.
        for (var cam = 0; cam < 2; cam++)
        {
            foreach (var flat in found[cam])
            {
                if (used.Contains(flat)) continue;
                var rays = new Ray[Joints];
                for (var i = 0; i < Joints; i++) rays[i] = model.Unproject(flat.pixels[i], cam);

                var distance = PalmDistance(rays);

                var hand = new Hand { confidence = flat.presence * 0.7f, presence = flat.presence, rightScore = flat.rightScore };
                var focal = model.intrinsics[cam].x;
                for (var i = 0; i < Joints; i++)
                    hand.joints[i] = rays[i].GetPoint(distance + flat.depth[i] * distance / focal);

                AddShape(hand, flat, cam, model);
                var same = hands.Find(h => Vector3.Distance(h.joints[9], hand.joints[9]) < 0.14f);
                if (same == null) hands.Add(hand);
            }
        }

        if (hands.Count > 2) hands.RemoveRange(2, hands.Count - 2);
        return hands;
    }
}
