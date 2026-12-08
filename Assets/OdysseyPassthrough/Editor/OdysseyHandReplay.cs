using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

/// <summary>
/// Runs the hand tracker over the hand part of a Diagnostics recording, outside Play mode, and writes
/// what it finds to hands_replay.csv (one line per hand per frame, joints in head space), so that
/// gesture rules can be judged against real hands. Also writes contact sheets of the camera frames.
/// </summary>
public static class OdysseyHandReplay
{
    const int Record = 8 + 8 + 4 + 48 + 614400;

    /// <summary>Camera frame index and recorder step for every frame of the recording.</summary>
    public static List<(int frame, int step, long exposure)> Frames(string folder)
    {
        var lines = File.ReadAllLines(Path.Combine(folder, "unity.csv"));
        var header = lines[0].Split(',').ToList();
        var times = new List<long>();
        var steps = new List<int>();
        foreach (var line in lines.Skip(1))
        {
            var cells = line.Split(',');
            times.Add(long.Parse(cells[header.IndexOf("qpc")]));
            steps.Add(int.Parse(cells[header.IndexOf("step")]));
        }
        var result = new List<(int, int, long)>();
        using var reader = new BinaryReader(File.OpenRead(Path.Combine(folder, "frames.bin")));
        var count = (int)(reader.BaseStream.Length / Record);
        for (var i = 0; i < count; i++)
        {
            reader.BaseStream.Position = (long)i * Record;
            var exposure = reader.ReadInt64();
            var arrival = reader.ReadInt64();
            var at = times.BinarySearch(arrival);
            if (at < 0) at = ~at;
            result.Add((i, steps[Mathf.Min(at, steps.Count - 1)], exposure));
        }
        return result;
    }

    public static void Load(FileStream file, int index, byte[] pixels)
    {
        file.Position = (long)index * Record + 68;
        for (var done = 0; done < pixels.Length;) done += file.Read(pixels, done, pixels.Length - done);
    }

    /// <summary>Camera model of the recording: factory values, optionally refined by a calibration file.</summary>
    public static OdysseyCameraModel Model(string folder, string refine)
    {
        var c = CultureInfo.InvariantCulture;
        var meta = File.ReadAllText(Path.Combine(folder, "meta.txt")).Split(new[] { ' ', '\n', '\r' }, System.StringSplitOptions.RemoveEmptyEntries)
            .Skip(3).Select(s => float.Parse(s, c)).ToArray();
        var model = new OdysseyCameraModel();
        for (var cam = 0; cam < 2; cam++)
        {
            var at = cam * 20;
            model.intrinsics[cam] = new Vector4(meta[at], meta[at + 1], meta[at + 2], meta[at + 3]);
            model.distortion[cam] = new Vector4(meta[at + 4], meta[at + 5], meta[at + 6], meta[at + 7]);
            var m = Matrix4x4.identity;
            for (var r = 0; r < 3; r++)
                for (var k = 0; k < 4; k++) m[r, k] = meta[at + 8 + r * 4 + k];
            model.headToCamera[cam] = m.inverse * Matrix4x4.Scale(new Vector3(1, 1, -1));
        }
        if (refine != null && !model.Refine(File.ReadAllLines(refine))) throw new System.Exception("calibration does not match");
        return model;
    }

