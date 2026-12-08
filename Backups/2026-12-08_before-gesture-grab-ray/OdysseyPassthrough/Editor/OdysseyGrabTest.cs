using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.XR.Interaction.Toolkit.Interactables;

/// <summary>
/// Play mode test of grabbing with physics objects. Feeds hands into OdysseyHands at camera rate:
/// either the real hands of a recording (hands_replay.csv) or a smoothly moving synthetic one, and
/// measures what the grabbed object does. Results go to the console with the tag [GrabBench].
/// </summary>
public static class OdysseyGrabTest
{
    const float Rate = 30f, Age = 0.035f;

    public static Dictionary<int, List<OdysseyHandTracker.Hand>> Load(string folder)
    {
        var c = CultureInfo.InvariantCulture;
        var result = new Dictionary<int, List<OdysseyHandTracker.Hand>>();
        foreach (var cells in File.ReadAllLines(Path.Combine(folder, "hands_replay.csv")).Skip(1).Select(l => l.Split(',')))
        {
            if (cells.Length < 4) continue;
            var frame = int.Parse(cells[0]);
            if (!result.TryGetValue(frame, out var list)) result[frame] = list = new List<OdysseyHandTracker.Hand>();
            if (cells.Length < 71) continue;
            var hand = new OdysseyHandTracker.Hand { stereo = cells[4] == "1", confidence = float.Parse(cells[5], c), rightScore = float.Parse(cells[6], c) };
            Vector3 At(int i) => new Vector3(float.Parse(cells[i], c), float.Parse(cells[i + 1], c), float.Parse(cells[i + 2], c));
            for (var j = 0; j < OdysseyHandTracker.Joints; j++) hand.joints[j] = At(8 + j * 3);
            for (var at = 71; at + 64 <= cells.Length; at += 64)
            {
                var shape = new Vector3[OdysseyHandTracker.Joints];
                for (var j = 0; j < shape.Length; j++) shape[j] = At(at + 1 + j * 3);
                hand.shapes.Add(shape);
                hand.shapeWeights.Add(float.Parse(cells[at], c));
            }
            list.Add(hand);
        }
        return result;
    }

    // A right hand pinching (or open), for motion tests.
    static OdysseyHandTracker.Hand Synthetic(Vector3 wrist, Quaternion turn, bool pinch, float noise, System.Random random)
    {
        var hand = new OdysseyHandTracker.Hand { rightScore = 1f, stereo = true, confidence = 1f };
        var local = new Vector3[OdysseyHandTracker.Joints];
        float[] xs = { -0.025f, 0f, 0.02f, 0.038f };
        for (var f = 0; f < 4; f++)
        {
            var b = 5 + f * 4;
            local[b] = new Vector3(xs[f], 0.09f, 0);
            local[b + 1] = local[b] + new Vector3(0, 0.035f, 0);
            local[b + 2] = local[b + 1] + new Vector3(0, 0.025f, 0);
            local[b + 3] = local[b + 2] + new Vector3(0, 0.022f, 0);
        }
        local[1] = new Vector3(-0.025f, 0.02f, 0); local[2] = new Vector3(-0.045f, 0.045f, 0.005f);
        local[3] = new Vector3(-0.058f, 0.065f, 0.012f); local[4] = new Vector3(-0.075f, 0.082f, 0.015f);
        if (pinch)
        {
            local[6] = new Vector3(-0.032f, 0.118f, 0.01f); local[7] = new Vector3(-0.04f, 0.125f, 0.024f); local[8] = new Vector3(-0.047f, 0.113f, 0.033f);
            local[4] = local[8] + new Vector3(-0.012f, 0, 0);
        }
        // Tracking noise of the size seen on the real cameras: a few millimetres per joint.
        for (var j = 0; j < local.Length; j++)
            hand.joints[j] = wrist + turn * local[j] + new Vector3(Noise(random), Noise(random), Noise(random)) * noise;
        return hand;
    }

    static float Noise(System.Random r) => (float)(r.NextDouble() + r.NextDouble() + r.NextDouble() - 1.5) * 2f;

