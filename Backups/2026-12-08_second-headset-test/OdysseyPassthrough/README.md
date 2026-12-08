# Odyssey passthrough

Camera passthrough, with experimental depth and hand tracking, for a Samsung Odyssey (Windows Mixed
Reality) running on the Oasis SteamVR driver.

## Use

1. In SteamVR Settings > Camera, the camera must be enabled (restart SteamVR after changing it).
2. Open `Assets/Scenes/PassthroughScene.unity` and press Play.
3. **P** or **right thumbstick click**: passthrough on/off.
4. **C** or **left thumbstick click**: settings panel in front of you.

To add it to another scene, put the `OdysseyPassthrough` component on an empty GameObject and list
the objects to hide under *Hide While Passthrough*. The panel and hand tracker are added at runtime.

## Settings

Panel changes are remembered (PlayerPrefs) and override the scene's values. *Use scene settings*
forgets them. The status lines say which surface is in use and how many saved choices are active.

### Depth surface or floor projection

Two alternative answers to "how far away is this pixel?", which the picture needs to be re-anchored
as you move. **Depth surface** measures it with both cameras and bends a 3D mesh to match; it is the
only way to get occlusion, and can wobble. **Floor projection** assumes it: floor below the horizon,
a sphere at *Picture distance* elsewhere; stable, but stretches things standing on the floor. With
depth on, floor projection does nothing. Rotation is compensated either way; they differ when you move.

| Panel | Effect |
| --- | --- |
| World size / World distance / Camera delay | Calibration. Defaults 1, 1, 13.6 ms. |
| Spatial stabilisation | On: the picture stays where the head was when it was taken. |
| Refined lens calibration | Fitted values in `StreamingAssets/OdysseyPassthrough/calibration.txt`. |
| Depth surface | Off by default. |
| Floor projection | Script default off; `PassthroughScene` has it on. |
| Hands at their own distance | Without depth: draws around each tracked hand at its distance. |
| Real objects hide virtual ones | Off by default; needs the depth surface. |
| Bias | A real surface must be this much nearer to hide something (default 0.03 m). |
| Trim edges | Shrinks the outline of near things (default 0.5 cells of about 1.3 degrees). |
| Hand outline from hand tracking | Hands occlude by their tracked skeleton instead of stereo (default on). |
| Pointing ray, aim, smoothing, hold, certainty, tilt | See *Hands* below. |

Pinch thresholds, hold times and grab radius are on `OdysseyHands` (added at runtime).

## Hands

* Pinch near an object to grab it. Stretch out the index finger to get a ray; pinch to use what it hits.
* The ray (`OdysseyHandRay.cs`) follows one rule: direction wrist to fingertip, smoothed by a fixed
  amount; kept unchanged for *Ray hold* when the finger is bent or hidden; off after that. While
  pinching it is locked to where it pointed just before, and moves with the arm.
* *Aim with the arm* points from the shoulder through the hand: much steadier, less literal.
* A hand that comes into view with thumb and index already together does not grab: open them once.
* Gestures come from the shape each camera's network sees (`OdysseyGestureReader.cs`).
* Grabbing follows the palm; the grab point is frozen at the pinch.
* Only the *Default* interaction layer is used, so a pinch cannot teleport you.

## Measured (2026-12-08)

Nothing changed since the last headset test has been tried while wearing the headset.

Replayed from the 40 s headset recording (rules tuned on the same recording, so optimistic):

* Hand found: 99-100 % of frames in the labelled segments (right hand while fisted was 61 %, fixed by
  keeping tracked hands down to a landmark confidence of 0.3 instead of 0.5).
* Gestures: fist 58/59 (left), open 291/291, pinch left 57/58, right 55/58. Hands resting clasped in
  the lap now read as pinching more often (36 frames).
* Ray: frame-to-frame shake median 0.31 degrees (arm aim 0.08); moves 1.3 degrees median, 7 at most,
  when pinching. The finger direction itself differs by 12 degrees median between the two cameras.
* Occlusion, object 15 cm behind the hand: hand covered 63 -> 99 %, 6 cm margin around it hidden
  28 -> 6 %. Scored against the same skeleton that now builds the mask, so partly circular; the
  overlay on the camera pictures agrees. Lone specks 1.3 -> 0.5 per 1000. Flicker unchanged (about 5 %).