    public static string Run(string folder, int fromStep = 4, System.Action<OdysseyHandTracker> configure = null, string output = "hands_replay.csv")
    {
        var model = Model(folder, Path.Combine(Application.streamingAssetsPath, "OdysseyPassthrough", "calibration.txt"));
        var frames = Frames(folder).Where(f => f.step >= fromStep).ToList();
        var tracker = OdysseyHandTracker.TryCreate();
        configure?.Invoke(tracker);
        var csv = new StringBuilder("frame,step,hand,count,stereo,confidence,right,presence");
        for (var i = 0; i < OdysseyHandTracker.Joints; i++) csv.Append($",x{i},y{i},z{i}");
        for (var v = 0; v < 2; v++)
        {
            csv.Append($",w{v}");
            for (var i = 0; i < OdysseyHandTracker.Joints; i++) csv.Append($",s{v}x{i},s{v}y{i},s{v}z{i}");
        }
        csv.Append('\n');
        var c = CultureInfo.InvariantCulture;
        var pixels = new byte[614400];
        var native = new Unity.Collections.NativeArray<byte>(pixels.Length, Unity.Collections.Allocator.Persistent);
        var failures = 0;
        try
        {
            using var file = File.OpenRead(Path.Combine(folder, "frames.bin"));
            foreach (var (index, step, _) in frames)
            {
                Load(file, index, pixels);
                native.CopyFrom(pixels);
                tracker.Begin(native);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                List<OdysseyHandTracker.Hand> found;
                while (!tracker.TryFinish(model, out found))
                {
                    if (watch.ElapsedMilliseconds > 2000) break;
                    System.Threading.Thread.Sleep(1);
                }
                if (found == null) { failures++; continue; }
                if (found.Count == 0) csv.Append($"{index},{step},-1,0\n");
                for (var h = 0; h < found.Count; h++)
                {
                    var hand = found[h];
                    csv.Append(string.Format(c, "{0},{1},{2},{3},{4},{5:F3},{6:F3},{7:F3}", index, step, h, found.Count, hand.stereo ? 1 : 0, hand.confidence, hand.rightScore, hand.presence));
                    foreach (var j in hand.joints) csv.Append(string.Format(c, ",{0:F4},{1:F4},{2:F4}", j.x, j.y, j.z));
                    for (var v = 0; v < hand.shapes.Count && v < 2; v++)
                    {
                        csv.Append(string.Format(c, ",{0:F3}", hand.shapeWeights[v]));
                        foreach (var j in hand.shapes[v]) csv.Append(string.Format(c, ",{0:F4},{1:F4},{2:F4}", j.x, j.y, j.z));
                    }
                    csv.Append($",m,{hand.measured}\n");
                }
            }
        }
        finally
        {
            tracker.Dispose();
            native.Dispose();
        }
        File.WriteAllText(Path.Combine(folder, output), csv.ToString());
        return $"{frames.Count} frames analysed, {failures} failed";
    }

    /// <summary>Left camera images of the given frames, tiled, with the replayed joints drawn on them.</summary>
    public static void Sheet(string folder, IList<int> indices, string target, int columns = 5, bool joints = true)
    {
        var model = Model(folder, Path.Combine(Application.streamingAssetsPath, "OdysseyPassthrough", "calibration.txt"));
        var rows = (indices.Count + columns - 1) / columns;
        var sheet = new Texture2D(columns * 320, rows * 240, TextureFormat.RGB24, false);
        var colours = new Color32[sheet.width * sheet.height];
        var replay = Path.Combine(folder, "hands_replay.csv");
        var lines = joints && File.Exists(replay) ? File.ReadAllLines(replay).Skip(1).Select(l => l.Split(',')).Where(l => l.Length > 8).ToList() : new List<string[]>();
        var pixels = new byte[614400];
        using var file = File.OpenRead(Path.Combine(folder, "frames.bin"));
        for (var n = 0; n < indices.Count; n++)
        {
            Load(file, indices[n], pixels);
            var left = n % columns * 320;
            var top = n / columns * 240;
            for (var y = 0; y < 240; y++)
                for (var x = 0; x < 320; x++)
                {
                    var g = (byte)Mathf.Min(255, pixels[y * 2 * 1280 + x * 2] * 13 / 10);
                    colours[(sheet.height - 1 - top - y) * sheet.width + left + x] = new Color32(g, g, g, 255);
                }
            foreach (var line in lines.Where(l => int.Parse(l[0]) == indices[n]))
                for (var i = 0; i < OdysseyHandTracker.Joints; i++)
                {
                    var p = new Vector3(float.Parse(line[8 + i * 3], CultureInfo.InvariantCulture),
                        float.Parse(line[9 + i * 3], CultureInfo.InvariantCulture), float.Parse(line[10 + i * 3], CultureInfo.InvariantCulture));
                    if (!model.Project(p, 0, out var at)) continue;
                    var colour = i == 4 ? new Color32(255, 60, 60, 255) : i == 8 ? new Color32(60, 255, 60, 255)
                        : line[2] == "0" ? new Color32(60, 180, 255, 255) : new Color32(255, 220, 40, 255);
                    for (var dy = -1; dy <= 1; dy++)
                        for (var dx = -1; dx <= 1; dx++)
                        {
                            int x = (int)(at.x / 2) + dx, y = (int)(at.y / 2) + dy;
                            if (x >= 0 && y >= 0 && x < 320 && y < 240) colours[(sheet.height - 1 - top - y) * sheet.width + left + x] = colour;
                        }
                }
            // a thin frame around each tile
            for (var x = 0; x < 320; x++) colours[(sheet.height - 1 - top) * sheet.width + left + x] = new Color32(255, 0, 255, 255);
            for (var y = 0; y < 240; y++) colours[(sheet.height - 1 - top - y) * sheet.width + left] = new Color32(255, 0, 255, 255);
        }
        sheet.SetPixels32(colours);
        sheet.Apply();
        File.WriteAllBytes(target, sheet.EncodeToPNG());
        Object.DestroyImmediate(sheet);
    }
}
