using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Synthetic test with known truth: poses the XR Hands sample models, renders them through both headset
/// camera models over a real background from a recording, and runs the real hand tracker on the result.
/// Writes one line per tracked frame (truth joints plus what the tracker returned) so that gesture and
/// ray rules can be judged without the headset. Rendered hands are not real hands: treat the numbers as
/// a lower bound on difficulty.
/// </summary>
public static class OdysseyRenderedHands
{
    const int Size = 1536, Layer = 31;
    const float TanHalf = 2.2f;
    static readonly Vector3 Base = new Vector3(200, 200, 200);
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static readonly string[] Poses = { "pinch", "point", "open", "fist" };
    public static readonly string[] Views = { "down", "tipped", "side", "toward", "away" };
    public static readonly string[] Places = { "mid", "low" };

    static readonly string[] Fingers = { "Index", "Middle", "Ring", "Little" };

    sealed class Rig
    {
        public GameObject root;
        public SkinnedMeshRenderer skin;
        public GameObject baked, arm;
        public Mesh mesh;
        public readonly Transform[] joints = new Transform[21];
        public readonly Dictionary<Transform, Quaternion> rest = new Dictionary<Transform, Quaternion>();

        public Rig(bool right, Material material)
        {
            var side = right ? "Right" : "Left";
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>($"Assets/Samples/XR Hands/1.8.1/HandVisualizer/Models/{side}Hand.fbx");
            root = Object.Instantiate(asset);
            root.hideFlags = HideFlags.HideAndDontSave;
            var all = root.GetComponentsInChildren<Transform>().ToDictionary(t => t.name);
            var p = right ? "R_" : "L_";
            joints[0] = all[p + "Wrist"];
            var names = new[] { "ThumbMetacarpal", "ThumbProximal", "ThumbDistal", "ThumbTip" };
            for (var i = 0; i < 4; i++) joints[1 + i] = all[p + names[i]];
            for (var f = 0; f < 4; f++)
            {
                var bones = new[] { "Proximal", "Intermediate", "Distal", "Tip" };
                for (var i = 0; i < 4; i++) joints[5 + f * 4 + i] = all[p + Fingers[f] + bones[i]];
            }
            foreach (var t in all.Values) rest[t] = t.localRotation;
            skin = root.GetComponentInChildren<SkinnedMeshRenderer>();
            skin.enabled = false;
            mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
            baked = new GameObject("baked", typeof(MeshFilter), typeof(MeshRenderer)) { hideFlags = HideFlags.HideAndDontSave, layer = Layer };
            baked.GetComponent<MeshFilter>().sharedMesh = mesh;
            baked.GetComponent<MeshRenderer>().sharedMaterial = material;
            arm = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            arm.hideFlags = HideFlags.HideAndDontSave;
            arm.layer = Layer;
            Object.DestroyImmediate(arm.GetComponent<Collider>());
            arm.GetComponent<MeshRenderer>().sharedMaterial = material;
        }

        // Bend of the three joints of a finger, degrees from straight.
        void Finger(int f, float a, float b, float c)
        {
            var bends = new[] { a, b, c };
            for (var i = 0; i < 3; i++)
            {
                var joint = joints[5 + f * 4 + i];
                var straight = rest[joint];
                if (i == 0)
                {
                    var forward = straight * Vector3.forward;
                    forward.y = 0;                          // keep the spread, drop the resting bend
                    straight = Quaternion.LookRotation(forward.normalized, Vector3.up);
                }
                else straight = Quaternion.identity;
                joint.localRotation = straight * Quaternion.AngleAxis(bends[i], Vector3.right);
            }
        }

        // Finds thumb angles that bring its tip to a target (random search, repeatable).
        void Thumb(System.Func<Vector3> target)
        {
            var random = new System.Random(7);
            var best = new float[4];
            var bestError = float.MaxValue;
            float R(float range) => (float)(random.NextDouble() * 2 - 1) * range;
            void Apply(float[] v)
            {
                joints[1].localRotation = rest[joints[1]] * Quaternion.Euler(v[0], v[1], 0);
                joints[2].localRotation = rest[joints[2]] * Quaternion.Euler(v[2], 0, 0);
                joints[3].localRotation = rest[joints[3]] * Quaternion.Euler(v[3], 0, 0);
            }
            for (var n = 0; n < 1500; n++)
            {
                var spread = n < 700 ? 1f : 0.25f;
                var v = new[] { best[0] + R(50 * spread), best[1] + R(50 * spread), best[2] + R(50 * spread), best[3] + R(50 * spread) };
                v[0] = Mathf.Clamp(v[0], -50, 60); v[1] = Mathf.Clamp(v[1], -50, 50);
                v[2] = Mathf.Clamp(v[2], -20, 60); v[3] = Mathf.Clamp(v[3], -15, 70);
                Apply(v);
                var error = Vector3.Distance(joints[4].position, target());
                if (error < bestError) { bestError = error; best = v; }
            }
            Apply(best);
        }

