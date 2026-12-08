using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

/// <summary>
/// Offline checks of the depth map. History: synthetic, does temporal smoothing lag when the head moves?
/// Recorded: how much of a virtual object behind a tracked hand gets hidden on the hand, and how much
/// in the margin just around it, on frames of a Diagnostics recording (needs hands_replay.csv).
/// </summary>
public static class OdysseyOcclusionTest
{
    const int W = OdysseyDepth.Width, H = OdysseyDepth.Height;
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    static Vector3 Direction(float u, float v)
    {
        var r = OdysseyDepth.AngleRange;
        float az = Mathf.Lerp(r.x, r.y, u), el = Mathf.Lerp(r.z, r.w, v);
        return new Vector3(Mathf.Sin(az) * Mathf.Cos(el), Mathf.Sin(el), Mathf.Cos(az) * Mathf.Cos(el));
    }

    static float[] Read(Texture source)
    {
        var read = new Texture2D(source.width, source.height, TextureFormat.RFloat, false, true);
        var old = RenderTexture.active;
        RenderTexture.active = (RenderTexture)source;
        read.ReadPixels(new Rect(0, 0, source.width, source.height), 0, 0);
        RenderTexture.active = old;
        var values = read.GetRawTextureData<float>().ToArray();
        Object.DestroyImmediate(read);
        return values;
    }

    /// <summary>The head walks toward a flat wall 1.5 m away at 0.5 m/s. Error of the smoothed depth.</summary>
    public static string History()
    {
        var compute = Resources.Load<ComputeShader>("OdysseyDepth");
        var kernel = compute.FindKernel("Resolve");
        var report = new StringBuilder();
        foreach (var corrected in new[] { false, true })
        {
            RenderTexture Make(RenderTextureFormat f)
            {
                var t = new RenderTexture(W, H, 0, f, RenderTextureReadWrite.Linear) { enableRandomWrite = true, wrapMode = TextureWrapMode.Clamp };
                t.Create();
                return t;
            }
            var output = Make(RenderTextureFormat.RFloat);
            var history = Make(RenderTextureFormat.RFloat);
            var match = new Texture2D(W, H, TextureFormat.RGFloat, false, true);
            var z = 1.5f;
            const float step = 0.5f / 30f;
            for (var frame = 0; frame < 30; frame++)
            {
                z -= step;
                var data = new Vector2[W * H];
                for (var y = 0; y < H; y++)
                    for (var x = 0; x < W; x++)
                        data[y * W + x] = new Vector2(Mathf.Max(Direction((x + .5f) / W, (y + .5f) / H).z, 0.1f) / z, 1f);
                match.SetPixelData(data, 0);
                match.Apply(false);
                (output, history) = (history, output);
                compute.SetVector("_GridSize", OdysseyDepth.GridSize);
                compute.SetVector("_AngleRange", OdysseyDepth.AngleRange);
                compute.SetTexture(kernel, "_Match", match);
                compute.SetTexture(kernel, "_History", history);
                compute.SetTexture(kernel, "_DepthOut", output);
                var moved = Matrix4x4.Translate(new Vector3(0, 0, step));          // now -> before
                compute.SetMatrix("_CurrentToPrevious", frame > 0 ? moved : Matrix4x4.identity);
                compute.SetMatrix("_PreviousToCurrent", frame > 0 && corrected ? moved.inverse : Matrix4x4.identity);
                compute.SetFloat("_HistoryWeight", frame > 0 ? 0.6f : 0f);
                compute.SetFloat("_FallbackInvDepth", 1f / 1.5f);
                compute.Dispatch(kernel, (W + 7) / 8, (H + 7) / 8, 1);
            }
            var values = Read(output);
            var errors = new List<float>();
            for (var y = H / 3; y < H * 2 / 3; y++)
                for (var x = W / 3; x < W * 2 / 3; x++)
                {
                    var dz = Direction((x + .5f) / W, (y + .5f) / H).z;
                    errors.Add((1f / values[y * W + x] - z / dz) * 1000f);
                }
            report.AppendLine(string.Format(Inv, "{0}: wall at {1:F2} m, smoothed depth is off by {2:F1} mm (mean)",
                corrected ? "history converted to current head" : "history used as is (previous code)", z, errors.Average()));
            Object.DestroyImmediate(match);
            output.Release();
            history.Release();
        }
        return report.ToString();
    }

