using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Turns the tracked shape of one hand into Pinch / Open / Fist / Point, one camera update at a time.
/// Kept apart from the scene so it can be checked against recordings.
///
/// The finger shapes the network reports for each camera are used rather than the triangulated
/// joints: from a single viewpoint the fingers are often hidden behind each other, and mixing the two
/// cameras joint by joint then reports touching fingertips as apart. A pinch counts if either camera
/// clearly sees the tips together.
/// </summary>
public sealed class OdysseyGestureReader
{
    public struct Settings
    {
        public float pinchStart, pinchRelease, pinchHoldMs, releaseHoldMs, straightAbove, curledBelow;
    }

    const float MinViewWeight = 0.1f;
    /// <summary>A new pinch needs the landmarks this trustworthy; one already held does not.</summary>
    const float MinPresenceToPinch = 0.5f;
    /// <summary>How much easier it is to stay in a gesture than to enter it.</summary>
    const float Stay = 0.04f;

    public OdysseyHands.Gesture Gesture { get; private set; }
    public bool Pinching { get; private set; }
    /// <summary>Thumb to index tip distance relative to palm length (about 9 cm).</summary>
    public float PinchDistance { get; private set; }
    /// <summary>Index finger, 1 = straight.</summary>
    public float IndexStraightness { get; private set; }

    readonly float[] fingers = new float[4];
    float changeSince = -1f;
    bool seenApart;
    OdysseyHands.Gesture shape, candidate;
    int candidateCount;

    /// <summary>The hand has just (re)appeared.</summary>
    public void Reset()
    {
        Pinching = seenApart = false;
        changeSince = -1f;
        candidateCount = 0;
        Gesture = shape = candidate = OdysseyHands.Gesture.None;
    }

    /// <summary>Lets go without forgetting what has been seen (hand out of sight).</summary>
    public void Drop()
    {
        Pinching = false;
        changeSince = -1f;
    }

    /// <param name="joints">Triangulated joints, used when no per-camera shapes are given.</param>
    public void Update(Vector3[] joints, List<Vector3[]> shapes, List<float> weights, float presence, float now, in Settings settings)
    {
        var pinch = float.MaxValue;
        for (var f = 0; f < 4; f++) fingers[f] = 0;
        var total = 0f;

        if (shapes != null && shapes.Count > 0)
        {
            var anyGood = false;
            foreach (var w in weights) anyGood |= w >= MinViewWeight;
            for (var v = 0; v < shapes.Count; v++)
            {
                var w = Mathf.Max(weights[v], 1e-3f);
                for (var f = 0; f < 4; f++) fingers[f] += w * Straightness(shapes[v], f + 1);
                total += w;
                // A camera that barely sees the hand must not be able to start a pinch on its own.
                if (!anyGood || weights[v] >= MinViewWeight) pinch = Mathf.Min(pinch, Gap(shapes[v]));
            }
            for (var f = 0; f < 4; f++) fingers[f] /= total;
        }
        else
        {
            for (var f = 0; f < 4; f++) fingers[f] = Straightness(joints, f + 1);
            pinch = Gap(joints);
        }

        var mean = (fingers[0] + fingers[1] + fingers[2] + fingers[3]) * 0.25f;
        var index = fingers[0];
        IndexStraightness = index;
        PinchDistance = pinch;

        // A fist also brings thumb and index together; it must not start a pinch. Once pinching,
        // closing the other fingers more tightly keeps hold.
        var wasFist = shape == OdysseyHands.Gesture.Fist ? Stay : 0f;
        var fist = mean < settings.curledBelow - 0.02f + wasFist && index < settings.curledBelow + 0.02f + wasFist;
        var release = Mathf.Max(settings.pinchRelease, settings.pinchStart + 0.05f);
        // A hand that is plainly spread open lets go, even if one camera still sees the tips overlap.
        var spread = pinch > 0.5f && index > 0.93f && mean > 0.9f;
        if (pinch > settings.pinchStart + 0.1f || spread) seenApart = true;

        var wanted = Pinching
            ? pinch < release && !spread
            : pinch < settings.pinchStart && !fist && !spread && seenApart && presence >= MinPresenceToPinch;
        // seenApart: a hand that appears with its fingers already together (resting, clasped, coming
        // into view) does not grab; open the fingers once first.

        if (wanted == Pinching) changeSince = -1f;
        else
        {
            if (changeSince < 0f) changeSince = now;
            if (now - changeSince >= (wanted ? settings.pinchHoldMs : settings.releaseHoldMs) * 0.001f - 0.001f)
            {
                Pinching = wanted;
                changeSince = -1f;
            }
        }

        // Pointing is about the index finger compared with the others, not about absolute values: seen
        // from behind or edge on, curled fingers often read as only half curled.
        var easier = shape == OdysseyHands.Gesture.Point ? Stay : 0f;
        var folded = 0;
        for (var f = 1; f < 4; f++)
            if (fingers[f] < settings.curledBelow + 0.1f + easier || fingers[f] < index - 0.13f + easier) folded++;
        var point = index > settings.straightAbove - 0.02f - easier && folded >= 2 &&
                    (fingers[1] + fingers[2] + fingers[3]) / 3f < index - 0.1f + easier;

        var spreadOut = shape == OdysseyHands.Gesture.Open ? Stay : 0f;
        var straight = 0;
        var curled = 0;
        for (var f = 0; f < 4; f++)
        {
            if (fingers[f] > settings.straightAbove - 0.02f - spreadOut) straight++;
            if (fingers[f] < settings.curledBelow - 0.02f - spreadOut) curled++;
        }

        var seen = fist ? OdysseyHands.Gesture.Fist
            : point ? OdysseyHands.Gesture.Point
            : straight >= 3 && curled == 0 ? OdysseyHands.Gesture.Open
            : OdysseyHands.Gesture.None;
        // A change must be seen twice in a row, so that one odd camera frame does not flip the gesture.
        if (seen == shape) candidateCount = 0;
        else
        {
            candidateCount = seen == candidate ? candidateCount + 1 : 1;
            candidate = seen;
            if (candidateCount >= 2)
            {
                shape = seen;
                candidateCount = 0;
            }
        }
        Gesture = Pinching ? OdysseyHands.Gesture.Pinch : shape;
    }

    static float Gap(Vector3[] j) => Vector3.Distance(j[4], j[8]) / Mathf.Max(Vector3.Distance(j[0], j[9]), 0.04f);

    // Distance from base to tip over the length along the finger: 1 when straight.
    static float Straightness(Vector3[] j, int finger)
    {
        var b = 1 + finger * 4;
        var length = Vector3.Distance(j[b], j[b + 1]) + Vector3.Distance(j[b + 1], j[b + 2]) + Vector3.Distance(j[b + 2], j[b + 3]);
        return Vector3.Distance(j[b], j[b + 3]) / Mathf.Max(length, 0.01f);
    }
}