* Drift: frames 23 s apart from nearly the same viewpoint are offset 1.35 degrees (mostly yaw),
  uniformly at all depths: the headset's own tracking. SteamVR to Unity sync moved under 0.25 mm.

Synthetic:

* Ray logic: no movement from flickering confidence; 0.4 s unreadable finger holds still; 1.2 s loss
  turns the ray off without a visible jump.
* Depth smoothing while walking at 0.5 m/s toward a wall: lag 22 mm -> 0.1 mm (depth surface only).

## Limitations

* *Point* with one finger, and hands seen from unusual angles, are unvalidated: the recording has none.
* The finger ray is only as accurate as the finger landmarks (see above); try arm aim if it is not enough.
* Long-term yaw drift comes from headset tracking and is not corrected (it would need visual
  relocalisation from the camera pictures).
* Occlusion: forearms often do not occlude (poorly measured, or seen by one camera only); the hand
  mask trails fast movement slightly; something held in the hand at the hand's distance can show
  through at its edge. Turn *Hand outline* off if worse.
* One picture distance means near objects other than hands have some parallax error.
* The lens refit comes from one recording of one headset (ignored if the factory values differ).
* Hands: about 30 updates per second, 35-55 ms behind. This tracker does not feed `XRHandSubsystem`.
* No colour or depth sensor; cameras run at 30 fps.

## Tools

* Panel > recorder: 40 s diagnostic recording into `Diagnostics/` (stays on this PC).
* `Analysis~/Analyze.cs`: timing, latency, reprojection error and lens fit from a recording.
* `Editor/OdysseyDepthCheck.cs`, `OdysseyHandReplay.cs`, `OdysseyGrabTest.cs`,
  `OdysseyRayTest.cs`, `OdysseyOcclusionTest.cs` (grab and recorded ray tests need Play mode).
* Backups of earlier versions are in `Backups/` at the project root.

## Scale

The first flat mono picture had no stereo depth and put everything 1.5 m away, so near things looked
too large. Use *World size* and *World distance* for the rest. Leave Oasis's **Room View ICD
Adjustment** at the default: it changes the camera world scale and its effect here is untested.

## How it works

    headset cameras -> Oasis -> SteamVR (IVRTrackedCamera) -> PassthroughBridge.exe
                    -> shared memory -> OdysseyPassthrough.cs
                         -> OdysseyPassthrough.shader                       (default)
                         -> OdysseyDepth.compute -> OdysseySurface.shader   (depth surface)
                         -> OdysseyHandTracker.cs -> OdysseyHands.cs        (hands)

* The bridge is a separate process so that no second VR API runs inside the Unity editor.
  Source in `Bridge~/`, rebuild with `Bridge~/build.bat`. It stops when Play mode ends.
* It must register with SteamVR as an *overlay* app. As a *background* app it received no frames.
* It reads the **raw** frames (two 640x480 images side by side, 30 fps). SteamVR's own
  "undistorted" frames arrived at about 7 fps here and are zoomed out 2x.
* Lens model: `GetCameraIntrinsics(Undistorted)` focal and centre, fisheye coefficients from
  property 2073 (doubles), camera-to-head transforms from property 2055.
* Tracking sync: SteamVR's tracking space is related to Unity's by comparing the same head pose in
  both while the head is nearly still. The panel shows when this has happened.
* Depth: for 128x96 view directions, 64 distances are tried by comparing patches of the two fisheye
  images, then filtered, hole filled and smoothed over time.

## Eyes showing different images (fixed 2026-12-08)

The first version gave each eye its own camera. The cameras are 12 cm apart, angled outwards, expose
independently and there was no depth, so the eyes disagreed. The default still gives both eyes the
same camera. With depth on, each eye now sees that one picture on a 3D surface from its own position,
which adds ordinary parallax without mismatched images.

## Troubleshooting

* **Do not edit scripts while in Play mode.** Reloading code with the XR session running preceded one
  crash of both Unity and SteamVR. *Preferences > General > Script Changes While Playing > Recompile
  After Finished Playing* prevents it.
* Black background: check the status line (panel or Inspector). SteamVR must be running with the
  camera enabled.
* Windows only.
