using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Turns the interpreted shape of one hand (<see cref="OdysseyHandPose"/>) into Pinch / Open / Fist /
/// Point, one camera update at a time. Kept apart from the scene so it can be checked against
/// recordings.
/// </summary>
public sealed class OdysseyGestureReader
{
    public struct Settings
    {
        public float pinchStart, pinchRelease, pinchHoldMs, releaseHoldMs, straightAbove, curledBelow;
    }

    /// <summary>
    /// A fist has even the index tip drawn in and the other three in the palm. (A pinch reaches the
    /// index out to the thumb, whatever the other fingers do.)
    /// </summary>
    const float FistIndexReach = 1.25f, FistReach = 1.18f;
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

    /// <summary>What the pose was read from: how much was measured and how far to trust it.</summary>
    public readonly OdysseyHandPose Pose = new OdysseyHandPose();
    float changeSince = -1f;
    bool seenApart;
    OdysseyHands.Gesture shape, candidate;
    int candidateCount;

    /// <summary>The hand has just (re)appeared.</summary>
    public void Reset()
    {
        Pose.Reset();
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

    public void Update(OdysseyHandTracker.Hand hand, float now, in Settings settings) =>
        Update(hand.joints, hand.shapes, hand.shapeWeights, hand.presence, now, settings, hand.measured);

    /// <param name="joints">Triangulated joints.</param>
    /// <param name="measured">Bit per joint that both cameras agree on.</param>
    public void Update(Vector3[] joints, List<Vector3[]> shapes, List<float> weights, float presence, float now, in Settings settings, int measured = 0)
    {
        Pose.Update(joints, shapes, weights, measured, presence);
        var fingers = Pose.Straight;
        var pinch = Pose.PinchGap;

        var mean = (fingers[0] + fingers[1] + fingers[2] + fingers[3]) * 0.25f;
        var index = fingers[0];
        IndexStraightness = index;
        PinchDistance = pinch;

        // A fist also brings thumb and index together; it must not start a pinch. Once pinching,
        // closing the other fingers more tightly keeps hold.
        var wasFist = shape == OdysseyHands.Gesture.Fist ? Stay : 0f;
        var others = (Pose.Reach[1] + Pose.Reach[2] + Pose.Reach[3]) / 3f;
        var fist = mean < settings.curledBelow - 0.02f + wasFist && index < settings.curledBelow + 0.02f + wasFist ||
                   Pose.Reach[0] < FistIndexReach + wasFist && others < FistReach + wasFist;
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
}
