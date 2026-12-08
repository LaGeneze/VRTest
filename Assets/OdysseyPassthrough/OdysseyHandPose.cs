using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Interprets one hand as a whole, between the tracker and the gesture rules.
///
/// Per finger it combines what is known: the shape each camera's network sees (always complete, but
/// partly guessed) and, only for joints both cameras agree on, the triangulated measurement. A finger
/// that was not measured and that the cameras disagree about is carried over from the previous update
/// rather than believed at once. Nothing is made up: <see cref="Observed"/> says how much of each
/// finger was really measured, and <see cref="Certainty"/> drops with it.
/// </summary>
public sealed class OdysseyHandPose
{
    /// <summary>Base to tip over the length along the finger: 1 when straight. Index, middle, ring, little.</summary>
    public readonly float[] Straight = new float[4];
    /// <summary>Fingertip distance from the wrist in palm lengths: about 1.8 stretched, below 1.1 in the palm.</summary>
    public readonly float[] Reach = new float[4];
    /// <summary>Share of each finger's joints that both cameras measured, 0..1.</summary>
    public readonly float[] Observed = new float[4];
    /// <summary>Thumb to index tip distance in palm lengths.</summary>
    public float PinchGap { get; private set; }
    /// <summary>How much to trust all this, 0..1.</summary>
    public float Certainty { get; private set; }

    const float MinViewWeight = 0.1f;
    bool started;

    public void Reset() => started = false;

    public void Update(Vector3[] joints, List<Vector3[]> shapes, List<float> weights, int measured, float presence)
    {
        var views = shapes != null ? shapes.Count : 0;
        var anyGood = false;
        var best = 0f;
        for (var v = 0; v < views; v++)
        {
            anyGood |= weights[v] >= MinViewWeight;
            best = Mathf.Max(best, weights[v]);
        }

        var observed = 0f;
        for (var f = 0; f < 4; f++)
        {
            var b = 5 + f * 4;
            var seen = 0;
            for (var j = 0; j < 4; j++)
                if ((measured & (1 << (b + j))) != 0) seen++;
            Observed[f] = seen / 4f;
            observed += Observed[f] * 0.25f;

            float straight = 0, reach = 0, total = 0, low = 1, high = 0;
            for (var v = 0; v < views; v++)
            {
                var w = Mathf.Max(weights[v], 1e-3f);
                var s = Straightness(shapes[v], b);
                straight += w * s;
                reach += w * ReachOf(shapes[v], b + 3);
                total += w;
                low = Mathf.Min(low, s);
                high = Mathf.Max(high, s);
            }
            var whole = seen == 4 && (measured & 1) != 0;
            if (total > 0)
            {
                straight /= total;
                reach /= total;
                // A fully measured finger counts as much as the networks' impression of it.
                if (whole)
                {
                    straight = (straight + Straightness(joints, b)) * 0.5f;
                    reach = (reach + Mathf.Min(ReachOf(joints, b + 3), 2.1f)) * 0.5f;
                }
            }
            else
            {
                straight = Straightness(joints, b);
                reach = ReachOf(joints, b + 3);
            }

            // Believe a clear view at once; ease into a doubtful one.
            var doubtful = views > 0 && !whole && (high - low > 0.2f || best < MinViewWeight);
            var trust = !started ? 1f : doubtful ? 0.35f : 1f;
            Straight[f] = Mathf.Lerp(Straight[f], straight, trust);
            Reach[f] = Mathf.Lerp(Reach[f], reach, trust);
        }

        // A pinch counts if any view that sees the hand properly, or both cameras together, find the
        // tips together.
        var gap = float.MaxValue;
        for (var v = 0; v < views; v++)
            if (!anyGood || weights[v] >= MinViewWeight) gap = Mathf.Min(gap, Gap(shapes[v]));
        if (views == 0) gap = Gap(joints);
        else if ((measured & 1) != 0 && (measured & (1 << 4)) != 0 && (measured & (1 << 8)) != 0)
            gap = Mathf.Min(gap, Gap(joints));
        PinchGap = gap;

        Certainty = presence * (views == 0 ? 1f : 0.6f + 0.4f * observed);
        started = true;
    }

    static float Palm(Vector3[] j) => Mathf.Max(Vector3.Distance(j[0], j[9]), 0.04f);
    static float Gap(Vector3[] j) => Vector3.Distance(j[4], j[8]) / Palm(j);
    static float ReachOf(Vector3[] j, int tip) => Vector3.Distance(j[0], j[tip]) / Palm(j);

    static float Straightness(Vector3[] j, int b)
    {
        var length = Vector3.Distance(j[b], j[b + 1]) + Vector3.Distance(j[b + 1], j[b + 2]) + Vector3.Distance(j[b + 2], j[b + 3]);
        return Vector3.Distance(j[b], j[b + 3]) / Mathf.Max(length, 0.01f);
    }
}
