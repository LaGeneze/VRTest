// Offline analysis of a Diagnostics recording (see OdysseyRecorder). Answers, from the data:
//  - what the camera timestamps are, and how much older the picture really is;
//  - how well the head pose explains how the picture moves (world-lock error);
//  - how accurate the lens calibration and camera mounting are, and a refit of them.
// Build: csc -platform:x64 -optimize+ Analyze.cs      Run: Analyze.exe <recording folder>
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

struct V3
{
    public double x, y, z;
    public V3(double x, double y, double z) { this.x = x; this.y = y; this.z = z; }
    public static V3 operator +(V3 a, V3 b) { return new V3(a.x + b.x, a.y + b.y, a.z + b.z); }
    public static V3 operator -(V3 a, V3 b) { return new V3(a.x - b.x, a.y - b.y, a.z - b.z); }
    public static V3 operator *(V3 a, double s) { return new V3(a.x * s, a.y * s, a.z * s); }
    public static double Dot(V3 a, V3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
    public static V3 Cross(V3 a, V3 b) { return new V3(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x); }
    public double Length { get { return Math.Sqrt(x * x + y * y + z * z); } }
    public V3 Unit { get { var l = Length; return l > 1e-12 ? this * (1 / l) : this; } }
}

struct Q
{
    public double w, x, y, z;
    public static Q FromMatrix(float[] m)   // 3x4 row major
    {
        double m00 = m[0], m01 = m[1], m02 = m[2], m10 = m[4], m11 = m[5], m12 = m[6], m20 = m[8], m21 = m[9], m22 = m[10];
        var q = new Q();
        double tr = m00 + m11 + m22;
        if (tr > 0) { var s = Math.Sqrt(tr + 1) * 2; q.w = s / 4; q.x = (m21 - m12) / s; q.y = (m02 - m20) / s; q.z = (m10 - m01) / s; }
        else if (m00 > m11 && m00 > m22) { var s = Math.Sqrt(1 + m00 - m11 - m22) * 2; q.w = (m21 - m12) / s; q.x = s / 4; q.y = (m01 + m10) / s; q.z = (m02 + m20) / s; }
        else if (m11 > m22) { var s = Math.Sqrt(1 + m11 - m00 - m22) * 2; q.w = (m02 - m20) / s; q.x = (m01 + m10) / s; q.y = s / 4; q.z = (m12 + m21) / s; }
        else { var s = Math.Sqrt(1 + m22 - m00 - m11) * 2; q.w = (m10 - m01) / s; q.x = (m02 + m20) / s; q.y = (m12 + m21) / s; q.z = s / 4; }
        return q.Unit;
    }
    public Q Unit { get { var n = Math.Sqrt(w * w + x * x + y * y + z * z); return new Q { w = w / n, x = x / n, y = y / n, z = z / n }; } }
    public Q Conj { get { return new Q { w = w, x = -x, y = -y, z = -z }; } }
    public static Q operator *(Q a, Q b)
    {
        return new Q
        {
            w = a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z,
            x = a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
            y = a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
            z = a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w
        };
    }
    public V3 Rotate(V3 v)
    {
        var u = new V3(x, y, z);
        var t = V3.Cross(u, v) * 2;
        return v + t * w + V3.Cross(u, t);
    }
    public static Q Blend(Q a, Q b, double f)
    {
        var d = a.w * b.w + a.x * b.x + a.y * b.y + a.z * b.z;
        var s = d < 0 ? -1.0 : 1.0;
        return new Q { w = a.w + (s * b.w - a.w) * f, x = a.x + (s * b.x - a.x) * f, y = a.y + (s * b.y - a.y) * f, z = a.z + (s * b.z - a.z) * f }.Unit;
    }
    public static double Angle(Q a, Q b)
    {
        var d = Math.Abs(a.w * b.w + a.x * b.x + a.y * b.y + a.z * b.z);
        return 2 * Math.Acos(Math.Min(1, d)) * 180 / Math.PI;
    }
    public static Q Exp(double wx, double wy, double wz)
    {
        var a = Math.Sqrt(wx * wx + wy * wy + wz * wz);
        if (a < 1e-12) return new Q { w = 1 };
        var s = Math.Sin(a / 2) / a;
        return new Q { w = Math.Cos(a / 2), x = wx * s, y = wy * s, z = wz * s };
    }
}

struct Pose { public Q q; public V3 p; }

// One camera: Fisheye lens plus mounting on the head. form 1: even powers (OpenCV fisheye),
// form 2: all powers.
class Cam
{
    public double fx, fy, cx, cy, k1, k2, k3, k4;
    public Q rotation;    // camera -> head
    public V3 position;   // camera in head space
    public int form = 1;

    public Cam Clone() { return (Cam)MemberwiseClone(); }

    double Distort(double t)
    {
        if (form == 1) { var s = t * t; return t * (1 + s * (k1 + s * (k2 + s * (k3 + s * k4)))); }
        return t * (1 + t * (k1 + t * (k2 + t * (k3 + t * k4))));
    }

    public bool Project(V3 c, out double u, out double v)
    {
        var r = Math.Max(Math.Sqrt(c.x * c.x + c.y * c.y), 1e-9);
        var theta = Math.Atan2(r, -c.z);
        var d = Distort(theta);
        u = fx * d * c.x / r + cx;
        v = -fy * d * c.y / r + cy;
        return theta < 1.35;
    }

    public V3 Unproject(double u, double v)
    {
        var x = (u - cx) / fx;
        var y = -(v - cy) / fy;
        var d = Math.Max(Math.Sqrt(x * x + y * y), 1e-9);
        var t = Math.Min(d, 1.2);
        for (var n = 0; n < 12; n++)
        {
            var f = Distort(t) - d;
            var df = (Distort(t + 1e-5) - Distort(t - 1e-5)) / 2e-5;
            t = Math.Max(0, Math.Min(1.45, t - f / Math.Max(df, 0.1)));
            if (Math.Abs(f) < 1e-9) break;
        }
        var sin = Math.Sin(t);
        return new V3(sin * x / d, sin * y / d, -Math.Cos(t));
    }
}

class Image
{
    public int w, h;
    public float[] d;
    public Image(int w, int h) { this.w = w; this.h = h; d = new float[w * h]; }
    public float At(double x, double y)
    {
        if (x < 0) x = 0; if (y < 0) y = 0;
        if (x > w - 1.001) x = w - 1.001; if (y > h - 1.001) y = h - 1.001;
        int ix = (int)x, iy = (int)y;
        float fx = (float)(x - ix), fy = (float)(y - iy);
        int i = iy * w + ix;
        return d[i] * (1 - fx) * (1 - fy) + d[i + 1] * fx * (1 - fy) + d[i + w] * (1 - fx) * fy + d[i + w + 1] * fx * fy;
    }
    public Image Half()
    {
        var o = new Image(w / 2, h / 2);
        for (int y = 0; y < o.h; y++)
            for (int x = 0; x < o.w; x++)
            {
                int i = 2 * y * w + 2 * x;
                o.d[y * o.w + x] = (d[i] + d[i + 1] + d[i + w] + d[i + w + 1]) / 4;
            }
        return o;
    }
}

struct Track { public int pair, cam; public double au, av, bu, bv, depth; }
struct Stereo { public int frame; public double lu, lv, ru, rv; }
class Pair { public long timeA, timeB; public int step, frameA, frameB; public double speed, move; public bool test; }

static class Analyze
{
    const int Record = 8 + 8 + 4 + 48 + 614400;
    static double frequency;
    static string folder;
    static long[] exposure, arrival;
    static float[][] driverPose;
    static long[] poseTime;
    static Pose[] poses;
    static Cam[] factory = new Cam[2];
    static CultureInfo C = CultureInfo.InvariantCulture;

    static void Print(string format, params object[] args) { Console.WriteLine(string.Format(C, format, args)); }

