# VRTest handoff

State as of 2026-12-08. Details, settings and measurements are in
[Assets/OdysseyPassthrough/README.md](Assets/OdysseyPassthrough/README.md).

## What this is

Camera passthrough and experimental optical hand tracking for a **Samsung Odyssey** (Windows Mixed
Reality) running on the **Oasis** SteamVR driver, built into the Unity VR template project.

Goal: use virtual menus naturally. Lower a hand, palm to the floor, pinch, without having to turn the
hand toward the cameras.

## Setup

* Windows, Unity **6000.3.24f1**, URP 17.3, OpenXR 1.17.1 with SteamVR as the runtime (MultiPass).
* XR Interaction Toolkit 3.5.1, XR Hands 1.8.1, Inference Engine 2.6.1 (restored from `Packages/`).
* SteamVR > Settings > Camera: enable the camera, then restart SteamVR.
* Open `Assets/Scenes/PassthroughScene.unity` and press Play.
* **P** / right stick click: passthrough on/off. **C** / left stick click: settings panel.

## Where things are (`Assets/OdysseyPassthrough/`)

| File | Role |
| --- | --- |
| `OdysseyPassthrough.cs`, `.shader` | Camera stream, reprojection, which surface is drawn |
| `Bridge~/`, `StreamingAssets/OdysseyPassthrough/` | Separate process reading SteamVR's cameras; its exe and the lens refit |
| `OdysseyDepth.cs`, `Resources/OdysseyDepth.compute`, `OdysseySurface.shader` | Stereo depth and occlusion |
| `OdysseyHandTracker*.cs`, `Hands/Resources/` | BlazeHand detector and landmarks, stereo triangulation |
| `OdysseyHandPose.cs` | Interprets the whole hand when some of it is unreliable |
| `OdysseyGestureReader.cs` | Pinch, open, fist, point |
| `OdysseyHandRay.cs` | Pointing ray |
| `OdysseyHands.cs` | Ties it together and drives the XR interactors |
| `OdysseyPanel.cs` | In-headset settings, saved in PlayerPrefs |

## Current state

Working and tried in the headset in earlier rounds: stereo passthrough, world-locked reprojection,
scale calibration, hand tracking, grabbing.

**Changed since the last headset test, and not yet tried in the headset:**

* Pointing ray rebuilt (it aimed upward); debug vectors in the panel.
* Palm-down detection and the pose interpretation layer.
* Occlusion: ring around hands removed; hand, forearm and room strength sliders; earlier method
  kept behind a switch.
* Depth surface on by default.
* A held object no longer jumps when the palm is read back to front for a moment.
* The ray now shows whenever a hand is tracked and not a fist.

## Next: headset check

1. Panel > *Show ray debug vectors*, point forward: the green line should follow the finger.
2. Hand low, palm to the floor, pinch a menu button.
3. *Real objects hide virtual ones* on: look at hand and forearm in front of a menu.

A 40 s recording (panel > *Record 40 s test*) with palm-down pinches, pointing and rotated pinches
would let recognition be tuned on real examples. None of these are in the existing recording.

## Known weaknesses

* A hand seen end-on (fingers pointing away from you) is often not found.
* Side-on hands give a poor ray (about 20 to 40 degrees off on rendered hands).
* A relaxed hand's ray can be 10 to 20 degrees off.
* The forearm is estimated, not tracked.
* Slow yaw drift comes from headset tracking. Low priority.

## Learned the hard way

* **Do not edit scripts while Unity is in Play mode.** It preceded a crash of Unity and SteamVR.
* **Never take a direction from the hand network's own depth.** It is a guess from one picture and
  made the ray aim 10 to 30 degrees too high. Use joints that both cameras agree on (`Hand.measured`).
* The bridge must register with SteamVR as an *overlay* app, or it gets no frames.
* Leave Oasis's *Room View ICD Adjustment* at its default.

## Working preferences

* Measure before assuming; keep recorded, synthetic and headset results clearly apart.
* Stable, predictable behaviour over adaptive or ambitious systems.
* Keep a fallback when replacing something that works. Spatial reprojection and occlusion were
  well received: change them carefully.

## Testing without the headset (`Editor/`)

| Tool | Needs |
| --- | --- |
| `OdysseyRayTest.Scripted()` | nothing |
| `OdysseyRenderedHands.Run/Score/Rays` | a recording (for the background picture and camera model) |
| `OdysseyHandReplay`, `OdysseyOcclusionTest`, `OdysseyGrabTest.Gestures` | a recording |
| `OdysseyGrabTest`, `OdysseyRayTest.Recorded` | a recording and Play mode |

The tools carry frame numbers and labels from one particular recording; adjust them for a new one.

## Not in this repository

* `Diagnostics/`: headset camera recordings (hundreds of MB, pictures of the room).
* `Backups/`: copies made before the project was under git, including the last headset-tested version.
* `Library/`, `Temp/`, `Logs/`, `UserSettings/`, solution and project files: Unity regenerates them.
