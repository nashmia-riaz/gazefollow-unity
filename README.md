# GazeFollower for Unity

Webcam eye tracking in Unity, built on [GazeFollower](https://github.com/GanchengZhu/GazeFollower). No dedicated eye-tracking hardware is needed; an ordinary webcam will do.

GazeFollower is a Python library. This plugin runs it as a hidden background process that Unity starts and stops on its own, so players never see a Python window or a terminal. Calibration happens inside your game: Unity draws the face check and the calibration dots, and the Python side collects eye features and fits the model.

## What you get

- `GazeService`: launches the tracker, sends it commands, and gives you the gaze point in Unity screen coordinates.
- `GazeCalibrationUI`: a ready-made calibration screen (face check, 5/9/13-point calibration, accuracy report, redo option). It builds its own overlay at runtime, so no prefab setup is needed.
- `GazeCursor`: an example that moves a UI marker to the gaze point and raycasts to find which 3D object the player is looking at.
- `gaze_service.py`: the headless Python service that wraps GazeFollower.

## Requirements

- Unity 2021.3 or later.
- A desktop target: Windows, macOS or Linux. WebGL and mobile are not supported, because the tracker runs as a separate native process.
- A webcam.
- For development: Python 3.9 to 3.11 with GazeFollower 1.1.1.

```
python -m pip install gazefollower==1.1.1
```

Pin the version. The service uses parts of GazeFollower that are not in its public API, and a later release could rename them.

## Repository layout

```
LICENSE              MIT, covers Runtime/
Runtime/
  GazeService.cs
  GazeCalibrationUI.cs
  GazeCursor.cs
Python/
  LICENSE            CC BY-NC-SA 4.0
  gaze_service.py
```

## Setup in the editor

1. Copy the `Runtime` folder into your project's `Assets` folder.
2. Create a folder called `GazeService` next to `Assets` (in the project root, not inside `Assets`) and put `gaze_service.py` in it.
3. In your first scene, add an empty GameObject and attach `GazeService` and `GazeCalibrationUI`.
4. If the `python` on your PATH is not the one with GazeFollower installed, set the full interpreter path in GazeService's **Editor Python** field.
5. Give `GazeCalibrationUI` a circle sprite in **Dot Sprite**. Without one, the dot is drawn as a square.
6. Press Play. The calibration screen appears, checks that a face is visible, then runs the dots.

`GazeService` persists across scene loads, so you only need it in the first scene.

## Reading gaze in your own scripts

```csharp
var gaze = GazeService.Instance;
if (gaze != null && gaze.HasGaze)
{
    Vector2 screenPos = gaze.ScreenPosition;   // Unity screen pixels, origin bottom-left
    Vector2 normalized = gaze.Normalized;      // 0..1, origin bottom-left

    Ray ray = Camera.main.ScreenPointToRay(screenPos);
    if (Physics.Raycast(ray, out RaycastHit hit))
        Debug.Log("Looking at " + hit.collider.name);
}
```

`HasGaze` turns false when the face is lost, the eyes can't be estimated, or no sample has arrived for `gazeTimeout` seconds. Always check it before using the position.

To recalibrate, for example from a pause menu:

```csharp
FindObjectOfType<GazeCalibrationUI>().Recalibrate();
```

`GazeCalibrationUI.onCalibrationComplete` fires when the player accepts a calibration and tracking starts. Use it to unpause the game or move to the next scene.

### GazeService reference

| Member | Description |
| --- | --- |
| `IsConnected` | A message arrived from the Python service in the last two seconds. |
| `IsCalibrated` | A calibration model is loaded (from this session or a saved one). |
| `HasGaze`, `ScreenPosition`, `Normalized` | Current gaze, smoothed. |
| `FaceStatus` | `"Face Detected"`, `"Face Not Detected"` or `"Face Out of Boundary"` during the face check. |
| `StartFaceCheck()`, `StartCalibration()`, `AbortCalibration()`, `StartTracking()`, `StopTracking()` | Commands, if you want to build your own calibration UI. |
| `FaceStatusChanged`, `CalibrationPoint`, `CalibrationFinished`, `ServiceError` | Events, raised on the main thread. |

Inspector settings worth knowing:

- **Calibration Points**: 5, 9 or 13. More points take longer and usually give better accuracy.
- **Smoothing**: 0 is raw output; higher values are steadier but lag behind the eyes. Webcam gaze is jittery, so start around 0.5.
- **Unity Port / Service Port**: UDP ports on localhost (default 5005 and 5006). Change both sides if they clash with something else.

### GazeCalibrationUI settings

- **Run On Start**: show the calibration screen when the scene loads.
- **Reuse Saved Calibration**: skip calibration if a model from an earlier session exists. Off by default, because webcam calibration drifts whenever the player sits differently, changes lighting or moves the laptop.
- **Good Error Threshold**: results worse than this (as a fraction of the screen, default 0.08) suggest redoing.

Calibration controls: Space, Enter or a mouse click starts calibration and accepts the result. R redoes it. Esc cancels mid-calibration. The script uses Unity's old Input Manager; if your project only has the new Input System enabled, swap the `Input.GetKeyDown` calls.

## Building your game

Players won't have Python, so package the service as a standalone executable with PyInstaller, on each platform you ship for:

```
pip install pyinstaller
pyinstaller --onedir --name gaze_service --collect-all gazefollower --collect-all mediapipe --collect-all MNN Python/gaze_service.py
```

Copy the contents of `dist/gaze_service/` into `Assets/StreamingAssets/GazeService/`. In a build, `GazeService` launches the executable from there. On macOS and Linux, change **Build Executable** to `GazeService/gaze_service` (no `.exe`).

The bundle is large, mostly because of MediaPipe. If the packaged service starts but never sends anything, a data file was probably missed; run the executable from a terminal to see its error output.

## How it works

```
Unity (C#)                           gaze_service.py (hidden)
-----------                          ------------------------
GazeService  ---- commands --------> UDP 5006
             <--- face / dots / gaze  UDP 5005
GazeCalibrationUI draws dots          GazeFollower: webcam, face landmarks,
at the positions it receives          gaze network, SVR calibration
```

GazeFollower's own `calibrate()` always opens a pygame window. The service skips it and drives GazeFollower's calibration controller directly: the controller decides where each dot goes and collects 45 frames of eye features per point, the service streams those positions to Unity, and Unity draws them. When the last point is done, the SVR model is fitted and the mean error is sent back. The fitted model is saved to `~/GazeFollower/calibration` and reloaded on the next launch.

Because the dots are drawn in Unity's window, gaze positions come back as fractions of that window. Keep the window where it was during calibration; moving or resizing it afterwards shifts the mapping.

### Message protocol

All messages are JSON over UDP on localhost.

Unity to service: `{"cmd": "preview" | "calibrate" | "abort" | "start" | "stop" | "quit"}`

Service to Unity:

| `type` | Fields | Sent |
| --- | --- | --- |
| `hello` | `calibrated` | Every second while idle |
| `face` | `status` | About 10 times a second during the face check |
| `cali` | `x`, `y`, `index`, `total`, `progress` | Every frame during calibration |
| `cali_result` | `ok`, `error` | Once, after fitting |
| `gaze` | `valid`, `x`, `y` | Every camera frame while tracking |
| `error` | `message` | On failure |

Positions from the service are in the range 0 to 1 with the origin at the **top left**. `GazeService` flips them to Unity's bottom-left convention.

## Status

This is early work. The Unity-to-service protocol has been tested end to end against a stand-in for GazeFollower; the full pipeline with a real webcam, and the PyInstaller build, still need testing on each platform. Issues and pull requests are welcome.

## Limitations

- Accuracy is webcam-grade. Expect errors of a few percent of the screen at best, worse with poor lighting, glasses glare or head movement after calibration. Design gaze targets to be large.
- GazeFollower has no blink detection, fixation detection or jitter reduction yet.
- Only one program can use the webcam at a time. Don't use `WebCamTexture` while tracking runs.
- Desktop only.

## Licence

The repository has two licences, because its two halves have different relationships to GazeFollower.

- `Runtime/` (the Unity C# scripts) is released under the MIT licence. These scripts contain no GazeFollower code and talk to the tracker only through local UDP messages, so they can be reused with any tracker that speaks the same protocol.
- `Python/gaze_service.py`, and any executable built from it, is released under [CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/), the same licence as GazeFollower, because it is built directly on GazeFollower and bundles its model weights when packaged.

In practice the plugin as shipped can only be used under GazeFollower's terms:

- **No commercial use.** You cannot ship it in a game or product you sell, monetise with ads or put behind a paywall without separate permission from GazeFollower's author.
- **Attribution.** Credit GazeFollower (link to its repository and licence) in anything you distribute.
- **ShareAlike.** Changes to the Python service, and the packaged executable, must be released under CC BY-NC-SA 4.0.

For commercial use, either contact the GazeFollower author about licensing terms or replace the Python service with a tracker whose licence allows it. The Unity scripts stay usable either way.

Other dependencies (MediaPipe, MNN, OpenCV, pygame) use Apache 2.0 or LGPL licences and do not add restrictions on commercial use.

See `LICENSE` (MIT, for `Runtime/`) and `Python/LICENSE` (CC BY-NC-SA 4.0).

## Credits

Eye tracking by [GazeFollower](https://github.com/GanchengZhu/GazeFollower) (Gancheng Zhu). If you use this plugin in research, cite GazeFollower as its README asks.