    /// <summary>
    /// Left camera pictures with, in red, what would hide a virtual object. Columns: earlier method and
    /// current method for an object 15 cm behind the hand, then the same two for one 1.2 m away (a menu),
    /// where any halo around the hand shows.
    /// </summary>
    public static void Picture(string folder, int[] indices, string target, float forearm = 0.5f, float room = 1f)
    {
        var model = OdysseyHandReplay.Model(folder, Path.Combine(Application.streamingAssetsPath, "OdysseyPassthrough", "calibration.txt"));
        var lines = File.ReadAllLines(Path.Combine(folder, "hands_replay.csv")).Skip(1).Select(l => l.Split(',')).Where(l => l.Length > 70).ToList();
        var frame = new Texture2D(1280, 480, TextureFormat.R8, false, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
        var pixels = new byte[614400];
        var depth = OdysseyDepth.TryCreate();
        using var file = File.OpenRead(Path.Combine(folder, "frames.bin"));
        var sheet = new Texture2D(1280, indices.Length * 240, TextureFormat.RGB24, false);
        var colours = new Color32[sheet.width * sheet.height];
        var joints = new Vector4[42];
        var range = OdysseyDepth.AngleRange;

        for (var n = 0; n < indices.Length; n++)
        {
            for (var i = Mathf.Max(0, indices[n] - 2); i <= indices[n]; i++)
            {
                OdysseyHandReplay.Load(file, i, pixels);
                frame.LoadRawTextureData(pixels);
                frame.Apply(false);
                depth.Process(frame, model, Matrix4x4.identity, 1.5f);
            }
            var count = 0;
            var distance = 0.5f;
            foreach (var line in lines.Where(l => int.Parse(l[0]) == indices[n]).Take(2))
            {
                for (var i = 0; i < 21; i++)
                    joints[count * 21 + i] = new Vector3(float.Parse(line[8 + i * 3], Inv), float.Parse(line[9 + i * 3], Inv), float.Parse(line[10 + i * 3], Inv));
                distance = ((Vector3)joints[count * 21 + 9]).magnitude;
                count++;
            }
            depth.Occlude(0.5f, joints, count, classic: true);
            var earlier = Read(depth.Occlusion);
            depth.Occlude(0.5f, joints, count, 1f, forearm, room);
            var current = Read(depth.Occlusion);

            for (var panel = 0; panel < 4; panel++)
            {
                var map = panel % 2 == 0 ? earlier : current;
                var virtualAt = panel < 2 ? distance + 0.15f : 1.2f;
                int w = W * 2, h = H * 2;
                for (var y = 0; y < 240; y++)
                    for (var x = 0; x < 320; x++)
                    {
                        var g = Mathf.Min(255, pixels[y * 2 * 1280 + x * 2] * 13 / 10);
                        var ray = model.Unproject(new Vector2(x * 2, y * 2), 0);
                        var t = distance;
                        var hidden = false;
                        for (var k = 0; k < 2; k++)
                        {
                            var dir = ray.GetPoint(t).normalized;
                            var u = Mathf.InverseLerp(range.x, range.y, Mathf.Atan2(dir.x, dir.z));
                            var v = Mathf.InverseLerp(range.z, range.w, Mathf.Asin(dir.y));
                            var inverse = map[Mathf.Min(h - 1, (int)(v * h)) * w + Mathf.Min(w - 1, (int)(u * w))];
                            hidden = inverse >= 0.16f && 1f / inverse + 0.03f < virtualAt;
                            if (inverse >= 0.16f) t = 1f / inverse;
                        }
                        colours[(sheet.height - 1 - n * 240 - y) * sheet.width + panel * 320 + x] = hidden
                            ? new Color32((byte)(g / 2 + 128), (byte)(g / 2), (byte)(g / 2), 255)
                            : new Color32((byte)g, (byte)g, (byte)g, 255);
                    }
            }
            for (var y = 0; y < 240; y++)
                for (var line = 1; line < 4; line++)
                    colours[(sheet.height - 1 - n * 240 - y) * sheet.width + line * 320] = new Color32(255, 255, 0, 255);
            for (var x = 0; x < 1280; x++) colours[(sheet.height - 1 - n * 240) * sheet.width + x] = new Color32(255, 255, 0, 255);
        }
        sheet.SetPixels32(colours);
        sheet.Apply();
        File.WriteAllBytes(target, sheet.EncodeToPNG());
        Object.DestroyImmediate(sheet);
        Object.DestroyImmediate(frame);
        depth.Dispose();
    }

    class Score
    {
        public string name;
        public float trim, bias;
        public bool shaped, classic = true;
        public float forearm = 0.5f, room = 1f;
        public long speck, hidden;
        public bool plain;                       // the map the picture uses (previous behaviour)
        public long onNear, onNearHit, rimNear, rimNearHit, onFar, onFarHit, rimFar, rimFarHit, stable, changed;
        public float[] last;
    }

    static readonly int[][] Bones =
    {
        new[] { 0, 1, 2, 3, 4 }, new[] { 0, 5, 6, 7, 8 }, new[] { 0, 9, 10, 11, 12 },
        new[] { 0, 13, 14, 15, 16 }, new[] { 0, 17, 18, 19, 20 }, new[] { 5, 9, 13, 17 }, new[] { 2, 5 }
    };

    public static string Recorded(string folder, int every = 6)
    {
        var model = OdysseyHandReplay.Model(folder, Path.Combine(Application.streamingAssetsPath, "OdysseyPassthrough", "calibration.txt"));
        var hands = File.ReadAllLines(Path.Combine(folder, "hands_replay.csv")).Skip(1).Select(l => l.Split(','))
            .Where(l => l.Length > 70 && l[4] == "1")
            .GroupBy(l => int.Parse(l[0]))
            .ToDictionary(g => g.Key, g => g.Select(l => Enumerable.Range(0, 21).Select(i => new Vector3(
                float.Parse(l[8 + i * 3], Inv), float.Parse(l[9 + i * 3], Inv), float.Parse(l[10 + i * 3], Inv))).ToArray()).ToList());
        var chosen = hands.Keys.OrderBy(k => k).Where((k, i) => i % every == 0).ToList();

        var scores = new List<Score>
        {
            new Score { name = "previous (picture depth)", plain = true },
            new Score { name = "previous, bias 0.08", plain = true, bias = 0.08f },
        };
        foreach (var (trim, bias, shaped) in new[]
        {
            (0f, 0.03f, false), (0.5f, 0.03f, false), (1f, 0.03f, false),
            (0f, 0.03f, true), (0.5f, 0.03f, true), (1f, 0.03f, true), (0.5f, 0.08f, true)
        })
            scores.Add(new Score { name = $"trim {trim} bias {bias}{(shaped ? " + hand shape" : "")}", trim = trim, bias = bias, shaped = shaped });

        foreach (var (name, forearm, room) in new[] { ("new", 0.5f, 1f), ("new, forearm 0", 0f, 1f), ("new, forearm 1", 1f, 1f), ("new, room 0.5", 0.5f, 0.5f), ("new, room 0", 0.5f, 0f) })
            scores.Add(new Score { name = name + " + hand shape", trim = 0.5f, bias = 0.03f, shaped = true, classic = false, forearm = forearm, room = room });

        var frame = new Texture2D(1280, 480, TextureFormat.R8, false, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
        var pixels = new byte[614400];
        var depth = OdysseyDepth.TryCreate();
        using var file = File.OpenRead(Path.Combine(folder, "frames.bin"));

        void Process(int index)
        {
            OdysseyHandReplay.Load(file, index, pixels);
            frame.LoadRawTextureData(pixels);
            frame.Apply(false);
            depth.Process(frame, model, Matrix4x4.identity, 1.5f);
        }

        const int w = W * 2, h = H * 2;
        var joints42 = new Vector4[42];
        float[] Map(Score s, int index)
        {
            if (s.plain)
            {
                var coarse = Read(depth.Depth);
                var fine = new float[w * h];
                for (var y = 0; y < h; y++)
                    for (var x = 0; x < w; x++) fine[y * w + x] = coarse[y / 2 * W + x / 2];
                return fine;
            }
            var count = 0;
            if (s.shaped && hands.TryGetValue(index, out var seen))
                foreach (var hand in seen.Take(2))
                {
                    for (var i = 0; i < 21; i++) joints42[count * 21 + i] = hand[i];
                    count++;
                }
            depth.Occlude(s.trim, joints42, count, 1f, s.forearm, s.room, s.classic);
            return Read(depth.Occlusion);
        }
        static bool Hides(float inverse, float bias, float virtualAt) => inverse >= 0.16f && 1f / inverse + bias < virtualAt;

        foreach (var index in chosen)
        {
            for (var i = Mathf.Max(0, index - 2); i <= index; i++) Process(i);
            var maps = scores.Select(s => Map(s, index)).ToList();

            // Which cells are on a hand, and which in the 6 cm margin around one?
            var kind = new byte[w * h];
            var at = new float[w * h];
            foreach (var joints in hands[index])
            {
                var distance = joints.Average(j => j.magnitude);
                var axis = joints[9] - joints[0];
                for (var y = 0; y < h; y++)
                    for (var x = 0; x < w; x++)
                    {
                        var dir = Direction((x + .5f) / w, (y + .5f) / h);
                        if (Vector3.Angle(dir, joints[9]) > 25f) continue;
                        var nearest = float.MaxValue;
                        foreach (var chain in Bones)
                            for (var b = 0; b + 1 < chain.Length; b++)
                            {
                                Vector3 a = joints[chain[b]], c = joints[chain[b + 1]];
                                var da = a.normalized;
                                var ac = c.normalized - da;
                                var t = Mathf.Clamp01(Vector3.Dot(dir - da, ac) / Mathf.Max(ac.sqrMagnitude, 1e-9f));
                                nearest = Mathf.Min(nearest, (dir - (da + ac * t)).magnitude);
                            }
                        var metres = nearest * distance;
                        if (metres < 0.011f)
                        {
                            kind[y * w + x] = 2;
                            at[y * w + x] = distance;
                        }
                        else if (metres < 0.07f && kind[y * w + x] == 0 &&
                                 Vector3.Dot(dir * distance - joints[0], axis) > 0)   // not the forearm
                        {
                            kind[y * w + x] = 1;
                            at[y * w + x] = distance;
                        }
                    }
            }
            for (var s = 0; s < scores.Count; s++)
            {
                var score = scores[s];
                for (var i = 0; i < kind.Length; i++)
                {
                    if (kind[i] == 0) continue;
                    var near = Hides(maps[s][i], score.bias, at[i] + 0.15f);
                    var far = Hides(maps[s][i], score.bias, 2f);
                    if (kind[i] == 2)
                    {
                        score.onNear++; score.onFar++;
                        if (near) score.onNearHit++;
                        if (far) score.onFarHit++;
                    }
                    else
                    {
                        score.rimNear++; score.rimFar++;
                        if (near) score.rimNearHit++;
                        if (far) score.rimFarHit++;
                    }
                }
            }
        }

        // Flicker: consecutive frames, cells whose answer for an object at 1 m changes.
        foreach (var start in new[] { chosen[chosen.Count / 5], chosen[chosen.Count / 2], chosen[chosen.Count * 4 / 5] })
        {
            foreach (var s in scores) s.last = null;
            for (var i = Mathf.Max(0, start - 2); i < start + 12; i++)
            {
                Process(i);
                if (i < start) continue;
                foreach (var s in scores)
                {
                    var map = Map(s, i);
                    // Specks: cells that disagree with nearly everything around them (object at 1 m).
                    for (var y = 2; y < h - 2; y += 1)
                        for (var x = 2; x < w - 2; x += 1)
                        {
                            var mine = Hides(map[y * w + x], s.bias, 1f);
                            var other = 0;
                            foreach (var (dx, dy) in new[] { (2, 0), (-2, 0), (0, 2), (0, -2), (2, 2), (-2, 2), (2, -2), (-2, -2) })
                                if (Hides(map[(y + dy) * w + x + dx], s.bias, 1f) != mine) other++;
                            if (mine) s.hidden++;
                            if (other >= 7) s.speck++;
                        }
                    if (s.last != null)
                        for (var k = 0; k < map.Length; k++)
                        {
                            var now = Hides(map[k], s.bias, 1f);
                            var before = Hides(s.last[k], s.bias, 1f);
                            if (now || before) s.stable++;
                            if (now != before) s.changed++;
                        }
                    s.last = map;
                }
            }
        }
        depth.Dispose();
        Object.DestroyImmediate(frame);

        var report = new StringBuilder($"{chosen.Count} frames with a stereo-tracked hand\n");
        report.AppendLine("configuration | object 15 cm behind hand: hidden on hand / in margin | object at 2 m: on hand / margin | flicker | specks (per 1000 hidden cells)");
        foreach (var s in scores)
            report.AppendLine(string.Format(Inv, "{0,-26} | {1,3:F0}% / {2,3:F0}% | {3,3:F0}% / {4,3:F0}% | {5:F0}% | {6:F1}", s.name,
                100f * s.onNearHit / s.onNear, 100f * s.rimNearHit / s.rimNear,
                100f * s.onFarHit / s.onFar, 100f * s.rimFarHit / s.rimFar, 100f * s.changed / Mathf.Max(s.stable, 1), 1000f * s.speck / Mathf.Max(s.hidden, 1)));
        return report.ToString();
    }
}
