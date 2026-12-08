using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

/// <summary>
/// Offline check of the real-time depth map on a Diagnostics recording: runs the same compute shader
/// on recorded frames and compares it with distances measured by careful stereo matching
/// (stereo_points.csv, written by Analysis~/Analyze.cs). Also reports how much the surface built from
/// that map stretches the picture and how much it flickers.
/// </summary>
public static class OdysseyDepthCheck
{
    const int Record = 8 + 8 + 4 + 48 + 614400;

    public static string Run(string folder)
    {
        var c = CultureInfo.InvariantCulture;
        var meta = File.ReadAllText(Path.Combine(folder, "meta.txt")).Split(new[] { ' ', '\n', '\r' }, System.StringSplitOptions.RemoveEmptyEntries)
            .Skip(3).Select(s => float.Parse(s, c)).ToArray();
        var factory = new OdysseyCameraModel();
        for (var cam = 0; cam < 2; cam++)
        {
            var at = cam * 20;
            factory.intrinsics[cam] = new Vector4(meta[at], meta[at + 1], meta[at + 2], meta[at + 3]);
            factory.distortion[cam] = new Vector4(meta[at + 4], meta[at + 5], meta[at + 6], meta[at + 7]);
            var m = Matrix4x4.identity;
            for (var r = 0; r < 3; r++)
                for (var k = 0; k < 4; k++) m[r, k] = meta[at + 8 + r * 4 + k];
            factory.headToCamera[cam] = m.inverse * Matrix4x4.Scale(new Vector3(1, 1, -1));
        }
        var refined = new OdysseyCameraModel();
        for (var cam = 0; cam < 2; cam++)
        {
            var line = File.ReadAllLines(Path.Combine(folder, "calibration_fit.txt")).First(l => l.StartsWith("camera" + cam));
            var v = line.Split(' ').Skip(1).Select(s => float.Parse(s, c)).ToArray();
            refined.intrinsics[cam] = new Vector4(v[0], v[1], v[2], v[3]);
            refined.distortion[cam] = new Vector4(v[4], v[5], v[6], v[7]);
            var m = Matrix4x4.TRS(new Vector3(v[12], v[13], v[14]), new Quaternion(v[9], v[10], v[11], v[8]), Vector3.one);
            refined.headToCamera[cam] = m.inverse * Matrix4x4.Scale(new Vector3(1, 1, -1));
        }

        var points = File.ReadAllLines(Path.Combine(folder, "stereo_points.csv")).Skip(1).Select(l => l.Split(','))
            .Select(p => new { frame = int.Parse(p[0]), step = int.Parse(p[1]), at = new Vector3(float.Parse(p[2], c), float.Parse(p[3], c), float.Parse(p[4], c)) })
            .GroupBy(p => p.frame).ToDictionary(g => g.Key, g => g.ToList());

        var report = new StringBuilder();
        var frame = new Texture2D(1280, 480, TextureFormat.R8, false, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
        var pixels = new byte[614400];
        using var file = File.OpenRead(Path.Combine(folder, "frames.bin"));
        var frameCount = (int)(file.Length / Record);

        foreach (var (name, model) in new[] { ("factory calibration", factory), ("refined calibration", refined), ("single distance 1.5 m (stable picture)", null) })
        {
            var depth = model != null ? OdysseyDepth.TryCreate() : null;
            var errors = new List<float>();      // |1/d - 1/d measured|, per metre
            var near = new List<float>();        // same, for measured points closer than 0.6 m (hands)
            var stretch = new List<float>();
            var flicker = new List<float>();
            var read = new Texture2D(OdysseyDepth.Width, OdysseyDepth.Height, TextureFormat.RFloat, false, true);
            float[] previous = null;
            var previousFrame = -10;

            foreach (var index in points.Keys.OrderBy(k => k))
            {
                // Run the two frames before it as well, as the temporal smoothing would live.
                for (var i = Mathf.Max(0, index - 2); depth != null && i <= index && i < frameCount; i++)
                {
                    file.Position = (long)i * Record + 68;
                    for (var done = 0; done < pixels.Length;) done += file.Read(pixels, done, pixels.Length - done);
                    frame.LoadRawTextureData(pixels);
                    frame.Apply(false);
                    depth.Process(frame, model, Matrix4x4.identity, 1.5f);
                }
                float[] map;
                if (depth != null)
                {
                    var old = RenderTexture.active;
                    RenderTexture.active = (RenderTexture)depth.Depth;
                    read.ReadPixels(new Rect(0, 0, OdysseyDepth.Width, OdysseyDepth.Height), 0, 0);
                    RenderTexture.active = old;
                    map = read.GetRawTextureData<float>().ToArray();
                }
                else map = Enumerable.Repeat(1f / 1.5f, OdysseyDepth.Width * OdysseyDepth.Height).ToArray();

                var range = OdysseyDepth.AngleRange;
                foreach (var p in points[index])
                {
                    var d = p.at.magnitude;
                    var az = Mathf.Atan2(p.at.x, p.at.z);
                    var el = Mathf.Asin(p.at.y / d);
                    var x = Mathf.InverseLerp(range.x, range.y, az) * (OdysseyDepth.Width - 1);
                    var y = Mathf.InverseLerp(range.z, range.w, el) * (OdysseyDepth.Height - 1);
                    var measured = map[Mathf.RoundToInt(y) * OdysseyDepth.Width + Mathf.RoundToInt(x)];
                    var error = Mathf.Abs(measured - 1f / d);
                    errors.Add(error);
                    if (d < 0.6f) near.Add(error);
                }

                // Stretch: seen from an eye 7 cm from where the picture was taken, how much does the
                // spacing of neighbouring grid points change compared with an unwarped picture?
                var eye = new Vector3(0.062f, 0.018f, -0.078f) * 0.9f;
                for (var y = 24; y < OdysseyDepth.Height - 12; y += 2)
                    for (var x = 24; x < OdysseyDepth.Width - 25; x += 2)
                    {
                        var a = Direction(x, y);
                        var b = Direction(x + 1, y);
                        var pa = a / Mathf.Max(map[y * OdysseyDepth.Width + x], 0.05f);
                        var pb = b / Mathf.Max(map[y * OdysseyDepth.Width + x + 1], 0.05f);
                        var seen = Vector3.Angle(pa - eye, pb - eye);
                        stretch.Add(Mathf.Abs(seen / Vector3.Angle(a, b) - 1f));
                    }

                // Flicker: change of the displayed direction between two nearby moments.
                if (previous != null && index - previousFrame <= 8)
                    for (var i = 0; i < map.Length; i += 37)
                        flicker.Add(Mathf.Abs(map[i] - previous[i]) * eye.magnitude * Mathf.Rad2Deg);
                previous = map;
                previousFrame = index;
            }
            depth?.Dispose();
            Object.DestroyImmediate(read);

            report.AppendLine(name + " (" + errors.Count + " measured points)");
            report.AppendLine(string.Format(c, "  depth error (1/m): median {0:F2}  p75 {1:F2}  p90 {2:F2}   -> shift seen by the eye: median {3:F1} deg, p90 {4:F1} deg",
                Pick(errors, .5f), Pick(errors, .75f), Pick(errors, .9f), Pick(errors, .5f) * 0.09f * Mathf.Rad2Deg, Pick(errors, .9f) * 0.09f * Mathf.Rad2Deg));
            if (near.Count > 20)
                report.AppendLine(string.Format(c, "  closer than 0.6 m ({0} points): median {1:F2}  p90 {2:F2}  -> {3:F1} / {4:F1} deg",
                    near.Count, Pick(near, .5f), Pick(near, .9f), Pick(near, .5f) * 0.09f * Mathf.Rad2Deg, Pick(near, .9f) * 0.09f * Mathf.Rad2Deg));
            report.AppendLine(string.Format(c, "  picture stretched or squeezed by more than 5%: {0:F0}% of the view, by more than 15%: {1:F0}%, p95 {2:F0}%",
                100f * stretch.Count(s => s > 0.05f) / stretch.Count, 100f * stretch.Count(s => s > 0.15f) / stretch.Count, 100f * Pick(stretch, .95f)));
            report.AppendLine(string.Format(c, "  shape change between nearby frames: median {0:F2} deg, p95 {1:F2} deg", Pick(flicker, .5f), Pick(flicker, .95f)));
        }
        Object.DestroyImmediate(frame);
        return report.ToString();
    }

    static float Pick(List<float> values, float p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToList();
        return sorted[Mathf.Min(sorted.Count - 1, (int)(p * sorted.Count))];
    }

    static Vector3 Direction(int x, int y)
    {
        var r = OdysseyDepth.AngleRange;
        var az = Mathf.Lerp(r.x, r.y, (x + 0.5f) / OdysseyDepth.Width);
        var el = Mathf.Lerp(r.z, r.w, (y + 0.5f) / OdysseyDepth.Height);
        return new Vector3(Mathf.Sin(az) * Mathf.Cos(el), Mathf.Sin(el), Mathf.Cos(az) * Mathf.Cos(el));
    }
}