    static GameObject Spawn(string kind, Vector3 at)
    {
        GameObject go;
        if (kind == "small cube")
        {
            go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.transform.localScale = Vector3.one * 0.06f;
            var body = go.AddComponent<Rigidbody>();
            body.mass = 0.2f;
            body.interpolation = RigidbodyInterpolation.Interpolate;
            var grab = go.AddComponent<XRGrabInteractable>();
            grab.movementType = XRBaseInteractable.MovementType.VelocityTracking;
            grab.useDynamicAttach = true;
        }
        else
        {
            var source = Object.FindObjectsByType<XRGrabInteractable>(FindObjectsSortMode.None).First(g => g.name == kind);
            go = Object.Instantiate(source.gameObject);
        }
        go.name = "Bench " + kind;
        go.transform.SetPositionAndRotation(at, Quaternion.identity);
        var rb = go.GetComponent<Rigidbody>();
        rb.useGravity = false;       // so it stays put until grabbed
        rb.isKinematic = false;
        rb.linearVelocity = rb.angularVelocity = Vector3.zero;
        return go;
    }

    /// <param name="kind">"small cube", or the name of a grab interactable in the scene to copy.</param>
    public static void Recorded(string folder, string kind, int side)
    {
        var data = Load(folder);
        var passthrough = Object.FindFirstObjectByType<OdysseyPassthrough>();
        var hands = passthrough.GetComponent<OdysseyHands>();
        var camera = passthrough.EyeCamera.transform;
        var head = Matrix4x4.TRS(camera.localPosition, camera.localRotation, Vector3.one);
        var toWorld = camera.parent.localToWorldMatrix * head;

        // Where thumb and index meet during the first recorded pinch.
        var pinchFrame = data[1012].OrderBy(h => side == 0 ? h.joints[9].x : -h.joints[9].x).First();
        var target = toWorld.MultiplyPoint3x4((pinchFrame.joints[4] + pinchFrame.joints[8]) * 0.5f);
        passthrough.handTracking = true;

        GameObject item = null;
        XRGrabInteractable grab = null;
        var start = Time.realtimeSinceStartup;
        int sent = -1, frame = -1;
        var path = new List<(Vector3 p, Quaternion r, bool held)>();
        var releases = new List<float>();
        var grabs = 0;
        var wasHeld = false;
        EditorApplication.CallbackFunction step = null;
        step = () =>
        {
            if (!EditorApplication.isPlaying) { EditorApplication.update -= step; return; }
            if (Time.frameCount == frame) return;
            frame = Time.frameCount;
            var index = 975 + (int)((Time.realtimeSinceStartup - start) * Rate);
            if (index > 1110)
            {
                EditorApplication.update -= step;
                Report(kind + ", recorded " + (side == 0 ? "left" : "right") + " hand", path, releases, grabs);
                if (item != null) Object.Destroy(item);
                return;
            }
            if (index != sent && data.TryGetValue(index, out var list))
            {
                sent = index;
                hands.Submit(list, head, Age);
            }
            // The object appears at the pinch point shortly before each of the three recorded pinches.
            if ((index == 996 || index == 1042 || index == 1087) && (item == null || !grab.isSelected))
            {
                if (item != null) Object.Destroy(item);
                item = Spawn(kind, target);
                grab = item.GetComponent<XRGrabInteractable>();
                wasHeld = false;
            }
            if (item == null) return;
            var held = grab.isSelected;
            if (held && !wasHeld) grabs++;
            path.Add((item.transform.position, item.transform.rotation, held && wasHeld));
            if (!held && wasHeld) releases.Add(item.GetComponent<Rigidbody>().linearVelocity.magnitude);
            wasHeld = held;
        };
        EditorApplication.update += step;
    }

    static void Report(string name, List<(Vector3 p, Quaternion r, bool held)> path, List<float> releases, int grabs)
    {
        var jerk = new List<float>();
        var turn = new List<float>();
        var held = 0;
        for (var i = 2; i < path.Count; i++)
        {
            if (!path[i].held || !path[i - 1].held || !path[i - 2].held) continue;
            held++;
            // The first moments after grabbing are the object settling into the hand.
            if (i > 20 && !path[i - 20].held) continue;
            jerk.Add((path[i].p - 2f * path[i - 1].p + path[i - 2].p).magnitude * 1000f);
            turn.Add(Quaternion.Angle(path[i].r, path[i - 1].r));
        }
        float Pick(List<float> v, float p) => v.Count == 0 ? 0 : v.OrderBy(x => x).ElementAt(Mathf.Min(v.Count - 1, (int)(p * v.Count)));
        Debug.Log(string.Format(CultureInfo.InvariantCulture,
            "[GrabBench] {0}: grabs {1}, held {2} frames; jitter (change of step) median {3:F2} mm p95 {4:F2} mm; rotation per frame median {5:F2} p95 {6:F2} deg; speed at release {7}",
            name, grabs, held, Pick(jerk, .5f), Pick(jerk, .95f), Pick(turn, .5f), Pick(turn, .95f),
            releases.Count == 0 ? "-" : string.Join(" ", releases.Select(r => r.ToString("F2", CultureInfo.InvariantCulture))) + " m/s"));
    }