        public void Pose(string pose)
        {
            foreach (var pair in rest) pair.Key.localRotation = pair.Value;
            switch (pose)
            {
                case "open":
                    for (var f = 0; f < 4; f++) Finger(f, 5, 5, 3);
                    break;
                case "ready":                    // about to pinch: fingers relaxed, thumb apart
                    Finger(0, 15, 20, 10); Finger(1, 15, 22, 12); Finger(2, 18, 26, 15); Finger(3, 22, 30, 18);
                    break;
                case "pinch":
                    Finger(0, 35, 42, 22); Finger(1, 18, 28, 15); Finger(2, 22, 32, 18); Finger(3, 28, 36, 22);
                    Thumb(() => joints[8].position);
                    break;
                case "point":
                    Finger(0, 4, 4, 2);
                    for (var f = 1; f < 4; f++) Finger(f, 80, 95, 55);
                    Thumb(() => joints[10].position);
                    break;
                case "fist":
                    for (var f = 0; f < 4; f++) Finger(f, 80, 95, 55);
                    Thumb(() => joints[6].position);
                    break;
            }
        }

        public void Place(Quaternion rotation, Vector3 centre)
        {
            root.transform.SetPositionAndRotation(Base + centre, rotation);
            skin.BakeMesh(mesh, true);
            baked.transform.SetPositionAndRotation(skin.transform.position, skin.transform.rotation);
            // Forearm from the wrist toward an elbow low beside the body.
            var wrist = joints[0].position - Base;
            var elbow = new Vector3(wrist.x * 1.5f, wrist.y - 0.14f, wrist.z - 0.22f);
            var along = (elbow - wrist).normalized;
            const float length = 0.24f;
            arm.transform.SetPositionAndRotation(Base + wrist + along * (length * 0.5f - 0.005f), Quaternion.FromToRotation(Vector3.up, along));
            arm.transform.localScale = new Vector3(0.056f, length * 0.5f, 0.048f);
        }

        public Vector3 Joint(int i) => joints[i].position - Base;

        public void Destroy()
        {
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(baked);
            Object.DestroyImmediate(mesh);
            Object.DestroyImmediate(arm);
        }
    }

    static Quaternion Orientation(string view, bool right)
    {
        var side = right ? 1f : -1f;
        var yaw = -10f * side;
        switch (view)
        {
            case "down": return Quaternion.Euler(-8, yaw, 0);
            case "tipped": return Quaternion.Euler(22, yaw, 0);                    // wrist relaxed downward
            case "side": return Quaternion.Euler(-8, yaw, 0) * Quaternion.AngleAxis(-90 * side, Vector3.forward);
            case "toward": return Quaternion.Euler(-65, yaw, 0) * Quaternion.AngleAxis(180, Vector3.forward);
            default: return Quaternion.Euler(-65, yaw, 0);                          // away
        }
    }

    static Vector3 Position(string place, bool right)
    {
        var side = right ? 1f : -1f;
        return place == "mid" ? new Vector3(0.14f * side, -0.24f, 0.40f) : new Vector3(0.17f * side, -0.35f, 0.33f);
    }

