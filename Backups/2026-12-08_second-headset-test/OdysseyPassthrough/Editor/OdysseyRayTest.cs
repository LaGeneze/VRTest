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

    public static string Scripted()
    {
        var settings = new OdysseyHandRay.Settings { aim = OdysseyHandRay.Aim.IndexFinger, smoothing = 0.12f, grace = 0.6f, minConfidence = 0.12f };
        var random = new System.Random(3);
        var report = new StringBuilder();
        const float step = 1f / 90f;
        var c = CultureInfo.InvariantCulture;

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
        OdysseyHandRay.Input Hand(float finger = 0, float straight = 0.97f, float confidence = 0.8f, bool tracked = true, bool closing = false, bool pinching = false, float arm = 0) =>
            new OdysseyHandRay.Input
            {
                tracked = tracked, straightness = straight, confidence = confidence, closing = closing, pinching = pinching,
                finger = Turned(finger), arm = Turned(arm), knuckle = Vector3.zero
            };
        float Range(List<(bool on, float angle, float step)> r, float from, float to) =>
            r.Skip((int)(from / step)).Take((int)((to - from) / step)).Max(x => x.angle);
        int Off(List<(bool on, float angle, float step)> r, float from, float to) =>
            r.Skip((int)(from / step)).Take((int)((to - from) / step)).Count(x => !x.on);

        var run = Run(3f, t => Hand(confidence: t % 0.1f < 0.05f ? 0.14f : 0.08f, straight: 0.82f + (t % 0.07f < 0.035f ? 0.07f : 0f)));
        report.AppendLine(string.Format(c, "confidence and straightness flickering around their limits: ray off {0} frames, moved at most {1:F1} deg", Off(run, 0.1f, 3f), Range(run, 0.1f, 3f)));

        run = Run(3f, t => t < 1f ? Hand() : t < 1.4f ? Hand(finger: 40, confidence: 0.01f) : Hand());
        report.AppendLine(string.Format(c, "finger unreadable for 0.4 s (reads 40 deg off): ray off {0} frames, moved at most {1:F1} deg", Off(run, 0.1f, 3f), Range(run, 0.1f, 3f)));

        run = Run(3f, t => t < 1f ? Hand() : t < 2.2f ? Hand(tracked: false) : Hand(finger: 25));
        report.AppendLine(string.Format(c, "hand lost 1.2 s, back 25 deg elsewhere: ray off {0} frames during the loss, largest step between shown frames {1:F1} deg, ends at {2:F1} deg",
            Off(run, 1f, 2.2f), run.Max(x => x.step), run.Last().angle));

        run = Run(3f, t => t < 1f ? Hand() : t < 1.3f ? Hand(tracked: false) : Hand(finger: 25));
        report.AppendLine(string.Format(c, "hand lost 0.3 s, back 25 deg elsewhere: ray off {0} frames, largest step {1:F1} deg per frame", Off(run, 0.1f, 3f), run.Max(x => x.step)));

        // The finger bends 55 degrees as it pinches, noticed 0.1 s after it starts.
        run = Run(3f, t =>
        {
            var bend = Mathf.Clamp01((t - 1f) / 0.2f) - Mathf.Clamp01((t - 2f) / 0.2f);
            return Hand(finger: 55 * bend, straight: 0.97f - 0.4f * bend, closing: t > 1.1f && t < 2.1f, pinching: t > 1.15f && t < 2.1f);
        });
        report.AppendLine(string.Format(c, "pinch with the finger bending 55 deg: ray moved at most {0:F1} deg while pinching, {1:F1} deg over the whole click", Range(run, 1.2f, 2f), Range(run, 0.9f, 3f)));

        run = Run(3f, t => Hand(closing: t > 1f, pinching: t > 1f, straight: t > 1f ? 0.5f : 0.97f, arm: Mathf.Clamp(t - 1.5f, 0, 1) * 20f));
        report.AppendLine(string.Format(c, "arm swung 20 deg while pinching (dragging): ray ends at {0:F1} deg", run.Last().angle));

        run = Run(6f, t => Hand(finger: (float)(random.NextDouble() - 0.5) * 6f));
        report.AppendLine(string.Format(c, "finger direction noisy by +-3 deg: ray stays within {0:F2} deg", Range(run, 0.5f, 6f)));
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