    /// <summary>Grab, move along a smooth path, hold still, release: lag, steadiness and throw speed.</summary>
    public static void Moving(string kind, float noise)
    {
        var passthrough = Object.FindFirstObjectByType<OdysseyPassthrough>();
        var hands = passthrough.GetComponent<OdysseyHands>();
        var camera = passthrough.EyeCamera.transform;
        var head = Matrix4x4.TRS(camera.localPosition, camera.localRotation, Vector3.one);
        var toWorld = camera.parent.localToWorldMatrix * head;
        var wrist = new Vector3(0.05f, -0.2f, 0.35f);
        var pinch = new Vector3(-0.053f, 0.113f, 0.033f);
        var random = new System.Random(5);

        // 0-0.5 s open, 0.5-1.5 pinch still, 1.5-4.5 side to side, 4.5-5.5 still, 5.5-6 push forward and let go.
        Vector3 Where(float t)
        {
            var p = wrist;
            if (t > 1.5f && t < 4.5f) p.x += 0.15f * Mathf.Sin((t - 1.5f) / 3f * 4f * Mathf.PI);
            if (t > 5.5f) p.z += (t - 5.5f) * 0.5f;    // 0.5 m/s at release
            return p;
        }

        var item = Spawn(kind, toWorld.MultiplyPoint3x4(wrist + pinch));
        var grab = item.GetComponent<XRGrabInteractable>();
        var start = Time.realtimeSinceStartup;
        var sent = -1;
        var frame = -1;
        var offset = Vector3.zero;
        var errors = new List<float>();
        var still = new List<(Vector3 p, Quaternion r, bool held)>();
        var release = -1f;
        var wasHeld = false;
        EditorApplication.CallbackFunction step = null;
        step = () =>
        {
            if (!EditorApplication.isPlaying) { EditorApplication.update -= step; return; }
            if (Time.frameCount == frame) return;
            frame = Time.frameCount;
            var t = Time.realtimeSinceStartup - start;
            var index = (int)(t * Rate);
            if (index != sent && t < 6.6f)
            {
                sent = index;
                var seen = t - Age;   // the camera saw the hand a moment ago
                hands.Submit(new List<OdysseyHandTracker.Hand> { Synthetic(Where(seen), Quaternion.identity, seen > 0.5f && seen < 5.9f, noise, random) }, head, Age);
            }
            var held = grab.isSelected;
            var truth = toWorld.MultiplyPoint3x4(Where(t) + pinch);
            if (held && t > 1.3f && offset == Vector3.zero) offset = item.transform.position - truth;
            if (held && t > 1.6f && t < 4.5f) errors.Add((item.transform.position - truth - offset).magnitude * 1000f);
            if (t > 4.7f && t < 5.5f) still.Add((item.transform.position, item.transform.rotation, held));
            if (!held && wasHeld && release < 0) release = item.GetComponent<Rigidbody>().linearVelocity.magnitude;
            wasHeld = held;
            if (t > 6.7f)
            {
                EditorApplication.update -= step;
                Report(kind + ", synthetic hand held still", still, new List<float>(), 1);
                Debug.Log(string.Format(CultureInfo.InvariantCulture,
                    "[GrabBench] {0}, synthetic side to side: distance behind the true hand mean {1:F0} mm max {2:F0} mm; release speed {3:F2} m/s (hand 0.5)",
                    kind, errors.Count > 0 ? errors.Average() : -1, errors.Count > 0 ? errors.Max() : -1, release));
                Object.Destroy(item);
            }
        };
        EditorApplication.update += step;
    }
}