    public static string Run(string recording, string output, bool sheets = true, System.Action<OdysseyHandTracker> configure = null)
    {
        var model = OdysseyHandReplay.Model(recording, Path.Combine(Application.streamingAssetsPath, "OdysseyPassthrough", "calibration.txt"));
        var background = new byte[614400];
        using (var file = File.OpenRead(Path.Combine(recording, "frames.bin"))) OdysseyHandReplay.Load(file, 230, background);   // no hands in it

        var material = new Material(Shader.Find("Hidden/OdysseyTestSkin")) { hideFlags = HideFlags.HideAndDontSave };

        var target = new RenderTexture(Size, Size, 24, RenderTextureFormat.ARGB32) { antiAliasing = 4 };
        var read = new Texture2D(Size, Size, TextureFormat.RGBA32, false);
        var cameras = new Camera[2];
        var lookup = new Vector2[2][];
        for (var cam = 0; cam < 2; cam++)
        {
            var toHead = model.headToCamera[cam].inverse;
            var c = new GameObject("test camera") { hideFlags = HideFlags.HideAndDontSave }.AddComponent<Camera>();
            c.enabled = false;
            c.transform.SetPositionAndRotation(Base + toHead.MultiplyPoint3x4(Vector3.zero),
                Quaternion.LookRotation(toHead.MultiplyVector(Vector3.back), toHead.MultiplyVector(Vector3.up)));
            c.fieldOfView = 2f * Mathf.Atan(TanHalf) * Mathf.Rad2Deg;
            c.aspect = 1f;
            c.nearClipPlane = 0.02f;
            c.clearFlags = CameraClearFlags.SolidColor;
            c.backgroundColor = new Color(0, 1, 0, 1);
            c.cullingMask = 1 << Layer;
            c.allowHDR = false;
            c.targetTexture = target;
            cameras[cam] = c;
            lookup[cam] = new Vector2[640 * 480];
            for (var y = 0; y < 480; y++)
                for (var x = 0; x < 640; x++)
                {
                    var d = c.transform.InverseTransformDirection(model.Unproject(new Vector2(x, y), cam).direction);
                    lookup[cam][y * 640 + x] = d.z > 0.05f
                        ? new Vector2(d.x / d.z / TanHalf * 0.5f + 0.5f, d.y / d.z / TanHalf * 0.5f + 0.5f)
                        : new Vector2(-1, -1);
                }
        }

        var noise = new System.Random(3);
        var image = new byte[614400];
        void Render()
        {
            System.Array.Copy(background, image, image.Length);
            for (var cam = 0; cam < 2; cam++)
            {
                cameras[cam].Render();
                RenderTexture.active = target;
                read.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
                RenderTexture.active = null;
                var pixels = read.GetPixels32();
                for (var i = 0; i < 640 * 480; i++)
                {
                    var uv = lookup[cam][i];
                    if (uv.x < 0 || uv.x >= 1 || uv.y < 0 || uv.y >= 1) continue;
                    var s = pixels[(int)(uv.y * Size) * Size + (int)(uv.x * Size)];
                    var key = Mathf.Clamp01((s.g - Mathf.Max(s.r, s.b)) / 255f);
                    if (key > 0.95f) continue;
                    var grey = 20 + s.r * 0.75f + (float)(noise.NextDouble() - 0.5) * 18;
                    var at = i / 640 * 1280 + cam * 640 + i % 640;
                    image[at] = (byte)Mathf.Clamp(Mathf.Lerp(grey, background[at], key), 0, 255);
                }
            }
        }

        var csv = new StringBuilder("case,hand,pose,view,place,frame,phase,found,stereo,presence,rightScore");
        for (var i = 0; i < 21; i++) csv.Append($",tx{i},ty{i},tz{i}");
        for (var i = 0; i < 21; i++) csv.Append($",x{i},y{i},z{i}");
        for (var v = 0; v < 2; v++)
        {
            csv.Append($",w{v}");
            for (var i = 0; i < 21; i++) csv.Append($",s{v}x{i},s{v}y{i},s{v}z{i}");
        }
        csv.Append('\n');

        var native = new Unity.Collections.NativeArray<byte>(614400, Unity.Collections.Allocator.Persistent);
        var sheet = new List<byte[]>();
        var caseNumber = 0;
        var empty = 0;
        try
        {
            foreach (var right in new[] { true, false })
            {
                var rig = new Rig(right, material);
                try
                {
                    foreach (var pose in Poses)
                        foreach (var view in Views)
                            foreach (var place in Places)
                            {
                                var tracker = OdysseyHandTracker.TryCreate();
                                configure?.Invoke(tracker);
                                var frame = 0;
                                // First the hand about to act, then the pose itself.
                                foreach (var (phase, name, frames) in new[] { ("ready", pose == "pinch" ? "ready" : "open", 10), ("act", pose, 8) })
                                {
                                    rig.Pose(name);
                                    rig.Place(Orientation(view, right), Position(place, right));
                                    Render();
                                    if (phase == "act" && sheets) sheet.Add((byte[])image.Clone());
                                    native.CopyFrom(image);
                                    for (var k = 0; k < frames; k++, frame++)
                                    {
                                        tracker.Begin(native);
                                        List<OdysseyHandTracker.Hand> found = null;
                                        for (var wait = 0; !tracker.TryFinish(model, out found) && wait < 2000; wait++) System.Threading.Thread.Sleep(1);
                                        var truth = rig.Joint(9);
                                        var hand = found?.Where(h => Vector3.Distance(h.joints[9], truth) < 0.2f)
                                            .OrderBy(h => Vector3.Distance(h.joints[9], truth)).FirstOrDefault();
                                        csv.Append($"{caseNumber},{(right ? "R" : "L")},{pose},{view},{place},{frame},{phase},{(hand != null ? 1 : 0)}");
                                        csv.Append(string.Format(Inv, ",{0},{1:F3},{2:F3}", hand != null && hand.stereo ? 1 : 0, hand?.presence ?? 0, hand?.rightScore ?? 0));
                                        for (var i = 0; i < 21; i++) { var j = rig.Joint(i); csv.Append(string.Format(Inv, ",{0:F4},{1:F4},{2:F4}", j.x, j.y, j.z)); }
                                        if (hand != null)
                                        {
                                            foreach (var j in hand.joints) csv.Append(string.Format(Inv, ",{0:F4},{1:F4},{2:F4}", j.x, j.y, j.z));
                                            for (var v = 0; v < hand.shapes.Count && v < 2; v++)
                                            {
                                                csv.Append(string.Format(Inv, ",{0:F3}", hand.shapeWeights[v]));
                                                foreach (var j in hand.shapes[v]) csv.Append(string.Format(Inv, ",{0:F4},{1:F4},{2:F4}", j.x, j.y, j.z));
                                            }
                                        }
                                        else empty++;
                                        csv.Append($",m,{hand?.measured ?? 0}\n");
                                    }
                                }
                                tracker.Dispose();
                                caseNumber++;
                            }
                }
                finally { rig.Destroy(); }
            }
        }
        finally
        {
            native.Dispose();
            foreach (var c in cameras) { c.targetTexture = null; Object.DestroyImmediate(c.gameObject); }
            Object.DestroyImmediate(material);
            Object.DestroyImmediate(read);
            target.Release();
            Object.DestroyImmediate(target);
        }
        File.WriteAllText(output, csv.ToString());
        if (sheets) Sheets(sheet, Path.ChangeExtension(output, null));
        return $"{caseNumber} cases, {empty} tracker frames without the hand";
    }

