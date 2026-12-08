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

| Setting (panel or Inspector) | Effect |
| --- | --- |
| World size | Magnifies or shrinks the real world about the forward axis. Default 1. Saved. |
| World distance | Moves the real world nearer or farther in stereo depth. Default 1. Saved. |
| Camera delay | How much older the picture is than its timestamp. Default 13.6 ms (measured). Saved. |
| Spatial stabilisation | On: the picture stays where the head was when it was taken. Off: glued to your head. |
| Refined lens calibration | The fitted lens values in `StreamingAssets/OdysseyPassthrough/calibration.txt`. Off: factory values. |
| Depth surface | Off by default. On: draws the picture on a measured 3D surface, which bends it. |
| Hands at their own distance | Draws the area around each tracked hand at the hand's distance. |
| Picture distance | Distance of the surface the picture is drawn on (with the depth surface off). |
| Flat picture | Both eyes get the same picture with no stereo depth (looks large). |
| Hand tracking | The experimental hand tracker, independent of everything above. |

`OdysseyHands` (added at runtime): *Engine* (Fast, or the Original slow path as a fallback), pinch
thresholds and hold times, *Grab Radius*, *Ray Pitch Offset* (0 = along the index finger), *Far
Pointing*, *Swap Handedness*.

## Hands

* Pinch near an object to grab it. Stretch out the index finger to get a ray; pinch to use what it hits.
* A hand that comes into view with thumb and index already together does not grab: open them once.
* Gestures come from the shape each camera's network sees (`OdysseyGestureReader.cs`), not from the
  triangulated joints, which rarely showed the fingertips touching on the right hand.
* Grabbing follows the palm, and the grab point is frozen at the pinch, so opening the fingers does
  not drag or throw the object. Interaction Toolkit physics is unchanged (velocity tracking, throwing).
* Only the *Default* interaction layer is used, so a pinch cannot teleport you.

## Measured (2026-12-08)

None of the changes made from the recording have been tried while wearing the headset yet.

From a 40 s recording of the real headset, analysed offline:

* Camera-to-display latency about 75 ms; image content is about 12-14 ms older than its timestamp.
* The factory lens values were wrong toward the edges (picture moved up to 26 % too much per degree of
  head turn); the refit is within 2 %. Held-out stereo mismatch 1.17 -> 0.52 px median.
* Depth surface (factory / refit lens): 70 / 52 % of the view stretched by more than 5 %, 95th
  percentile 28 / 24 %, changing every frame. Single distance: 30 %, 95th percentile 6 %, no change.
* Gestures on labelled frames (rules were tuned on these same frames, so this is optimistic): pinch
  left 57/58, right 55/58 (before: 93 % and 0 %), open 279/280, fist 57/59 (left hand only).

Recorded or synthetic hands replayed into Play mode (real physics and Interaction Toolkit):

* All three recorded pinches grab with either hand (before: one left, none right).
* Held small cube, still synthetic hand with noise: 0.11 mm frame-to-frame jitter (before 0.55).
* While moving at up to 0.6 m/s the object trails the hand by about 3 cm (not improved).
* Pointing ray: median 1.7 degrees from the index finger over 16 orientations of synthetic hands.

## Limitations

* *Point* is unvalidated: the recording contains no one-finger pointing.
* The right hand is still lost often in some poses (found in 61 % of frames of the fist segment).
* One picture distance means near objects other than hands have some parallax error.
* The lens refit comes from one recording of one headset (ignored if the factory values differ).
* Hands: about 30 updates per second, 35-55 ms behind. Joints are less accurate outside the area both
  cameras see. This tracker does not feed `XRHandSubsystem`; Oasis offers no optical hand tracking.
* No colour or depth sensor; moving objects are not motion compensated; cameras run at 30 fps.

## Tools

* Panel > recorder: 40 s diagnostic recording into `Diagnostics/` (stays on this PC).
* `Analysis~/Analyze.cs`: timing, latency, reprojection error and lens fit from a recording.
* `Editor/OdysseyDepthCheck.cs`, `OdysseyHandReplay.cs`, `OdysseyGrabTest.cs`: depth, hand, gesture,
  grab and ray checks (grab and ray tests need Play mode).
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
