# Odyssey passthrough

Live camera passthrough for a Samsung Odyssey (Windows Mixed Reality) running on the
Oasis SteamVR driver.

## Use

1. In SteamVR Settings > Camera, the camera must be enabled (restart SteamVR after changing it).
2. Open `Assets/Scenes/PassthroughScene.unity` and press Play.
3. Toggle with **P** or by **clicking the right thumbstick**.

To add it to another scene, put the `OdysseyPassthrough` component on an empty GameObject and list
the objects to hide (room, floor, ...) under *Hide While Passthrough*.

## Tuning (Inspector, works live)

| Setting | Effect |
| --- | --- |
| View | **Mono Left Camera** (default) or Mono Right Camera: both eyes see the same picture. Stereo: one camera per eye. |
| Distance | Assumed distance of surroundings. Lower it if you mostly look at things close by. |
| Project Floor | Places everything below the horizon on the floor. Needs a correct SteamVR floor height. |
| Brightness / Gamma | Exposure of the picture. |
| Pose Prediction Ms | Change if the picture swims or lags when you turn your head. |
| Tint By Camera | Debug: colour pixels by source, left camera red, right camera green. |

## How it works

    headset cameras -> Oasis -> SteamVR (IVRTrackedCamera) -> PassthroughBridge.exe
                    -> shared memory -> OdysseyPassthrough.cs -> OdysseyPassthrough.shader

* The bridge is a separate process so that no second VR API runs inside the Unity editor.
  Source in `Bridge~/`, rebuild with `Bridge~/build.bat`. It stops when Play mode ends.
* It must register with SteamVR as an *overlay* app. As a *background* app it received no frames.
* It reads the **raw** frames (two 640x480 images side by side, 30 fps). SteamVR's own
  "undistorted" frames arrived at about 7 fps here and are zoomed out 2x.
* Lens model, read from SteamVR at start-up: `GetCameraIntrinsics(Undistorted)` focal and centre,
  fisheye coefficients from property 2073 (stored as doubles), camera-to-head transforms from
  property 2055. The shader applies it directly to the raw image.
* The picture is anchored to where the head was when the frame was exposed.

## Eyes showing different images (fixed 2026-12-08)

**Cause:** not a Unity rendering fault. The first version sampled the left camera for the left eye
and the right camera for the right eye. The cameras are 12 cm apart (about twice the eye spacing),
angled outwards, expose independently, and there is no depth information, so anything not at the
assumed distance looked different in each eye.

**Ruled out:** acquisition (one SteamVR stream, one side-by-side frame, one texture upload per Unity
frame) and stereo rendering (same behaviour in Multi-Pass and Single Pass Instanced).

**Fix:** mono view modes. The view ray starts at the head centre and both eyes sample the same
camera, so a given direction has the same colour in both eyes.

**Measured** with two probe cameras at the eye positions, identical lenses: stereo differs by 47
grey levels on average (64 % of pixels by more than 8); mono differs by at most 1 level.

## Limits

* Monochrome, 640x480 per eye, 30 fps: these are tracking cameras.
* The cameras point downwards, so the upper part of the view has no picture.
* There is no depth sensing. Only things near the assumed distance (or on the floor) are placed
  correctly; closer objects, your hands especially, are offset.
* In mono the real world has no stereo depth: it looks flat and far away, while virtual objects keep
  their depth. A near virtual object and a near real object will not appear to be at the same place.
* One camera cannot cover the whole view. In Mono Left Camera, the right camera fills the far right
  edge, where there is a visible seam and a change of brightness (both eyes see the same seam).
* Windows only, and needs SteamVR running.