    /// <summary>Feeds the tracked frames of every case to the gesture rules and counts the outcome.</summary>
    public static string Score(string csv)
    {
        var settings = new OdysseyGestureReader.Settings { pinchStart = 0.45f, pinchRelease = 0.65f, pinchHoldMs = 30, releaseHoldMs = 90, straightAbove = 0.86f, curledBelow = 0.7f };
        var cases = File.ReadAllLines(csv).Skip(1).Select(l => l.Split(',')).GroupBy(c => c[0]);
        var results = new List<(string pose, string view, bool right, bool falsePinch, bool found)>();
        foreach (var group in cases)
        {
            var reader = new OdysseyGestureReader();
            var lastSeen = -10f;
            var got = OdysseyHands.Gesture.None;
            var pinched = false;
            var early = false;
            var found = false;
            var pose = "";
            var view = "";
            foreach (var cells in group)
            {
                pose = cells[2];
                view = cells[3];
                var now = int.Parse(cells[5]) / 30f;
                var act = cells[6] == "act";
                if (cells[7] != "1") continue;
                var hand = Parse(cells);
                if (now - lastSeen > 0.4f) reader.Reset();
                lastSeen = now;
                reader.Update(hand, now, settings);
                if (!act && reader.Pinching) early = true;
                if (act)
                {
                    found = true;
                    got = reader.Gesture;
                    pinched |= reader.Pinching;
                }
            }
            var want = pose == "pinch" ? OdysseyHands.Gesture.Pinch : pose == "point" ? OdysseyHands.Gesture.Point
                : pose == "open" ? OdysseyHands.Gesture.Open : OdysseyHands.Gesture.Fist;
            results.Add((pose, view, found && got == want, early || pose != "pinch" && pinched, found));
        }
        var report = new StringBuilder("recognised / found, per case (4 per cell: two hands, two heights)").AppendLine().Append("        ");
        foreach (var v in Views) report.Append($"{v,9}");
        report.AppendLine("    all");
        foreach (var p in Poses)
        {
            report.Append($"{p,-8}");
            foreach (var v in Views)
                report.Append($"{results.Count(r => r.pose == p && r.view == v && r.right),6}/{results.Count(r => r.pose == p && r.view == v && r.found)}");
            report.AppendLine($"    {results.Count(r => r.pose == p && r.right)}/{results.Count(r => r.pose == p && r.found)}");
        }
        report.AppendLine("cases with a pinch that was not made: " + results.Count(r => r.falsePinch));
        return report.ToString();
    }

