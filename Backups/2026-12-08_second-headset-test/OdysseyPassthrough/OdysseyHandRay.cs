using UnityEngine;

/// <summary>
/// Where one hand's pointing ray goes. Deliberately simple, so that it behaves the same way every time:
///
///   pointing   the index finger is stretched out and well seen: follow it, with fixed smoothing
///   holding    it is not (bent, hidden, hand lost for a moment): keep the last direction
///   pinching   direction fixed where it was just before the fingers closed; moving the whole arm
///              still moves it, bending fingers or turning the wrist does not
///   off        holding for longer than the grace period: no ray
///
/// It never switches between ways of measuring the direction, and every change goes through the same
/// smoothing, so coming back from a dropout cannot make it jump. Works in tracking space.
/// </summary>
public sealed class OdysseyHandRay
{
    public enum Aim
    {
        /// <summary>Along the hand to the index finger tip.</summary>
        IndexFinger,
        /// <summary>From an estimated shoulder through the base of the index finger. Much steadier.</summary>
        Arm
    }

    public struct Settings
    {
        public Aim aim;
        public float smoothing;        // seconds, time constant
        public float grace;            // seconds without a usable finger before the ray goes away
        public float minConfidence;    // how well a camera must see the finger to start following it
    }

    /// <summary>What the tracker currently knows about the hand.</summary>
    public struct Input
    {
        public bool tracked, pinching, closing;
        public float straightness;     // index finger, 1 = straight
        public float confidence;       // how well the finger is seen, 0..1
        public Vector3 finger;         // unit, from the cameras
        public Vector3 arm;            // unit, shoulder to knuckle
        public Vector3 knuckle;        // ray origin
    }

    const float Extended = 0.86f, Bent = 0.78f;
    const float LookBack = 0.15f;      // the finger has already started to bend when a pinch is noticed
    const float ReleaseHold = 0.15f;
    const int History = 64;

    public bool Available { get; private set; }
    public bool Locked { get; private set; }
    public Vector3 Origin { get; private set; }
    public Vector3 Direction { get; private set; } = Vector3.forward;

    readonly (float time, Vector3 direction, Vector3 arm)[] history = new (float, Vector3, Vector3)[History];
    int count;
    bool following;
    float lastGood = -10f, releasedAt = -10f;
    Vector3 held = Vector3.forward, lockedDirection, lockedArm;

    public void Reset()
    {
        Available = Locked = following = false;
        lastGood = releasedAt = -10f;
        count = 0;
    }

    public void Update(float now, float dt, in Input input, in Settings settings)
    {
        if (!input.tracked)
        {
            following = false;
            if (now - lastGood > settings.grace && !input.pinching) Reset();
            return;
        }

        var wantLock = Available && (input.pinching || input.closing);
        if (wantLock && !Locked)
        {
            var before = At(now - LookBack);
            lockedDirection = before.direction;
            lockedArm = before.arm;
            Locked = true;
        }
        if (Locked)
        {
            if (wantLock) releasedAt = now;
            else if (now - releasedAt > ReleaseHold)
            {
                Locked = false;
                held = Direction;
            }
        }

        Vector3 target;
        if (Locked)
        {
            target = Quaternion.FromToRotation(lockedArm, input.arm) * lockedDirection;
            lastGood = now;
        }
        else
        {
            // Separate limits for starting and stopping, so that small fluctuations change nothing.
            var usable = settings.aim == Aim.Arm
                ? input.straightness > (following ? Bent : Extended)
                : input.straightness > (following ? Bent : Extended) &&
                  input.confidence > (following ? settings.minConfidence * 0.5f : settings.minConfidence);
            if (usable)
            {
                target = settings.aim == Aim.Arm ? input.arm : input.finger;
                lastGood = now;
            }
            else
            {
                // Just lost: go back to where it pointed before the finger started to change.
                if (following) held = At(now - LookBack).direction;
                target = held;
            }
            following = usable;
            if (usable) held = target;
        }

        var fresh = !Available;
        Available = now - lastGood <= settings.grace;
        if (!Available)
        {
            Locked = following = false;
            count = 0;
            return;
        }

        if (fresh)
        {
            Direction = target;
            Origin = input.knuckle;
            count = 0;
        }
        else
        {
            Direction = Vector3.Slerp(Direction, target, 1f - Mathf.Exp(-dt / Mathf.Max(settings.smoothing, 0.001f))).normalized;
            Origin = Vector3.Lerp(Origin, input.knuckle, 1f - Mathf.Exp(-dt / 0.04f));
        }
        history[count++ % History] = (now, Direction, input.arm);
    }

    // The newest remembered state that is at least as old as the given time (else the oldest).
    (float time, Vector3 direction, Vector3 arm) At(float time)
    {
        var oldest = (time, Direction, Vector3.forward);
        for (var back = 1; back <= Mathf.Min(count, History); back++)
        {
            var sample = history[(count - back) % History];
            oldest = sample;
            if (sample.time <= time) break;
        }
        return oldest;
    }
}
