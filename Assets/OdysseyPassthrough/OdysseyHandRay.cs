using UnityEngine;

/// <summary>
/// Where one hand's pointing ray goes. Only joints that both cameras agree on give a direction: the
/// network's own idea of depth is a guess (it made the ray point upward) and is never used here.
///
///   Finger   pointing, and the index measured: from its base to its tip. A straight index in an
///            open hand counts too, but not one drooping away from the hand as it does before a pinch
///   Palm     otherwise, palm measured: the hand's own axis, turned by the small angle there was
///            between palm and finger while the finger could be measured
///   Held     neither: keep the last direction, moved only by the movement of the arm
///
/// A source must be there for a moment before it takes over and gone for a moment before it is
/// dropped, and every change goes through the same smoothing. While pinching, the direction is fixed
/// where it was just before the fingers closed; moving the whole arm still moves it. A fist has no
/// ray. Works in tracking space.
/// </summary>
public sealed class OdysseyHandRay
{
    public enum Aim
    {
        /// <summary>Where the index finger points.</summary>
        IndexFinger,
        /// <summary>From an estimated shoulder through the base of the index finger. Much steadier.</summary>
        Arm
    }

    public enum Source { None, Finger, Palm, Held }

    public struct Settings
    {
        public Aim aim;
        public float smoothing;        // seconds, time constant
        public float grace;            // seconds without a hand (or with a fist) before the ray goes away
    }

    /// <summary>What the tracker currently knows about the hand.</summary>
    public struct Input
    {
        public bool tracked, pinching, closing, fist;
        public bool pointing;          // index out, other fingers curled
        public Vector3[] joints;       // 21, unfiltered
        public int measured;           // bit per joint: both cameras agree on it
        public float straightness;     // index finger, 1 = straight
        public Vector3 arm;            // unit, shoulder to knuckle
        public Vector3 knuckle;        // ray origin
    }

    const float Extended = 0.86f, Bent = 0.78f;
    const float TakeOver = 0.08f, LetGo = 0.2f;    // seconds before a source is used or given up
    const float MaxOffset = 25f;                   // degrees between palm axis and pointing, at most
    const float Aligned = 18f, StillAligned = 23f; // without the pointing gesture: finger against hand, degrees
    const float LookBack = 0.15f;                  // the finger has already started to bend when a pinch is noticed
    const float ReleaseHold = 0.15f;
    const int History = 64;

    public bool Available { get; private set; }
    public bool Locked { get; private set; }
    public Source From { get; private set; }
    public Vector3 Origin { get; private set; }
    public Vector3 Direction { get; private set; } = Vector3.forward;

    readonly (float time, Vector3 direction, Vector3 arm)[] history = new (float, Vector3, Vector3)[History];
    int count;
    float lastGood = -10f, releasedAt = -10f;
    float fingerSince = -1f, fingerLast = -10f, palmLast = -10f;
    Vector3 held = Vector3.forward, heldArm, lockedDirection, lockedArm;
    // Where this hand points compared with its palm. Learned while the finger is measured, and kept.
    Vector3 offset = Vector3.forward;

    public void Reset()
    {
        Available = Locked = false;
        From = Source.None;
        lastGood = releasedAt = fingerLast = palmLast = -10f;
        fingerSince = -1f;
        count = 0;
    }

    static bool Has(int mask, int joint) => (mask & (1 << joint)) != 0;

    public static bool PalmMeasured(int measured) => Has(measured, 0) && Has(measured, 5) && Has(measured, 9) && Has(measured, 17);

    /// <summary>A frame fixed to the hand: forward along it, up out of one of its faces.</summary>
    static bool PalmFrame(Vector3[] j, out Quaternion frame)
    {
        // Wrist to knuckle alone is not enough: the wrist is the joint the cameras place worst, and with
        // the palm down that tipped the line upward. The base of the index finger corrects it.
        var forward = (j[9] - j[0]).normalized;
        var root = (j[6] - j[5]).normalized;
        if (Vector3.Angle(forward, root) < 50f) forward = (forward + root).normalized;
        var up = Vector3.Cross(j[17] - j[5], forward);
        frame = Quaternion.identity;
        if (forward.sqrMagnitude < 0.5f || up.sqrMagnitude < 1e-8f) return false;
        frame = Quaternion.LookRotation(forward, up);
        return true;
    }

    // The index finger from base to tip, if it was really measured and is a possible finger.
    bool Finger(in Input input, out Vector3 direction)
    {
        direction = Vector3.zero;
        if (!Has(input.measured, 5) || !Has(input.measured, 8)) return false;
        if (input.straightness <= (From == Source.Finger ? Bent : Extended)) return false;
        var d = input.joints[8] - input.joints[5];
        var length = d.magnitude;
        if (length < 0.045f || length > 0.12f) return false;
        var away = Vector3.Angle(d, input.joints[9] - input.joints[0]);
        if (away > (input.pointing ? 80f : From == Source.Finger ? StillAligned : Aligned)) return false;
        direction = d / length;
        return true;
    }

    public void Update(float now, float dt, in Input input, in Settings settings)
    {
        if (!input.tracked || input.fist && !input.pinching && !input.closing)
        {
            fingerSince = -1f;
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
                heldArm = input.arm;
            }
        }

        Vector3 target;
        if (Locked) target = Quaternion.FromToRotation(lockedArm, input.arm) * lockedDirection;
        else if (settings.aim == Aim.Arm) target = input.arm;
        else target = Measure(now, dt, input);
        lastGood = now;

        var fresh = !Available;
        Available = true;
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

    Vector3 Measure(float now, float dt, in Input input)
    {
        var finger = Finger(input, out var along);
        var palm = PalmFrame(input.joints, out var frame);
        var measured = palm && PalmMeasured(input.measured);

        if (finger)
        {
            if (fingerSince < 0f) fingerSince = now;
            fingerLast = now;
        }
        else fingerSince = -1f;
        if (measured) palmLast = now;

        var useFinger = finger && (From == Source.Finger || From == Source.None || now - fingerSince >= TakeOver);
        if (useFinger)
        {
            From = Source.Finger;
            if (measured)
            {
                var seen = Quaternion.Inverse(frame) * along;
                var learned = Vector3.Slerp(offset, seen, 1f - Mathf.Exp(-dt / 0.5f));
                offset = Vector3.RotateTowards(Vector3.forward, learned, MaxOffset * Mathf.Deg2Rad, 0f).normalized;
            }
            held = along;
            heldArm = input.arm;
            return along;
        }
        // The finger was there a moment ago: wait before looking for another source.
        if (From == Source.Finger && now - fingerLast < LetGo) return Quaternion.FromToRotation(heldArm, input.arm) * held;

        if (measured)
        {
            From = Source.Palm;
            held = frame * offset;
            heldArm = input.arm;
            return held;
        }
        // Nothing measured yet since the ray appeared: the best guess there is, from the unmeasured hand.
        if (From == Source.None && palm)
        {
            held = frame * offset;
            heldArm = input.arm;
        }
        if (From == Source.None || now - Mathf.Max(palmLast, fingerLast) >= LetGo) From = Source.Held;
        return Quaternion.FromToRotation(heldArm, input.arm) * held;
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