    /// <summary>
    /// Runs the pointing ray on the tracked frames and compares it with the truth: the index finger for
    /// "point", else the line of the hand (wrist to middle knuckle), which is what a relaxed hand aims.
    /// The old measure (wrist to index tip in the network's imagined depth) is scored beside it.
    /// </summary>
    public static string Rays(string csv, string trace = null)
    {
        var settings = new OdysseyGestureReader.Settings { pinchStart = 0.45f, pinchRelease = 0.65f, pinchHoldMs = 30, releaseHoldMs = 90, straightAbove = 0.86f, curledBelow = 0.7f };
        var aim = new OdysseyHandRay.Settings { aim = OdysseyHandRay.Aim.IndexFinger, smoothing = 0.12f, grace = 0.6f };
        var errors = new Dictionary<(string pose, string view), List<(float error, float up, float old, float oldUp)>>();
        var sources = new Dictionary<(string pose, OdysseyHandRay.Source), int>();
        var traced = new StringBuilder();
        float Elevation(Vector3 v) => Mathf.Asin(Mathf.Clamp(v.normalized.y, -1f, 1f)) * Mathf.Rad2Deg;

        foreach (var group in File.ReadAllLines(csv).Skip(1).Select(l => l.Split(',')).GroupBy(c => c[0]))
        {
            var reader = new OdysseyGestureReader();
            var ray = new OdysseyHandRay();
            var lastSeen = -10f;
            foreach (var cells in group)
            {
                var pose = cells[2];
                var now = int.Parse(cells[5]) / 30f;
                if (cells[7] != "1") continue;
                var hand = Parse(cells);
                if (now - lastSeen > 0.4f) { reader.Reset(); ray.Reset(); }
                lastSeen = now;
                reader.Update(hand, now, settings);
                var knuckle = hand.joints[5];
                var shoulder = new Vector3(cells[1] == "R" ? 0.16f : -0.16f, -0.18f, 0f);
                ray.Update(now, 1f / 30f, new OdysseyHandRay.Input
                {
                    tracked = true,
                    pinching = reader.Pinching,
                    closing = reader.PinchDistance < settings.pinchStart + 0.15f,
                    fist = reader.Gesture == OdysseyHands.Gesture.Fist,
                    pointing = reader.Gesture == OdysseyHands.Gesture.Point,
                    joints = hand.joints,
                    measured = hand.measured,
                    straightness = reader.IndexStraightness,
                    arm = (knuckle - shoulder).normalized,
                    knuckle = knuckle
                }, aim);
                if (group.Key == trace)
                    traced.AppendLine(string.Format(Inv, "{0} {1}: ray el {2:F0} yaw {3:F0} from {4} locked {5} straight {6:F2} pinch {7:F2}/{8} measured tip {9} palm {10}",
                        cells[6], cells[5], Elevation(ray.Direction), Mathf.Atan2(ray.Direction.x, ray.Direction.z) * Mathf.Rad2Deg, ray.From, ray.Locked,
                        reader.IndexStraightness, reader.PinchDistance, reader.Pinching, (hand.measured >> 8) & 1, OdysseyHandRay.PalmMeasured(hand.measured)));
                if (cells[6] != "act" || pose == "fist" || !ray.Available) continue;

                Vector3 Truth(int j) => new Vector3(float.Parse(cells[11 + j * 3], Inv), float.Parse(cells[12 + j * 3], Inv), float.Parse(cells[13 + j * 3], Inv));
                var truth = (pose == "point" ? Truth(8) - Truth(5) : Truth(9) - Truth(0)).normalized;
                var network = Vector3.zero;
                for (var v = 0; v < hand.shapes.Count; v++)
                    network += (hand.shapes[v][8] - hand.shapes[v][0]).normalized * Mathf.Max(hand.shapeWeights[v], 1e-3f);
                var key = (pose, cells[3]);
                if (!errors.TryGetValue(key, out var list)) errors[key] = list = new List<(float, float, float, float)>();
                list.Add((Vector3.Angle(ray.Direction, truth), Elevation(ray.Direction) - Elevation(truth),
                    Vector3.Angle(network, truth), Elevation(network) - Elevation(truth)));
                var from = (pose, ray.From);
                sources[from] = sources.TryGetValue(from, out var n) ? n + 1 : 1;
            }
        }

        float Median(IEnumerable<float> v) { var a = v.OrderBy(x => x).ToArray(); return a.Length == 0 ? float.NaN : a[a.Length / 2]; }
        float P90(IEnumerable<float> v) { var a = v.OrderBy(x => x).ToArray(); return a.Length == 0 ? float.NaN : a[(int)(a.Length * 0.9f)]; }
        var report = new StringBuilder("ray against truth, degrees: error median / p90, bias upward  |  old network measure").AppendLine();
        foreach (var pose in new[] { "point", "pinch", "open" })
        {
            foreach (var view in Views.Concat(new[] { "all" }))
            {
                var list = errors.Where(e => e.Key.pose == pose && (view == "all" || e.Key.view == view)).SelectMany(e => e.Value).ToList();
                if (list.Count == 0) continue;
                report.AppendLine(string.Format(Inv, "{0,-6}{1,-7} {2,5:F1} /{3,5:F1}  up {4,6:F1}  |  {5,5:F1} /{6,5:F1}  up {7,6:F1}   ({8} frames)",
                    pose, view, Median(list.Select(x => x.error)), P90(list.Select(x => x.error)), Median(list.Select(x => x.up)),
                    Median(list.Select(x => x.old)), P90(list.Select(x => x.old)), Median(list.Select(x => x.oldUp)), list.Count));
            }
            report.AppendLine("   sources: " + string.Join(", ", sources.Where(s => s.Key.pose == pose).Select(s => s.Key.Item2 + " " + s.Value)));
        }
        return report.Append(traced).ToString();
    }

