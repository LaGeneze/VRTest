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
| World size | Magnifies or shrinks the real world about the forward axis. Default 1 (as calibrated). Saved. |
| World distance | Moves the real world nearer or farther in stereo depth. Default 1. Saved. |
| Spatial stabilisation | On: the picture stays where the head was when it was taken. Off: glued to your head. |
| Depth reprojection | On: picture drawn on a 3D surface measured by the two cameras. Off: fixed sphere and floor. |
| Fallback distance | Distance used where depth is unknown, or everywhere with depth off. |
| Flat picture | Both eyes get the same picture with no stereo depth (the previous behaviour; looks large). |
| Real objects hide virtual ones | Occlusion from the depth surface. Off by default; edges are rough. |
| Hand tracking | The experimental hand tracker, independent of everything above. |
| View | Mono Left Camera (default), Mono Right Camera, or Stereo (one camera per eye). |
| Pose Source | Driver Timestamp (default) or Unity History (the older guess using Pose Prediction Ms). |

`OdysseyHands` (added at runtime) has *Swap Handedness* and *Far Pointing*.

The earlier flat passthrough: depth off, flat picture on, Pose Source = Unity History. A full copy of
that version is in `Backups/2026-12-08_mono-passthrough/` at the project root.

## What works, what is experimental, what is not possible

### Tested (headset lying still; synthetic scenes and hands where noted)

* Passthrough at 30 fps while Unity holds 90 Hz (11.1 ms per frame) with every feature on.
* Pose timing: the bridge's head pose at exposure time, combined with the camera mounting from
  SteamVR, matches the driver's own per-frame camera pose to 0.3 degrees and under 1 mm.
* Stereo depth: within 1 % at 0.35, 0.6, 1, 1.5 and 3 m on synthetic textured scenes. About 1 ms.
* Hand tracker on rendered 3D hands: mean joint error 5-8 mm when both cameras see the hand,
  about 3 cm with one camera. Left/right recognised correctly.
* Grab, move and release of an XR Grab Interactable, driven by synthetic hand data.
* Each feature can be switched off and on again without errors.

### Not yet tested (needs a person wearing the headset)

* How stable the world looks while moving.
* Whether the scale looks right.
* **Real hands.** The tracker has only seen rendered ones.
* Operating the panel with a controller or with a hand pinch.

### Experimental

* **Depth.** It needs texture and light. On dark or plain surfaces few directions give a reliable
  match and the rest is filled in from neighbours, so expect wobble and bent straight lines.
* **Hand tracking.** BlazeHand (MediaPipe) networks run locally with Unity Inference Engine, about
  20 updates per second. Joints are triangulated where the two cameras overlap (about 34 degrees
  either side of straight ahead) and estimated from hand size outside it. Monochrome, downward
  facing cameras and added delay make it much rougher than a Quest.
  * Pinch near an object to grab it. Point and pinch for far objects and menus.
  * Only the *Default* interaction layer is used, so a pinch cannot teleport you.
  * Gestures: `OdysseyHands.Left/Right` give pinch, open, fist, palm pose and 21 joints, and
    `PinchChanged` fires on pinch start and end.

### Not available

* **Optical hand tracking from the driver.** SteamVR advertises `XR_EXT_hand_tracking` and this
  project already enables XR Hands, but neither hand was reported as tracked. No sign was found that
  Oasis does optical hand tracking; hand data from SteamVR would be estimated from controllers.
* **Hands through the XR Hands package.** This tracker does not feed `XRHandSubsystem`, so XR Hands
  visualisers and gesture assets do not see it. Possible with a custom provider; not done.
* Colour, a depth sensor, or a picture above the cameras' field of view.
* A true eye-viewpoint image: the cameras sit to the sides, so areas they cannot see around near
  objects are stretched.
* Moving objects are not motion compensated; the cameras run at 30 fps.

## Scale: why the world looked too big

The flat mono picture had no stereo depth and put everything on a surface 1.5 m away, so near things
were magnified (about 3x at 0.5 m). With depth reprojection each point sits at its measured distance.
Use *World size* and *World distance* for the rest.

Oasis's **Room View ICD Adjustment** (`icd_adjustment_mode`, `icd_override`) changes the world scale
of the passthrough cameras and needs a restart. Its effect on the calibration read here is untested;
leave it at the default so that measured distances stay true.

## How it works

    headset cameras -> Oasis -> SteamVR (IVRTrackedCamera) -> PassthroughBridge.exe
                    -> shared memory -> OdysseyPassthrough.cs
                         -> OdysseyDepth.compute -> OdysseySurface.shader   (depth on)
                         -> OdysseyPassthrough.shader                       (depth off)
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
