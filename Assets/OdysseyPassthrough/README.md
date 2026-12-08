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
| Depth surface | **On by default** (a choice saved under the old name is dropped once). |
| Floor projection | Used when the depth surface is off. `PassthroughScene` has it on. |
| Hands at their own distance | Without depth: draws around each tracked hand at its distance. |
| Real objects hide virtual ones | Off by default; needs the depth surface. |
| Bias | A real surface must be this much nearer to hide something (default 0.03 m). |
| Trim edges | Shrinks the outline of near things (default 0.5 cells of about 1.3 degrees). |
| Hand outline from hand tracking | Hands occlude by their tracked skeleton instead of stereo (default on). |
| Hand occlusion strength | 1 (default): full. Lower: thinner mask, objects must be farther behind. 0: none. |
| Forearm occlusion strength | How much of the depth measured around the forearm is kept (default 0.5). |
| Room occlusion strength | 1 (default): solid. Lower: only nearer, directly measured things (patchier). 0: none. |
| Earlier occlusion method | The previous mask, for comparison. |
| Pointing ray, aim, smoothing, hold, debug vectors, tilt | See *Hands* below. |

Pinch thresholds, hold times and grab radius are on `OdysseyHands` (added at runtime).

## Hands

* Pinch near an object to grab it; point, or just hold the hand out, and pinch to use what the ray hits.
  A fist has no ray.
* **Ray** (`OdysseyHandRay.cs`), in this order: the index finger (base to tip) while pointing, or when
  straight and in line with the hand; otherwise the hand's own axis plus the small angle learned while
  pointing; otherwise held, moving with the arm. Only joints both cameras agree on are used. The
  network's own depth guess is never used for direction: it is what made the ray aim upward.
* While pinching the ray is locked to where it pointed just before, and moves with the arm.
* *Show ray debug vectors*: yellow wrist to index tip, blue out of the palm, magenta forearm
  (**estimated, not tracked**), green final ray, grey the old measure. The label names the source.
* **Pose interpretation** (`OdysseyHandPose.cs`) sits between tracker and gestures: it combines both
  cameras' view of each finger with measured joints and recent frames, and trusts partial views less.
* The detector also looks at an enlarged part of the picture, and tells the second camera where to look
  for a hand the first one has.
* A hand that comes into view with thumb and index already together does not grab: open them once.
* Grabbing follows the palm; the grab point is frozen at the pinch. A palm read back to front for a
  moment is ignored.
* Only the *Default* interaction layer is used, so a pinch cannot teleport you.

## Measured (2026-12-08, third round)

Nothing in this round has been tried while wearing the headset. "Rendered" means hand models drawn
through the two camera models over a real background and run through the real tracker: true poses are
known, but they are not real hands.

| Rendered, 80 cases | Before | Now |
| --- | --- | --- |
| Frames with the hand found | 52 % | 78 % |
| Found hands measured by both cameras | 45 % | 98 % |
| Palm-down pinch found | 50 % | 100 % |
| Pinch recognised / found | 8/9 | 14/15 |
| Fist recognised / found | 4/11 | 13/16 |
| Pointing ray error, median / 90th percentile | 16 / 33 deg | 6 / 24 deg |
| Pointing ray upward bias (palm down) | +9.5 (+17) deg | +2.8 (+5.5) deg |

From the 40 s recording (rules partly tuned on it): gestures unchanged (fist 59/59, open 290/290, pinch
110/116, no false or dropped pinches); ray shake 0.16 degrees median, moves 0.7 median / 6.5 max when
pinching; three of three recorded pinches grab, held-object jitter 95th percentile 3 mm.

Occlusion on the recording: hand covered 99 %; the clear ring around hands at menu distance is gone;
flicker about 6 %. Close behind the hand, 9 % of the margin is hidden (was 6 %). Around the forearm,
cells hiding an object behind the wrist: 3.4 % before, 1.8 % at default, 0.6 % at strength 0.

## Limitations

* A hand seen end-on (wrist tipped so the fingers point away) is still often not found.
* Hands seen side-on give a poorer ray (about 20 to 40 degrees on rendered hands when not pointing).
* A relaxed hand's ray follows the hand, not a drooping fingertip; expect 10 to 20 degrees of
  personal offset until you have pointed once.
* No *point* gesture and no real palm-down pinch is in the recording.
* Long-term yaw drift comes from headset tracking and is not corrected.
* Occlusion: the forearm is not tracked, only estimated; the hand mask trails fast movement slightly.
* One picture distance (depth off) means near objects other than hands have some parallax error.
* The lens refit comes from one recording of one headset (ignored if the factory values differ).
* Hands: about 30 updates per second, 35-55 ms behind. This tracker does not feed `XRHandSubsystem`.
* No colour or depth sensor; cameras run at 30 fps.

## Tools

* Panel > recorder: 40 s diagnostic recording into `Diagnostics/` (stays on this PC).
* `Analysis~/Analyze.cs`: timing, latency, reprojection error and lens fit from a recording.
* `Editor/OdysseyDepthCheck.cs`, `OdysseyHandReplay.cs`, `OdysseyGrabTest.cs`,
  `OdysseyRayTest.cs`, `OdysseyOcclusionTest.cs`, `OdysseyRenderedHands.cs` (grab and recorded ray tests
  need Play mode).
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