    static OdysseyHandTracker.Hand Parse(string[] cells)
    {
        Vector3 At(int i) => new Vector3(float.Parse(cells[i], Inv), float.Parse(cells[i + 1], Inv), float.Parse(cells[i + 2], Inv));
        var hand = new OdysseyHandTracker.Hand { stereo = cells[8] == "1", presence = float.Parse(cells[9], Inv), rightScore = float.Parse(cells[10], Inv) };
        for (var j = 0; j < 21; j++) hand.joints[j] = At(74 + j * 3);
        for (var at = 137; at + 64 <= cells.Length; at += 64)
        {
            var shape = new Vector3[21];
            for (var j = 0; j < 21; j++) shape[j] = At(at + 1 + j * 3);
            hand.shapes.Add(shape);
            hand.shapeWeights.Add(float.Parse(cells[at], Inv));
        }
        if (cells[cells.Length - 2] == "m") hand.measured = int.Parse(cells[cells.Length - 1]);
        return hand;
    }

    // Left camera pictures of the right-hand cases, one sheet per pose: rows are views, columns places.
    static void Sheets(List<byte[]> images, string prefix)
    {
        for (var p = 0; p < Poses.Length; p++)
        {
            var tile = new Texture2D(Places.Length * 320, Views.Length * 240, TextureFormat.RGB24, false);
            var colours = new Color32[tile.width * tile.height];
            for (var v = 0; v < Views.Length; v++)
                for (var q = 0; q < Places.Length; q++)
                {
                    var image = images[p * Views.Length * Places.Length + v * Places.Length + q];
                    for (var y = 0; y < 240; y++)
                        for (var x = 0; x < 320; x++)
                        {
                            var g = image[y * 2 * 1280 + 640 + x * 2];       // right camera: nearer the right hand
                            colours[(tile.height - 1 - v * 240 - y) * tile.width + q * 320 + x] =
                                y < 1 || x < 1 ? new Color32(255, 0, 255, 255) : new Color32(g, g, g, 255);
                        }
                }
            tile.SetPixels32(colours);
            File.WriteAllBytes(prefix + "_" + Poses[p] + ".png", tile.EncodeToPNG());
            Object.DestroyImmediate(tile);
        }
    }
}