    static Pose PoseAt(double qpc)
    {
        int lo = 0, hi = poseTime.Length - 1;
        while (hi - lo > 1) { var mid = (lo + hi) / 2; if (poseTime[mid] <= qpc) lo = mid; else hi = mid; }
        var f = Math.Max(0, Math.Min(1, (qpc - poseTime[lo]) / Math.Max(1, poseTime[hi] - poseTime[lo])));
        return new Pose { q = Q.Blend(poses[lo].q, poses[hi].q, f), p = poses[lo].p + (poses[hi].p - poses[lo].p) * f };
    }

    static double Ms(double ticks) { return ticks * 1000.0 / frequency; }
    static double Ticks(double ms) { return ms * frequency / 1000.0; }

    static void Load()
    {
        var meta = File.ReadAllText(Path.Combine(folder, "meta.txt")).Split(new[] { ' ', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
        frequency = double.Parse(meta[1], C);
        var cal = meta.Skip(3).Select(s => double.Parse(s, C)).ToArray();
        for (int cam = 0; cam < 2; cam++)
        {
            int at = cam * 20;
            var m = new float[12];
            for (int i = 0; i < 12; i++) m[i] = (float)cal[at + 8 + i];
            factory[cam] = new Cam
            {
                fx = cal[at], fy = cal[at + 1], cx = cal[at + 2], cy = cal[at + 3],
                k1 = cal[at + 4], k2 = cal[at + 5], k3 = cal[at + 6], k4 = cal[at + 7],
                rotation = Q.FromMatrix(m), position = new V3(m[3], m[7], m[11])
            };
        }

        using (var r = new BinaryReader(File.OpenRead(Path.Combine(folder, "poses.bin"))))
        {
            var n = (int)(r.BaseStream.Length / 57);
            var times = new List<long>(); var list = new List<Pose>();
            for (int i = 0; i < n; i++)
            {
                var t = r.ReadInt64();
                var m = new float[12];
                for (int k = 0; k < 12; k++) m[k] = r.ReadSingle();
                if (!r.ReadBoolean()) continue;
                times.Add(t); list.Add(new Pose { q = Q.FromMatrix(m), p = new V3(m[3], m[7], m[11]) });
            }
            poseTime = times.ToArray(); poses = list.ToArray();
        }

        using (var s = File.OpenRead(Path.Combine(folder, "frames.bin")))
        {
            var r = new BinaryReader(s);
            var n = (int)(s.Length / Record);
            exposure = new long[n]; arrival = new long[n]; driverPose = new float[n][];
            for (int i = 0; i < n; i++)
            {
                s.Position = (long)i * Record;
                exposure[i] = r.ReadInt64(); arrival[i] = r.ReadInt64(); r.ReadUInt32();
                driverPose[i] = new float[12];
                for (int k = 0; k < 12; k++) driverPose[i][k] = r.ReadSingle();
            }
        }
    }

    static Image[][] LoadFrame(FileStream s, int index)    // [cam][level]
    {
        var raw = new byte[614400];
        lock (s)
        {
            s.Position = (long)index * Record + 68;
            for (int done = 0; done < raw.Length; ) done += s.Read(raw, done, raw.Length - done);
        }
        var result = new Image[2][];
        for (int cam = 0; cam < 2; cam++)
        {
            var img = new Image(640, 480);
            for (int y = 0; y < 480; y++)
                for (int x = 0; x < 640; x++) img.d[y * 640 + x] = raw[y * 1280 + cam * 640 + x];
            result[cam] = new[] { img, img.Half(), img.Half().Half(), img.Half().Half().Half() };
        }
        return result;
    }

    static List<double[]> Corners(Image img, Cam cam)
    {
        var result = new List<double[]>();
        const int cell = 40;
        for (int gy = 0; gy < 480 / cell; gy++)
            for (int gx = 0; gx < 640 / cell; gx++)
            {
                double best = 900; int bx = -1, by = -1;
                for (int y = Math.Max(12, gy * cell); y < Math.Min(468, (gy + 1) * cell); y += 3)
                    for (int x = Math.Max(12, gx * cell); x < Math.Min(628, (gx + 1) * cell); x += 3)
                    {
                        double xx = 0, yy = 0, xy = 0;
                        for (int j = -3; j <= 3; j++)
                            for (int i = -3; i <= 3; i++)
                            {
                                int p = (y + j) * 640 + x + i;
                                double dx = (img.d[p + 1] - img.d[p - 1]) / 2, dy = (img.d[p + 640] - img.d[p - 640]) / 2;
                                xx += dx * dx; yy += dy * dy; xy += dx * dy;
                            }
                        var e = (xx + yy - Math.Sqrt((xx - yy) * (xx - yy) + 4 * xy * xy)) / 2;
                        if (e > best) { best = e; bx = x; by = y; }
                    }
                if (bx < 0) continue;
                if (cam.Unproject(bx, by).z > -Math.Cos(1.1)) continue;   // too far out in the lens
                result.Add(new double[] { bx, by });
            }
        return result;
    }

    const int Half = 7;

    static bool Lk(Image[] a, Image[] b, double au, double av, ref double bu, ref double bv)
    {
        double scale0 = 8;
        double qx = (bu + 0.5) / scale0 - 0.5, qy = (bv + 0.5) / scale0 - 0.5;
        var t = new double[(2 * Half + 1) * (2 * Half + 1)];
        var gx = new double[t.Length]; var gy = new double[t.Length];
        for (int level = 3; level >= 0; level--)
        {
            double s = 1 << level;
            double px = (au + 0.5) / s - 0.5, py = (av + 0.5) / s - 0.5;
            double xx = 0, yy = 0, xy = 0, sx = 0, sy = 0, mt = 0;
            int n = 0;
            for (int j = -Half; j <= Half; j++)
                for (int i = -Half; i <= Half; i++, n++)
                {
                    t[n] = a[level].At(px + i, py + j);
                    gx[n] = (a[level].At(px + i + 1, py + j) - a[level].At(px + i - 1, py + j)) / 2;
                    gy[n] = (a[level].At(px + i, py + j + 1) - a[level].At(px + i, py + j - 1)) / 2;
                    mt += t[n]; sx += gx[n]; sy += gy[n];
                }
            mt /= n; sx /= n; sy /= n;
            for (n = 0; n < t.Length; n++)
            {
                gx[n] -= sx; gy[n] -= sy;
                xx += gx[n] * gx[n]; yy += gy[n] * gy[n]; xy += gx[n] * gy[n];
            }
            var det = xx * yy - xy * xy;
            if (det < 1e-3) return false;
            var cur = new double[t.Length];
            for (int it = 0; it < 15; it++)
            {
                double mb = 0; n = 0;
                for (int j = -Half; j <= Half; j++)
                    for (int i = -Half; i <= Half; i++, n++) { cur[n] = b[level].At(qx + i, qy + j); mb += cur[n]; }
                mb /= n;
                double ex = 0, ey = 0;
                for (n = 0; n < t.Length; n++) { var e = (cur[n] - mb) - (t[n] - mt); ex += e * gx[n]; ey += e * gy[n]; }
                var dx = -(yy * ex - xy * ey) / det;
                var dy = -(xx * ey - xy * ex) / det;
                qx += dx; qy += dy;
                if (dx * dx + dy * dy < 1e-4) break;
            }
            if (level > 0) { qx = (qx + 0.5) * 2 - 0.5; qy = (qy + 0.5) * 2 - 0.5; }
        }
        if (qx < 10 || qy < 10 || qx > 629 || qy > 469) return false;
        // Accept only if the patches really look alike.
        double sa = 0, sb = 0, saa = 0, sbb = 0, sab = 0; int c = 0;
        for (int j = -Half; j <= Half; j++)
            for (int i = -Half; i <= Half; i++, c++)
            {
                double va = a[0].At(au + i, av + j), vb = b[0].At(qx + i, qy + j);
                sa += va; sb += vb; saa += va * va; sbb += vb * vb; sab += va * vb;
            }
        var z = (sab / c - sa * sb / c / c) / Math.Sqrt(Math.Max(1e-6, (saa / c - sa * sa / c / c) * (sbb / c - sb * sb / c / c)));
        bu = qx; bv = qy;
        return z > 0.85;
    }

    // Finds the left corner in the right image: along the predicted epipolar curve, with room to the side.
    static bool MatchStereo(Image l, Image r, double lu, double lv, Cam left, Cam right, out double ru, out double rv)
    {
        ru = rv = 0;
        const int H = 56, Side = 14, P = 5;
        var patch = new double[(2 * P + 1) * (2 * P + 1)];
        double mean = 0; int n = 0;
        for (int j = -P; j <= P; j++)
            for (int i = -P; i <= P; i++, n++) { patch[n] = l.At(lu + i, lv + j); mean += patch[n]; }
        mean /= n;
        double var = 0;
        for (n = 0; n < patch.Length; n++) { patch[n] -= mean; var += patch[n] * patch[n]; }
        if (var < 20 * patch.Length) return false;

        var rays = new V3[3];
        var offsets = new[] { new[] { 0.0, 0.0 }, new[] { (double)P, 0.0 }, new[] { 0.0, (double)P } };
        for (int k = 0; k < 3; k++) rays[k] = left.rotation.Rotate(left.Unproject(lu + offsets[k][0], lv + offsets[k][1]));
        var centre = new double[H][]; var du = new double[H][]; var dv = new double[H][];
        for (int h = 0; h < H; h++)
        {
            var range = 1.0 / (0.1 + (4.0 - 0.1) * h / (H - 1));
            var px = new double[3][];
            bool ok = true;
            for (int k = 0; k < 3; k++)
            {
                var point = left.position + rays[k] * range;
                double u, v;
                ok = right.Project(right.rotation.Conj.Rotate(point - right.position), out u, out v) && ok;
                px[k] = new[] { u, v };
            }
            if (!ok || px[0][0] < 12 || px[0][0] > 627 || px[0][1] < 12 || px[0][1] > 467) continue;
            centre[h] = px[0];
            du[h] = new[] { (px[1][0] - px[0][0]) / P, (px[1][1] - px[0][1]) / P };
            dv[h] = new[] { (px[2][0] - px[0][0]) / P, (px[2][1] - px[0][1]) / P };
        }

        var score = new double[H, 2 * Side + 1];
        var nx = new double[H]; var ny = new double[H];
        double best = -1; int bh = -1, bs = 0;
        var sample = new double[patch.Length];
        for (int h = 0; h < H; h++)
        {
            for (int s = 0; s <= 2 * Side; s++) score[h, s] = -1;
            if (centre[h] == null) continue;
            var a = h > 0 && centre[h - 1] != null ? centre[h - 1] : centre[h];
            var b = h < H - 1 && centre[h + 1] != null ? centre[h + 1] : centre[h];
            double ex = b[0] - a[0], ey = b[1] - a[1], len = Math.Sqrt(ex * ex + ey * ey);
            if (len < 1e-3) continue;
            nx[h] = -ey / len; ny[h] = ex / len;
            for (int s = 0; s <= 2 * Side; s++)
            {
                double ox = centre[h][0] + nx[h] * (s - Side), oy = centre[h][1] + ny[h] * (s - Side);
                double m = 0; n = 0;
                for (int j = -P; j <= P; j++)
                    for (int i = -P; i <= P; i++, n++)
                    {
                        sample[n] = r.At(ox + i * du[h][0] + j * dv[h][0], oy + i * du[h][1] + j * dv[h][1]);
                        m += sample[n];
                    }
                m /= n;
                double dot = 0, sq = 0;
                for (n = 0; n < patch.Length; n++) { var e = sample[n] - m; dot += e * patch[n]; sq += e * e; }
                var z = dot / Math.Sqrt(Math.Max(1e-6, sq * var));
                score[h, s] = z;
                if (z > best) { best = z; bh = h; bs = s; }
            }
        }
        if (best < 0.87 || bs == 0 || bs == 2 * Side || bh == 0 || bh == H - 1) return false;
        for (int h = 0; h < H; h++)
            if (Math.Abs(h - bh) > 4)
                for (int s = 0; s <= 2 * Side; s++)
                    if (score[h, s] > best - 0.03) return false;   // ambiguous

        double side = bs - Side, along = 0;
        {
            double l1 = score[bh, bs - 1], r1 = score[bh, bs + 1], den = l1 - 2 * best + r1;
            if (den < -1e-9) side += Math.Max(-0.5, Math.Min(0.5, 0.5 * (l1 - r1) / den));
            double a = score[bh - 1, bs], b = score[bh + 1, bs], d2 = a - 2 * best + b;
            if (d2 < -1e-9 && a > -1 && b > -1) along = Math.Max(-0.5, Math.Min(0.5, 0.5 * (a - b) / d2));
        }
        ru = centre[bh][0] + nx[bh] * side;
        rv = centre[bh][1] + ny[bh] * side;
        var next = along > 0 ? centre[bh + 1] : centre[bh - 1];
        if (next != null) { ru += (next[0] - centre[bh][0]) * Math.Abs(along); rv += (next[1] - centre[bh][1]) * Math.Abs(along); }
        return true;
    }

    // Distance from the left camera to the point seen by both, and the miss angle (radians).
    static double Triangulate(Cam left, Cam right, double lu, double lv, double ru, double rv, out double miss)
    {
        var a = left.rotation.Rotate(left.Unproject(lu, lv));
        var b = right.rotation.Rotate(right.Unproject(ru, rv));
        var baseline = right.position - left.position;
        var normal = V3.Cross(baseline, a).Unit;
        miss = Math.Asin(Math.Max(-1, Math.Min(1, V3.Dot(normal, b))));
        var d = V3.Dot(a, b);
        var da = V3.Dot(a, baseline); var db = V3.Dot(b, baseline);
        var den = 1 - d * d;
        return den > 1e-8 ? (da - d * db) / den : 100;
    }

    static bool Predict(Cam cam, Pose a, Pose b, Track t, bool translation, out double u, out double v)
    {
        var head = cam.position + cam.rotation.Rotate(cam.Unproject(t.au, t.av)) * t.depth;
        var world = a.q.Rotate(head) + (translation ? a.p : b.p);
        var local = b.q.Conj.Rotate(world - b.p);
        return cam.Project(cam.rotation.Conj.Rotate(local - cam.position), out u, out v);
    }

    static double Trimmed(IEnumerable<double> values, double keep)
    {
        var s = values.OrderBy(x => x).ToArray();
        var n = Math.Max(1, (int)(s.Length * keep));
        return s.Take(n).Average();
    }

    static double Percentile(double[] sorted, double p) { return sorted.Length == 0 ? 0 : sorted[(int)Math.Min(sorted.Length - 1, p * sorted.Length)]; }

    static double[] Errors(Cam[] cams, List<Pair> pairs, List<Track> tracks, double delta, int mode)
    {
        // mode 0: full compensation, 1: none (picture glued to head), 2: rotation only, 3: inverted rotation
        var a = new Pose[pairs.Count]; var b = new Pose[pairs.Count];
        for (int i = 0; i < pairs.Count; i++)
        {
            a[i] = PoseAt(pairs[i].timeA - Ticks(delta));
            b[i] = PoseAt(pairs[i].timeB - Ticks(delta));
            if (mode == 1) b[i] = a[i];
            if (mode == 3) b[i] = new Pose { q = a[i].q * (a[i].q.Conj * b[i].q).Conj, p = b[i].p };
        }
        var result = new double[tracks.Count];
        Parallel.For(0, tracks.Count, i =>
        {
            var t = tracks[i];
            double u, v;
            Predict(cams[t.cam], a[t.pair], b[t.pair], t, mode == 0, out u, out v);
            result[i] = Math.Sqrt((u - t.bu) * (u - t.bu) + (v - t.bv) * (v - t.bv));
        });
        return result;
    }

    // ---- Calibration fit ----
    const int PerCam = 11;

    static Cam[] Apply(Cam[] start, double[] p)
    {
        var result = new Cam[2];
        for (int c = 0; c < 2; c++)
        {
            int o = c * PerCam;
            var cam = start[c].Clone();
            cam.fx += p[o]; cam.fy += p[o + 1]; cam.cx += p[o + 2]; cam.cy += p[o + 3];
            cam.k1 += p[o + 4]; cam.k2 += p[o + 5]; cam.k3 += p[o + 6]; cam.k4 += p[o + 7];
            cam.rotation = (Q.Exp(p[o + 8], p[o + 9], p[o + 10]) * cam.rotation).Unit;
            result[c] = cam;
        }
        return result;
    }

    static double[] Residuals(Cam[] start, double[] p, double delta0, List<Pair> pairs, List<Track> tracks, List<Stereo> stereo)
    {
        var cams = Apply(start, p);
        var delta = delta0 + p[2 * PerCam];
        var a = new Pose[pairs.Count]; var b = new Pose[pairs.Count];
        for (int i = 0; i < pairs.Count; i++) { a[i] = PoseAt(pairs[i].timeA - Ticks(delta)); b[i] = PoseAt(pairs[i].timeB - Ticks(delta)); }
        var result = new double[tracks.Count * 2 + stereo.Count + 2 * PerCam];
        for (int i = 0; i < tracks.Count; i++)
        {
            var t = tracks[i];
            double u, v;
            Predict(cams[t.cam], a[t.pair], b[t.pair], t, true, out u, out v);
            result[2 * i] = u - t.bu; result[2 * i + 1] = v - t.bv;
        }
        for (int i = 0; i < stereo.Count; i++)
        {
            var s = stereo[i];
            double miss;
            Triangulate(cams[0], cams[1], s.lu, s.lv, s.ru, s.rv, out miss);
            result[2 * tracks.Count + i] = miss * cams[1].fx;
        }
        // Gentle priors: stay near the factory values unless the data say otherwise.
        double[] sigma = { 6, 6, 6, 6, 0.08, 0.08, 0.08, 0.05, 0.03, 0.03, 0.03 };
        var weight = Math.Sqrt(result.Length / 2000.0);
        for (int k = 0; k < 2 * PerCam; k++) result[2 * tracks.Count + stereo.Count + k] = p[k] / sigma[k % PerCam] * weight;
        return result;
    }

    static double[] Expand(int[][] free, double[] x)
    {
        var p = new double[2 * PerCam + 1];
        for (int i = 0; i < free.Length; i++)
            foreach (var k in free[i]) p[k] = x[i];
        return p;
    }

    static double[] Fit(Cam[] start, ref double delta, List<Pair> pairs, List<Track> tracks, List<Stereo> stereo, int[][] free)
    {
        int n = free.Length;
        var p = new double[n];
        double[] step = { 0.1, 0.1, 0.1, 0.1, 1e-3, 1e-3, 1e-3, 1e-3, 1e-4, 1e-4, 1e-4 };
        double lambda = 1e-3;
        var d0 = delta;
        Func<double[], double> cost = r => r.Sum(e => { var a = Math.Abs(e); return a < 1.5 ? 0.5 * a * a : 1.5 * (a - 0.75); });
        var current = Residuals(start, Expand(free, p), d0, pairs, tracks, stereo);
        var value = cost(current);
        for (int it = 0; it < 25; it++)
        {
            var jac = new double[n][];
            Parallel.For(0, n, k =>
            {
                var q = (double[])p.Clone();
                var h = free[k][0] == 2 * PerCam ? 0.5 : step[free[k][0] % PerCam];
                q[k] += h;
                var r = Residuals(start, Expand(free, q), d0, pairs, tracks, stereo);
                for (int i = 0; i < r.Length; i++) r[i] = (r[i] - current[i]) / h;
                jac[k] = r;
            });
            var w = current.Select(e => Math.Abs(e) < 1.5 ? 1.0 : 1.5 / Math.Abs(e)).ToArray();
            var A = new double[n, n]; var g = new double[n];
            for (int i = 0; i < n; i++)
            {
                for (int j = i; j < n; j++)
                {
                    double s = 0;
                    for (int k = 0; k < w.Length; k++) s += jac[i][k] * w[k] * jac[j][k];
                    A[i, j] = A[j, i] = s;
                }
                for (int k = 0; k < w.Length; k++) g[i] += jac[i][k] * w[k] * current[k];
            }
            bool improved = false;
            while (!improved && lambda < 1e8)
            {
                var M = (double[,])A.Clone(); var rhs = g.Select(x => -x).ToArray();
                for (int i = 0; i < n; i++) M[i, i] += lambda * A[i, i] + 1e-9;
                var dx = Solve(M, rhs);
                var q = p.Zip(dx, (x, y) => x + y).ToArray();
                var r = Residuals(start, Expand(free, q), d0, pairs, tracks, stereo);
                var v = cost(r);
                if (v < value) { improved = true; var gain = (value - v) / value; p = q; current = r; value = v; lambda /= 3; if (gain < 1e-4) it = 100; }
                else lambda *= 8;
            }
            if (!improved) break;
        }
        var full = Expand(free, p);
        delta = d0 + full[2 * PerCam];
        return full;
    }

    static double[] Solve(double[,] a, double[] b)
    {
        int n = b.Length;
        for (int c = 0; c < n; c++)
        {
            int best = c;
            for (int r = c + 1; r < n; r++) if (Math.Abs(a[r, c]) > Math.Abs(a[best, c])) best = r;
            for (int k = 0; k < n; k++) { var t = a[c, k]; a[c, k] = a[best, k]; a[best, k] = t; }
            { var t = b[c]; b[c] = b[best]; b[best] = t; }
            for (int r = c + 1; r < n; r++)
            {
                var f = a[r, c] / a[c, c];
                for (int k = c; k < n; k++) a[r, k] -= f * a[c, k];
                b[r] -= f * b[c];
            }
        }
        var x = new double[n];
        for (int r = n - 1; r >= 0; r--)
        {
            var s = b[r];
            for (int k = r + 1; k < n; k++) s -= a[r, k] * x[k];
            x[r] = s / a[r, r];
        }
        return x;
    }

    static void Distribution(string name, double[] values, string unit)
    {
        var s = values.OrderBy(x => x).ToArray();
        var mean = s.Average();
        var sd = Math.Sqrt(s.Select(x => (x - mean) * (x - mean)).Average());
        Print("  {0,-34} median {1,7:F2}  mean {2,7:F2}  sd {3,6:F2}  p5 {4,7:F2}  p95 {5,7:F2} {6}",
            name, Percentile(s, 0.5), mean, sd, Percentile(s, 0.05), Percentile(s, 0.95), unit);
    }

    // Does the picture still land in the same place when the head returns to a viewpoint much later?
    // Compares predicted and observed image positions between frames far apart in time, and between
    // frames close in time with a similar difference in viewpoint (the control).
    static void Revisit()
    {
        var cams = new Cam[2];
        double delta = 13.64;
        foreach (var line in File.ReadAllLines(Path.Combine(folder, "calibration_fit.txt")))
        {
            var part = line.Split(' ');
            if (part[0] != "camera0" && part[0] != "camera1") continue;
            var v = part.Skip(1).Select(x => double.Parse(x, C)).ToArray();
            cams[part[0] == "camera0" ? 0 : 1] = new Cam
            {
                fx = v[0], fy = v[1], cx = v[2], cy = v[3], k1 = v[4], k2 = v[5], k3 = v[6], k4 = v[7],
                rotation = new Q { w = v[8], x = v[9], y = v[10], z = v[11] }.Unit, position = new V3(v[12], v[13], v[14])
            };
        }
        var stream = new FileStream(Path.Combine(folder, "frames.bin"), FileMode.Open, FileAccess.Read);
        int n = (int)Math.Min(exposure.Length, 27 * 30);     // the head motion part: no hands in view
        var pose = Enumerable.Range(0, n).Select(i => PoseAt(exposure[i] - Ticks(delta))).ToArray();
        var seconds = Enumerable.Range(0, n).Select(i => Ms(exposure[i] - exposure[0]) / 1000).ToArray();
        var wanted = new List<int[]>();
        for (int i = 0; i < n; i += 6)
        {
            int far = -1; double best = 12;
            for (int j = i + 1; j < n; j++)
            {
                if (seconds[j] - seconds[i] < 8) continue;
                var angle = Q.Angle(pose[i].q, pose[j].q);
                var score = angle + (pose[i].p - pose[j].p).Length * 40;
                if (score < best) { best = score; far = j; }
            }
            if (far < 0) continue;
            int near = -1; double closest = 1e9;
            var target = Q.Angle(pose[i].q, pose[far].q);
            for (int j = Math.Max(0, i - 15); j < Math.Min(n, i + 16); j++)
            {
                if (Math.Abs(j - i) < 2) continue;
                var d = Math.Abs(Q.Angle(pose[i].q, pose[j].q) - target);
                if (d < closest) { closest = d; near = j; }
            }
            wanted.Add(new[] { i, far, 1 });
            if (near >= 0) wanted.Add(new[] { i, near, 0 });
        }
        var results = new double[wanted.Count][];
        Parallel.For(0, wanted.Count, new ParallelOptions { MaxDegreeOfParallelism = 8 }, k =>
        {
            int i = wanted[k][0], j = wanted[k][1];
            var a = LoadFrame(stream, i); var b = LoadFrame(stream, j);
            var errors = new List<double>(); var du = new List<double>(); var dv = new List<double>();
            foreach (var corner in Corners(a[0][0], cams[0]))
            {
                double ru, rv, miss;
                if (!MatchStereo(a[0][0], a[1][0], corner[0], corner[1], cams[0], cams[1], out ru, out rv)) continue;
                var range = Triangulate(cams[0], cams[1], corner[0], corner[1], ru, rv, out miss);
                if (range < 0.2 || range > 15) continue;
                var t = new Track { cam = 0, au = corner[0], av = corner[1], depth = range };
                double u, v;
                if (!Predict(cams[0], pose[i], pose[j], t, true, out u, out v) || u < 8 || v < 8 || u > 631 || v > 471) continue;
                double bu = u, bv = v;
                if (!Lk(a[0], b[0], t.au, t.av, ref bu, ref bv)) continue;
                double backU = t.au, backV = t.av;
                if (!Lk(b[0], a[0], bu, bv, ref backU, ref backV)) continue;
                if (Math.Abs(backU - t.au) > 0.7 || Math.Abs(backV - t.av) > 0.7) continue;
                if (Math.Abs(bu - u) > 25 || Math.Abs(bv - v) > 25) continue;
                du.Add(bu - u); dv.Add(bv - v); errors.Add(Math.Sqrt((bu - u) * (bu - u) + (bv - v) * (bv - v)));
            }
            if (errors.Count < 12) return;
            var e = errors.OrderBy(x => x).ToArray(); var x2 = du.OrderBy(x => x).ToArray(); var y2 = dv.OrderBy(x => x).ToArray();
            var mx = x2[x2.Length / 2]; var my = y2[y2.Length / 2];
            results[k] = new[] { e[e.Length / 2], Math.Sqrt(mx * mx + my * my), Q.Angle(pose[i].q, pose[j].q), (pose[i].p - pose[j].p).Length, Math.Abs(seconds[j] - seconds[i]), errors.Count };
            var shift = pose[j].p - pose[i].p;
            if (wanted[k][2] == 1) lock (stream) Print("    t {0,5:F1} -> {1,5:F1} s: offset x {2,6:F2} y {3,6:F2} px, turned {4:F1} deg, moved x {5,4:F0} y {6,4:F0} z {7,4:F0} mm, depth-free {8}", seconds[i], seconds[j], mx, my, Q.Angle(pose[i].q, pose[j].q), shift.x * 1000, shift.y * 1000, shift.z * 1000, errors.Count);
        });
        foreach (var kind in new[] { 0, 1 })
        {
            var set = Enumerable.Range(0, wanted.Count).Where(k => wanted[k][2] == kind && results[k] != null).Select(k => results[k]).ToArray();
            Func<int, double, double> pick = (c, p) => Percentile(set.Select(r => r[c]).OrderBy(x => x).ToArray(), p);
            Print("{0}: {1} frame pairs, {2:F1} s apart (median), viewpoint differs {3:F1} deg and {4:F0} mm", kind == 1 ? "Revisit" : "Control (moments apart)",
                set.Length, pick(4, .5), pick(2, .5), pick(3, .5) * 1000);
            Print("  error per point: median {0:F2} px (p90 of pairs {1:F2});  whole-picture offset: median {2:F2} px, p90 {3:F2} px", pick(0, .5), pick(0, .9), pick(1, .5), pick(1, .9));
        }
    }

    static void Main(string[] args)
    {
        folder = args[0];
        Load();
        if (args.Length > 1 && args[1] == "revisit") { Revisit(); return; }
        int frames = exposure.Length;
        Print("{0} camera frames, {1} head pose samples over {2:F1} s", frames, poseTime.Length, Ms(exposure[frames - 1] - exposure[0]) / 1000);

        // ---- Unity rows ----
        var lines = File.ReadAllLines(Path.Combine(folder, "unity.csv"));
        var header = lines[0].Split(',');
        var rows = lines.Skip(1).Select(l => l.Split(',')).Where(r => r.Length == header.Length).ToArray();
        Func<string, int> col = name => Array.IndexOf(header, name);
        var unityTime = rows.Select(r => long.Parse(r[col("qpc")], C)).ToArray();
        Func<long, int> stepAt = t =>
        {
            int i = Array.BinarySearch(unityTime, t);
            if (i < 0) i = ~i;
            return int.Parse(rows[Math.Min(i, rows.Length - 1)][col("step")], C);
        };

        Print("\n== 1. What are the camera timestamps? ==");
        Distribution("timestamp interval", Enumerable.Range(1, frames - 1).Select(i => Ms(exposure[i] - exposure[i - 1])).ToArray(), "ms");
        Distribution("arrival interval (in the bridge)", Enumerable.Range(1, frames - 1).Select(i => Ms(arrival[i] - arrival[i - 1])).ToArray(), "ms");
        Distribution("arrival minus timestamp", Enumerable.Range(0, frames).Select(i => Ms(arrival[i] - exposure[i])).ToArray(), "ms");
        Distribution("pose sample interval", Enumerable.Range(1, poseTime.Length - 1).Select(i => Ms(poseTime[i] - poseTime[i - 1])).ToArray(), "ms");

        // Driver's own camera pose in the frame header: which moment does it belong to?
        var moving = Enumerable.Range(1, frames - 2).Where(i => Q.Angle(PoseAt(exposure[i - 1]).q, PoseAt(exposure[i + 1]).q) / (Ms(exposure[i + 1] - exposure[i - 1]) / 1000) > 30).ToArray();
        double bestDriver = 0, bestDriverError = 1e9;
        for (double d = -80; d <= 120; d += 0.5)
        {
            var e = moving.Select(i => Q.Angle(PoseAt(exposure[i] - Ticks(d)).q * factory[0].rotation, Q.FromMatrix(driverPose[i]))).OrderBy(x => x).ToArray();
            var m = Percentile(e, 0.5);
            if (m < bestDriverError) { bestDriverError = m; bestDriver = d; }
        }
        Print("  driver's frame pose = head pose at (timestamp - {0:F1} ms), median residual {1:F2} deg over {2} moving frames", bestDriver, bestDriverError, moving.Length);

        // ---- Feature tracks ----
        var pairs = new List<Pair>(); var tracks = new List<Track>(); var stereo = new List<Stereo>();
        var stream = new FileStream(Path.Combine(folder, "frames.bin"), FileMode.Open, FileAccess.Read);
        var candidates = Enumerable.Range(0, frames - 2).Where(i => i % 2 == 0 && stepAt(arrival[i]) <= 3).ToArray();
        var gather = new object();
        var found = new Dictionary<int, object[]>();
        Parallel.ForEach(candidates, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            var a = LoadFrame(stream, i); var b = LoadFrame(stream, i + 2);
            var pair = new Pair { frameA = i, frameB = i + 2, timeA = exposure[i], timeB = exposure[i + 2], step = stepAt(arrival[i]) };
            var pa = PoseAt(pair.timeA); var pb = PoseAt(pair.timeB);
            var seconds = Ms(pair.timeB - pair.timeA) / 1000;
            pair.speed = Q.Angle(pa.q, pb.q) / seconds;
            pair.move = (pb.p - pa.p).Length / seconds;
            pair.test = ((int)(Ms(exposure[i] - exposure[0]) / 2000)) % 2 == 1;
            var local = new List<Track>(); var matches = new List<Stereo>();
            var depthL = new Dictionary<int, double>();
            var left = Corners(a[0][0], factory[0]);
            var starts = new[] { left, Corners(a[1][0], factory[1]) };
            var depths = new[] { Enumerable.Repeat(1.5, starts[0].Count).ToList(), Enumerable.Repeat(1.5, starts[1].Count).ToList() };
            for (int n = 0; n < left.Count; n++)
            {
                double ru, rv;
                if (!MatchStereo(a[0][0], a[1][0], left[n][0], left[n][1], factory[0], factory[1], out ru, out rv)) continue;
                double miss;
                var range = Triangulate(factory[0], factory[1], left[n][0], left[n][1], ru, rv, out miss);
                if (range < 0.2 || range > 15) continue;
                matches.Add(new Stereo { frame = i, lu = left[n][0], lv = left[n][1], ru = ru, rv = rv });
                depths[0][n] = range;
                var point = factory[0].position + factory[0].rotation.Rotate(factory[0].Unproject(left[n][0], left[n][1])) * range;
                starts[1].Add(new[] { ru, rv });
                depths[1].Add((point - factory[1].position).Length);
            }
            for (int cam = 0; cam < 2; cam++)
                for (int n = 0; n < starts[cam].Count; n++)
                {
                    var t = new Track { cam = cam, au = starts[cam][n][0], av = starts[cam][n][1], depth = depths[cam][n] };
                    // Start the search at the pose based prediction (no delay assumed).
                    double u, v;
                    if (!Predict(factory[cam], pa, pb, t, true, out u, out v) || u < 8 || v < 8 || u > 631 || v > 471) { u = t.au; v = t.av; }
                    double bu = u, bv = v;
                    if (!Lk(a[cam], b[cam], t.au, t.av, ref bu, ref bv)) continue;
                    double backU = t.au + (bu - u) * 0, backV = t.av;
                    if (!Lk(b[cam], a[cam], bu, bv, ref backU, ref backV)) continue;
                    if (Math.Abs(backU - t.au) > 0.7 || Math.Abs(backV - t.av) > 0.7) continue;
                    t.bu = bu; t.bv = bv;
                    local.Add(t);
                }
            lock (gather) found[i] = new object[] { pair, local, matches };
        });
        foreach (var key in found.Keys.OrderBy(k => k))
        {
            var pair = (Pair)found[key][0];
            foreach (var t0 in (List<Track>)found[key][1]) { var t = t0; t.pair = pairs.Count; tracks.Add(t); }
            stereo.AddRange((List<Stereo>)found[key][2]);
            pairs.Add(pair);
        }
        Print("\n{0} frame pairs from the head-motion part, {1} tracked points, {2} stereo matches", pairs.Count, tracks.Count, stereo.Count);
        Distribution("head speed over the pairs", pairs.Select(p => p.speed).ToArray(), "deg/s");
        Distribution("head translation speed", pairs.Select(p => p.move).ToArray(), "m/s");
        Distribution("stereo depth of matched points", stereo.Select(s => { double miss; return Triangulate(factory[0], factory[1], s.lu, s.lv, s.ru, s.rv, out miss); }).ToArray(), "m");

        // ---- Delay ----
        Print("\n== 2. How much older is the picture than its timestamp? (best match of image motion to head pose) ==");
        Func<Func<Track, bool>, double> sweep = filter =>
        {
            var subset = tracks.Where(filter).ToList();
            if (subset.Count < 200) return double.NaN;
            double best = 0, bestValue = 1e9;
            for (double d = -60; d <= 160; d += 2)
            {
                var v = Trimmed(Errors(factory, pairs, subset, d, 0), 0.8);
                if (v < bestValue) { bestValue = v; best = d; }
            }
            var centre = best;
            for (double d = centre - 2; d <= centre + 2; d += 0.25)
            {
                var v = Trimmed(Errors(factory, pairs, subset, d, 0), 0.8);
                if (v < bestValue) { bestValue = v; best = d; }
            }
            return best;
        };
        var delta = sweep(t => pairs[t.pair].speed > 20);
        Print("  all moving pairs: {0:F2} ms", delta);
        Print("  left camera {0:F2} ms, right camera {1:F2} ms", sweep(t => t.cam == 0 && pairs[t.pair].speed > 20), sweep(t => t.cam == 1 && pairs[t.pair].speed > 20));
        Print("  turning phase {0:F2} ms, nodding phase {1:F2} ms, translating phase {2:F2} ms",
            sweep(t => pairs[t.pair].step == 1 && pairs[t.pair].speed > 20), sweep(t => pairs[t.pair].step == 2 && pairs[t.pair].speed > 20), sweep(t => pairs[t.pair].step == 3 && pairs[t.pair].speed > 5));
        var movingTracks = tracks.Where(t => pairs[t.pair].speed > 20).ToList();
        Print("  error (trimmed mean px) at delay:");
        foreach (var d in new[] { -20.0, -10, 0, 10, 20, 30, 45, 60, 80 })
            Print("    {0,5:F0} ms: {1:F2} px", d, Trimmed(Errors(factory, pairs, movingTracks, d, 0), 0.8));

        // ---- Compensation checks ----
        Print("\n== 3. Reprojection error between frames 66 ms apart (median px; 1 px is about 0.21 deg) ==");
        var modes = new[] { "no compensation", "full, timestamp as is", "full, fitted delay", "rotation only, fitted", "rotation inverted (check)" };
        var errors = new[] { Errors(factory, pairs, tracks, 0, 1), Errors(factory, pairs, tracks, 0, 0), Errors(factory, pairs, tracks, delta, 0), Errors(factory, pairs, tracks, delta, 2), Errors(factory, pairs, tracks, delta, 3) };
        var bins = new[] { 0.0, 10, 30, 60, 100, 1000 };
        for (int b = 0; b < bins.Length - 1; b++)
        {
            var idx = Enumerable.Range(0, tracks.Count).Where(i => pairs[tracks[i].pair].speed >= bins[b] && pairs[tracks[i].pair].speed < bins[b + 1]).ToArray();
            if (idx.Length < 50) continue;
            Print("  head speed {0,3:F0}-{1,3:F0} deg/s ({2} points)", bins[b], bins[b + 1], idx.Length);
            for (int m = 0; m < modes.Length; m++)
            {
                var s = idx.Select(i => errors[m][i]).OrderBy(x => x).ToArray();
                Print("    {0,-28} median {1,6:F2}   p90 {2,6:F2}", modes[m], Percentile(s, 0.5), Percentile(s, 0.9));
            }
        }
        var near = Enumerable.Range(0, tracks.Count).Where(i => pairs[tracks[i].pair].move > 0.15 && tracks[i].depth != 1.5 && tracks[i].depth < 1.5).ToArray();
        if (near.Length > 50)
        {
            Print("  translating head, points nearer than 1.5 m ({0}):", near.Length);
            foreach (var m in new[] { 2, 3 })
                Print("    {0,-28} median {1,6:F2}", modes[m], Percentile(near.Select(i => errors[m][i]).OrderBy(x => x).ToArray(), 0.5));
        }

        // ---- Calibration ----
        Print("\n== 4. Lens model and camera mounting ==");
        Func<Cam[], List<Stereo>, double[]> epipolar = (cams, list) => list.Select(s => { double miss; Triangulate(cams[0], cams[1], s.lu, s.lv, s.ru, s.rv, out miss); return Math.Abs(miss) * cams[1].fx; }).OrderBy(x => x).ToArray();
        var trainTracks = tracks.Where(t => !pairs[t.pair].test).ToList();
        var testTracks = tracks.Where(t => pairs[t.pair].test).ToList();
        var testFrames = new HashSet<int>(pairs.Where(p => p.test).Select(p => p.frameA));
        var trainStereo = stereo.Where(s => !testFrames.Contains(s.frame)).ToList();
        var testStereo = stereo.Where(s => testFrames.Contains(s.frame)).ToList();
        Print("  (fitted on {0} points / {1} stereo matches, judged on {2} / {3} not used for fitting)", trainTracks.Count, trainStereo.Count, testTracks.Count, testStereo.Count);

        Func<string, Cam[], double, bool> report = (name, cams, d) =>
        {
            var t = Errors(cams, pairs, testTracks, d, 0).OrderBy(x => x).ToArray();
            var s = epipolar(cams, testStereo);
            Print("  {0,-44} motion: median {1:F2} px p90 {2:F2}   stereo mismatch: median {3:F2} px p90 {4:F2}", name,
                Percentile(t, 0.5), Percentile(t, 0.9), Percentile(s, 0.5), Percentile(s, 0.9));
            return true;
        };
        report("factory values, even powers (what we use)", factory, delta);
        var other = factory.Select(c => { var n = c.Clone(); n.form = 2; return n; }).ToArray();
        report("factory values, all powers", other, delta);

        // Parameter sets, from most to least constrained. Index per camera: 0 fx, 1 fy, 2 cx, 3 cy,
        // 4-7 k1..k4, 8-10 mounting rotation; 22 delay. Both lenses are the same part, so "shared"
        // sets give them one focal length and one distortion curve.
        Func<int, int[]> both = i => new[] { i, i + PerCam };
        Func<int, int[]> one = i => new[] { i };
        var delayOnly = new[] { one(22) };
        var mounting = new[] { 8, 9, 10, 19, 20, 21, 22 }.Select(one).ToArray();
        var lens = mounting.Concat(new[] { new[] { 0, 1, 11, 12 } }).Concat(new[] { both(4), both(5) }).ToArray();
        var lensK = mounting.Concat(new[] { new[] { 0, 1, 11, 12 } }).Concat(new[] { both(4), both(5), both(6), both(7) }).ToArray();
        var lensCentre = lensK.Concat(new[] { one(2), one(3), one(13), one(14) }).ToArray();
        var everything = Enumerable.Range(0, 23).Select(one).ToArray();
        var sets = new[] { delayOnly, mounting, lens, lensK, lensCentre, everything };
        var names = new[] { "delay only", "mounting", "mounting + shared f,k1,k2", "mounting + shared f,k1-4", "  + image centres", "everything" };

        var fits = new List<object[]>();
        foreach (var candidate in new[] { factory, other })
            for (int n = 0; n < sets.Length; n++)
            {
                double d = delta;
                var p = Fit(candidate, ref d, pairs, trainTracks, trainStereo, sets[n]);
                var fitted = Apply(candidate, p);
                var title = (candidate[0].form == 1 ? "even: " : "all:  ") + names[n];
                report(title + string.Format(C, " ({0:F1} ms)", d), fitted, d);
                fits.Add(new object[] { title, fitted, d });
            }

        Print("\n  Picture motion per unit of head-rotation motion (1.00 = locked to the world; below 1 the");
        Print("  picture lags the head turn, above 1 it overshoots), by angle from the lens axis:");
        Func<string, Cam[], double, int, bool> gain = (name, cams, d, step) =>
        {
            var text = string.Format(C, "  {0,-34}", name);
            foreach (var band in new[] { new[] { 0, 20 }, new[] { 20, 35 }, new[] { 35, 50 }, new[] { 50, 70 } })
            {
                var obs = new List<double[]>();
                foreach (var t in tracks)
                {
                    var pr = pairs[t.pair];
                    if (pr.speed < 20 || (step > 0 && pr.step != step)) continue;
                    var angle = Math.Acos(-factory[t.cam].Unproject(t.au, t.av).z) * 180 / Math.PI;
                    if (angle < band[0] || angle >= band[1]) continue;
                    var a = PoseAt(pr.timeA - Ticks(d)); var b = PoseAt(pr.timeB - Ticks(d));
                    double u, v, su, sv;
                    Predict(cams[t.cam], a, b, t, true, out u, out v);
                    Predict(cams[t.cam], a, a, t, true, out su, out sv);
                    obs.Add(new[] { u - su, v - sv, t.bu - t.au, t.bv - t.av });
                }
                double g = 1;
                for (int it = 0; it < 6; it++)
                {
                    double num = 0, den = 0;
                    foreach (var o in obs)
                    {
                        var ex = o[2] - g * o[0]; var ey = o[3] - g * o[1];
                        var w = 1 / (1 + (ex * ex + ey * ey) / 9);
                        num += w * (o[0] * o[2] + o[1] * o[3]); den += w * (o[0] * o[0] + o[1] * o[1]);
                    }
                    g = num / Math.Max(den, 1e-9);
                }
                text += string.Format(C, "  {0}-{1}deg: {2:F3}", band[0], band[1], g);
            }
            Console.WriteLine(text);
            return true;
        };
        gain("factory, turning", factory, delta, 1);
        gain("factory, nodding", factory, delta, 2);
        foreach (var f in fits)
        {
            var title = (string)f[0];
            if (!title.Contains("shared f,k1-4") && !title.Contains("everything")) continue;
            gain(title + ", turning", (Cam[])f[1], (double)f[2], 1);
            gain(title + ", nodding", (Cam[])f[1], (double)f[2], 2);
        }

        // Pick the most constrained fit that is within 5% of the best on data not used for fitting.
        Func<object[], double> score = f => Percentile(Errors((Cam[])f[1], pairs, testTracks, (double)f[2], 0).OrderBy(x => x).ToArray(), 0.5) + Percentile(epipolar((Cam[])f[1], testStereo), 0.5);
        var scores = fits.Select(score).ToArray();
        var limit = scores.Min() * 1.05;
        var pick = Enumerable.Range(0, fits.Count).Where(i => scores[i] <= limit).OrderBy(i => sets[i % sets.Length].Length).ThenBy(i => scores[i]).First();
        var chosen = (Cam[])fits[pick][1]; var chosenDelta = (double)fits[pick][2];

        Print("\n  Chosen: {0} (delay {1:F2} ms)", fits[pick][0], chosenDelta);
        for (int c = 0; c < 2; c++)
        {
            var f = factory[c]; var n = chosen[c];
            Print("  camera {0}: form {1}", c, n.form);
            Print("    fx {0:F2} -> {1:F2}   fy {2:F2} -> {3:F2}   cx {4:F2} -> {5:F2}   cy {6:F2} -> {7:F2}", f.fx, n.fx, f.fy, n.fy, f.cx, n.cx, f.cy, n.cy);
            Print("    k {0:F4} {1:F4} {2:F4} {3:F4}", n.k1, n.k2, n.k3, n.k4);
            Print("    mounting rotation changed by {0:F2} deg", Q.Angle(f.rotation, n.rotation));
        }
        Print("\n  Error with the chosen calibration by head speed (median / p90 px):");
        var final = Errors(chosen, pairs, tracks, chosenDelta, 0);
        for (int b = 0; b < bins.Length - 1; b++)
        {
            var idx = Enumerable.Range(0, tracks.Count).Where(i => pairs[tracks[i].pair].speed >= bins[b] && pairs[tracks[i].pair].speed < bins[b + 1]).ToArray();
            if (idx.Length < 50) continue;
            var s = idx.Select(i => final[i]).OrderBy(x => x).ToArray();
            Print("    {0,3:F0}-{1,3:F0} deg/s: {2:F2} / {3:F2}", bins[b], bins[b + 1], Percentile(s, 0.5), Percentile(s, 0.9));
        }

        // How far apart are factory and refit across the image?
        for (int c = 0; c < 2; c++)
        {
            var text = "  camera " + c + " ray difference factory vs refit by angle from the lens axis:";
            foreach (var deg in new[] { 0, 15, 30, 45, 60 })
            {
                double sum = 0; int count = 0;
                for (int az = 0; az < 360; az += 30)
                {
                    var t = deg * Math.PI / 180;
                    var ray = new V3(Math.Sin(t) * Math.Cos(az * Math.PI / 180), Math.Sin(t) * Math.Sin(az * Math.PI / 180), -Math.Cos(t));
                    double u, v;
                    factory[c].Project(ray, out u, out v);
                    var a = factory[c].rotation.Rotate(ray); var b = chosen[c].rotation.Rotate(chosen[c].Unproject(u, v));
                    sum += Math.Acos(Math.Min(1, V3.Dot(a, b))) * 180 / Math.PI; count++;
                }
                text += string.Format(C, "  {0}deg:{1:F2}", deg, sum / count);
            }
            Console.WriteLine(text + " (deg)");
        }

        var output = new List<string> { "delayMs " + chosenDelta.ToString("R", C), "form " + chosen[0].form };
        for (int c = 0; c < 2; c++)
        {
            var n = chosen[c];
            output.Add("camera" + c + " " + string.Join(" ", new[] { n.fx, n.fy, n.cx, n.cy, n.k1, n.k2, n.k3, n.k4, n.rotation.w, n.rotation.x, n.rotation.y, n.rotation.z, n.position.x, n.position.y, n.position.z }.Select(x => x.ToString("R", C))));
        }
        File.WriteAllLines(Path.Combine(folder, "calibration_fit.txt"), output);

        // ---- What if the picture is drawn on a sphere of one fixed distance? ----
        Print("\n  World-lock error when every point is assumed to be at one distance (median / p90 px):");
        foreach (var range in new[] { 0.7, 1.0, 1.2, 1.5, 2.5 })
        {
            var flat = tracks.Select(t => { var c = t; c.depth = range; return c; }).ToList();
            var e = Errors(chosen, pairs, flat, chosenDelta, 0);
            var moving2 = Enumerable.Range(0, tracks.Count).Where(i => pairs[tracks[i].pair].speed > 10).Select(i => e[i]).OrderBy(x => x).ToArray();
            Print("    {0:F1} m: {1:F2} / {2:F2}", range, Percentile(moving2, 0.5), Percentile(moving2, 0.9));
        }

        // ---- Measured distances, to judge the real-time depth map against (see DepthCheck in Unity) ----
        var truth = new List<string>();
        var extra = Enumerable.Range(0, frames - 2).Where(i => (stepAt(arrival[i]) >= 4 && i % 4 == 0) || (stepAt(arrival[i]) <= 3 && i % 8 == 0)).ToArray();
        var truthLines = new System.Collections.Concurrent.ConcurrentDictionary<int, string>();
        Parallel.ForEach(extra, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            var a = LoadFrame(stream, i);
            var text = new System.Text.StringBuilder();
            foreach (var c in Corners(a[0][0], chosen[0]))
            {
                double ru, rv, miss;
                if (!MatchStereo(a[0][0], a[1][0], c[0], c[1], chosen[0], chosen[1], out ru, out rv)) continue;
                var range = Triangulate(chosen[0], chosen[1], c[0], c[1], ru, rv, out miss);
                if (range < 0.2 || range > 8 || Math.Abs(miss) * chosen[1].fx > 1.0) continue;
                var point = chosen[0].position + chosen[0].rotation.Rotate(chosen[0].Unproject(c[0], c[1])) * range;
                text.AppendFormat(C, "{0},{1},{2:F4},{3:F4},{4:F4},{5:F1},{6:F1}\n", i, stepAt(arrival[i]), point.x, point.y, -point.z, c[0], c[1]);
            }
            truthLines[i] = text.ToString();
        });
        File.WriteAllText(Path.Combine(folder, "stereo_points.csv"), "frame,step,x,y,z,u,v\n" +string.Concat(truthLines.Keys.OrderBy(k => k).Select(k => truthLines[k])));

        // ---- Latency to display ----
        Print("\n== 5. Unity timing ==");
        Distribution("render frame time", rows.Select(r => double.Parse(r[col("frameMs")], C)).ToArray(), "ms");
        Distribution("picture timestamp age at render", rows.Select(r => Ms(long.Parse(r[col("qpc")], C) - long.Parse(r[col("exposureQpc")], C))).ToArray(), "ms");
        // Unity's head pose is predicted for the moment the picture is shown: find how far ahead.
        Func<string[], string, Q> quat = (r, prefix) => new Q { x = double.Parse(r[col(prefix + "qx")], C), y = double.Parse(r[col(prefix + "qy")], C), z = double.Parse(r[col(prefix + "qz")], C), w = double.Parse(r[col(prefix + "qw")], C) };
        double bestAhead = 0, bestAheadError = 1e9;
        var moved = Enumerable.Range(5, rows.Length - 10).Where(i => Q.Angle(quat(rows[i - 5], ""), quat(rows[i + 5], "")) > 3).ToArray();
        for (double ahead = -20; ahead <= 80; ahead += 0.5)
        {
            var e = moved.Select(i =>
            {
                var s = PoseAt(unityTime[i] + Ticks(ahead)).q;
                var u = new Q { w = s.w, x = -s.x, y = -s.y, z = s.z };   // SteamVR -> Unity handedness
                var sync = quat(rows[i], "s");
                return Q.Angle(sync * u, quat(rows[i], ""));
            }).OrderBy(x => x).ToArray();
            var m = Percentile(e, 0.5);
            if (m < bestAheadError) { bestAheadError = m; bestAhead = ahead; }
        }
        Print("  Unity's head pose is {0:F1} ms ahead of SteamVR 'now' (residual {1:F2} deg)", bestAhead, bestAheadError);
        var age = rows.Select(r => Ms(long.Parse(r[col("qpc")], C) - long.Parse(r[col("exposureQpc")], C))).OrderBy(x => x).ToArray();
        Print("  camera-to-display latency (median): {0:F0} ms = timestamp age at render {1:F0} + hidden camera delay {2:F0} + render to photons {3:F0}",
            Percentile(age, 0.5) + chosenDelta + bestAhead, Percentile(age, 0.5), chosenDelta, bestAhead);
        var anchorError = rows.Where(r => r[col("synced")] == "1").Select(r =>
        {
            var s = PoseAt(long.Parse(r[col("exposureQpc")], C)).q;
            var u = new Q { w = s.w, x = -s.x, y = -s.y, z = s.z };
            var anchor = new Q { x = double.Parse(r[col("eqx")], C), y = double.Parse(r[col("eqy")], C), z = double.Parse(r[col("eqz")], C), w = double.Parse(r[col("eqw")], C) };
            return Q.Angle(quat(r, "s") * u, anchor);
        }).ToArray();
        Distribution("anchor used vs pose at timestamp", anchorError, "deg");
    }
}
