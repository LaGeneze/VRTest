using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Checks of the pointing ray. <see cref="Scripted"/> drives the ray logic alone with made-up input (Edit
/// mode). <see cref="Recorded"/> feeds the hands of a recording into the running scene (Play mode).
/// </summary>
public static class OdysseyRayTest
{
    static Vector3 Turned(float degrees) => Quaternion.Euler(0, degrees, 0) * Vector3.forward;

    const int All = (1 << OdysseyHandTracker.Joints) - 1;

    // A made-up hand at the origin: palm turned by one angle, index finger by another (degrees, sideways).
    static OdysseyHandRay.Input Made(float finger = 0, float palm = 0, float straight = 0.97f, bool tracked = true,
        bool closing = false, bool pinching = false, bool fist = false, float arm = 0, int measured = All, bool pointing = false)
    {
        var turn = Quaternion.Euler(0, palm, 0);
        var joints = new Vector3[OdysseyHandTracker.Joints];
        joints[5] = turn * new Vector3(-0.025f, 0, 0.09f);
        joints[9] = turn * new Vector3(0, 0, 0.09f);
        joints[17] = turn * new Vector3(0.038f, 0, 0.085f);
        joints[6] = joints[5] + turn * new Vector3(0, 0, 0.035f);
        joints[8] = joints[5] + Turned(finger) * 0.075f;
        return new OdysseyHandRay.Input
        {
            tracked = tracked, straightness = straight, closing = closing, pinching = pinching, fist = fist, pointing = pointing,
            joints = joints, measured = measured, arm = Turned(arm), knuckle = Vector3.zero
        };
    }

    public static string Scripted()
    {
        var settings = new OdysseyHandRay.Settings { aim = OdysseyHandRay.Aim.IndexFinger, smoothing = 0.12f, grace = 0.6f };
        var random = new System.Random(3);
        var report = new StringBuilder();
        const float step = 1f / 90f;
        var c = CultureInfo.InvariantCulture;
        const int NoTip = All & ~(1 << 8);

        // Runs a scenario and returns, per frame, (available, angle of the ray from straight ahead, step in degrees).
        List<(bool on, float angle, float step)> Run(float seconds, System.Func<float, OdysseyHandRay.Input> at)
        {
            var ray = new OdysseyHandRay();
            var result = new List<(bool, float, float)>();
            var last = Vector3.zero;
            for (var t = 0f; t < seconds; t += step)
            {
                ray.Update(t, step, at(t), settings);
                result.Add((ray.Available, Vector3.Angle(ray.Direction, Vector3.forward), ray.Available && last != Vector3.zero ? Vector3.Angle(ray.Direction, last) : 0));
                last = ray.Available ? ray.Direction : Vector3.zero;
            }
            return result;
        }
        float Range(List<(bool on, float angle, float step)> r, float from, float to) =>
            r.Skip((int)(from / step)).Take((int)((to - from) / step)).Max(x => x.angle);
        int Off(List<(bool on, float angle, float step)> r, float from, float to) =>
            r.Skip((int)(from / step)).Take((int)((to - from) / step)).Count(x => !x.on);
        void Say(string format, params object[] values) => report.AppendLine(string.Format(c, format, values));

        var run = Run(3f, t => Made(measured: t % 0.1f < 0.05f ? All : NoTip, straight: 0.82f + (t % 0.07f < 0.035f ? 0.07f : 0f)));
        Say("fingertip and straightness flickering: ray off {0} frames, moved at most {1:F1} deg", Off(run, 0.1f, 3f), Range(run, 0.1f, 3f));

        run = Run(3f, t => t < 1f ? Made() : t < 1.4f ? Made(finger: 40, measured: NoTip) : Made());
        Say("fingertip unmeasured for 0.4 s (reads 40 deg off): ray off {0} frames, moved at most {1:F1} deg", Off(run, 0.1f, 3f), Range(run, 0.1f, 3f));

        run = Run(3f, t => t < 1f ? Made() : t < 2.2f ? Made(tracked: false) : Made(finger: 25, palm: 25));
        Say("hand lost 1.2 s, back 25 deg elsewhere: ray off {0} frames during the loss, largest step between shown frames {1:F1} deg, ends at {2:F1} deg",
            Off(run, 1f, 2.2f), run.Max(x => x.step), run.Last().angle);

        run = Run(3f, t => t < 1f ? Made() : t < 1.3f ? Made(tracked: false) : Made(finger: 25, palm: 25));
        Say("hand lost 0.3 s, back 25 deg elsewhere: ray off {0} frames, largest step {1:F1} deg per frame", Off(run, 0.1f, 3f), run.Max(x => x.step));

        // The finger bends 55 degrees as it pinches, noticed 0.1 s after it starts.
        run = Run(3f, t =>
        {
            var bend = Mathf.Clamp01((t - 1f) / 0.2f) - Mathf.Clamp01((t - 2f) / 0.2f);
            return Made(finger: 55 * bend, straight: 0.97f - 0.4f * bend, closing: t > 1.1f && t < 2.1f, pinching: t > 1.15f && t < 2.1f);
        });
        Say("pinch with the finger bending 55 deg: ray moved at most {0:F1} deg while pinching, {1:F1} deg over the whole click", Range(run, 1.2f, 2f), Range(run, 0.9f, 3f));

        run = Run(3f, t => Made(closing: t > 1f, pinching: t > 1f, straight: t > 1f ? 0.5f : 0.97f, arm: Mathf.Clamp(t - 1.5f, 0, 1) * 20f));
        Say("arm swung 20 deg while pinching (dragging): ray ends at {0:F1} deg", run.Last().angle);

        run = Run(6f, t => Made(finger: (float)(random.NextDouble() - 0.5) * 6f));
        Say("finger direction noisy by +-3 deg: ray stays within {0:F2} deg", Range(run, 0.5f, 6f));

        run = Run(4f, t => t < 2f ? Made(finger: 12) : Made(finger: 60, straight: 0.5f));
        Say("pointing 12 deg off the palm, then the finger relaxes: ray ends at {0:F1} deg, strays at most to {1:F1}", run.Last().angle, Range(run, 2f, 4f));

        run = Run(3f, t => t < 1f ? Made(pointing: true, finger: 35) : Made(finger: 35, straight: 0.95f));
        Say("pointing 35 deg off the palm: at {0:F1} deg; same finger without the pointing gesture: ends at {1:F1} deg (palm plus learned offset, at most 25)", run[(int)(0.9f / step)].angle, run.Last().angle);

        run = Run(2f, t => Made(finger: 60, palm: 10, straight: 0.5f));
        Say("relaxed hand that never pointed (palm at 10 deg): ray off {0} frames, at {1:F1} deg", Off(run, 0.1f, 2f), run.Last().angle);

        run = Run(3f, t => t < 1f ? Made() : Made(fist: true, straight: 0.3f));
        Say("hand closes into a fist: ray gone from {0:F2} s after", Enumerable.Range(0, run.Count).Where(i => i * step > 1f && !run[i].on).Select(i => i * step - 1f).DefaultIfEmpty(-1f).First());
        return report.ToString();
    }

    /// <summary>Open hands moving, then three pinches, from frames 871-1110 of the 2026-12-08 recording.</summary>
    public static void Recorded(string folder, OdysseyHandRay.Aim aim)
    {
        var data = OdysseyGrabTest.Load(folder);
        var passthrough = Object.FindFirstObjectByType<OdysseyPassthrough>();
        var hands = passthrough.GetComponent<OdysseyHands>();
        var camera = passthrough.EyeCamera.transform;
        var head = Matrix4x4.TRS(camera.localPosition, camera.localRotation, Vector3.one);
        passthrough.handTracking = true;
        hands.rayAim = aim;

        var seen = new Dictionary<(int side, int frame), (Vector3 direction, bool on)>();
        var start = Time.realtimeSinceStartup;
        int sent = 870, frame = -1;
        EditorApplication.CallbackFunction step = null;
        step = () =>
        {
            if (!EditorApplication.isPlaying) { EditorApplication.update -= step; return; }
            if (Time.frameCount == frame) return;
            frame = Time.frameCount;
            var index = 871 + (int)((Time.realtimeSinceStartup - start) * 30f);
            if (index == sent) return;
            // What the ray shows just before the next camera update arrives.
            for (var side = 0; side < 2; side++)
            {
                var state = side == 0 ? hands.Left : hands.Right;
                seen[(side, sent)] = (state.pointDirection, state.tracked || state.holding);
            }
            sent = index;
            if (index <= 1110 && data.TryGetValue(index, out var list))
            {
                // (the camera model is not needed here: the joints are already in head space)
                hands.Submit(list, head, 0.035f);
                return;
            }
            if (index <= 1110) return;
            EditorApplication.update -= step;

            float Pick(List<float> v, float p) => v.Count == 0 ? -1 : v.OrderBy(x => x).ElementAt(Mathf.Min(v.Count - 1, (int)(p * v.Count)));
            var noise = new List<float>();
            var pinch = new List<float>();
            for (var side = 0; side < 2; side++)
            {
                foreach (var (a, b) in new[] { (871, 955), (1028, 1044), (1072, 1087) })
                    for (var f = a + 2; f < b - 1; f++)
                    {
                        var d = new Vector3[5];
                        var ok = true;
                        for (var k = 0; k < 5; k++)
                        {
                            ok &= seen.TryGetValue((side, f + k - 2), out var s) && s.on;
                            if (ok) d[k] = s.direction;
                        }
                        if (ok) noise.Add(Vector3.Angle(d[2], d[0] + d[1] + d[3] + d[4]));
                    }
                foreach (var (a, b) in new[] { (1002, 1022), (1048, 1066), (1093, 1110) })
                {
                    var before = Vector3.zero;
                    var during = Vector3.zero;
                    for (var f = a - 8; f < a - 3; f++) if (seen.TryGetValue((side, f), out var s)) before += s.direction;
                    for (var f = a + 3; f < b - 3; f++) if (seen.TryGetValue((side, f), out var s)) during += s.direction;
                    pinch.Add(Vector3.Angle(before, during));
                }
            }
            Debug.Log(string.Format(CultureInfo.InvariantCulture,
                "[RayBench] recorded hands, aim {0}: shake median {1:F2} p90 {2:F2} deg; change from before to during each pinch median {3:F1} max {4:F1} deg",
                aim, Pick(noise, .5f), Pick(noise, .9f), Pick(pinch, .5f), pinch.Max()));
        };
        EditorApplication.update += step;
    }
}
