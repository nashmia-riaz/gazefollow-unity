"""
gaze_service.py
Headless GazeFollower service for Unity. Opens no window of its own:
Unity draws the face check and the calibration dots, this process does the
eye tracking and fits the calibration model.

Unity normally starts this process itself (see GazeService.cs). For testing:
    python -m pip install gazefollower
    python gaze_service.py

Protocol (UDP, JSON, localhost)
  Unity -> service (port --listen, default 5006), {"cmd": ...}
      "preview"    report face detection status
      "calibrate"  run calibration; service streams dot positions
      "abort"      cancel calibration
      "start"      stream gaze samples
      "stop"       stop the camera
      "quit"       exit
  Service -> Unity (port --unity, default 5005), {"type": ...}
      "hello"       {"calibrated": bool}  (sent every second while idle)
      "face"        {"status": "Face Detected" | "Face Not Detected" | "Face Out of Boundary"}
      "cali"        {"x","y","index","total","progress"}  dot position, 0..1, origin TOP-LEFT
      "cali_result" {"ok": bool, "error": float}  mean error as a fraction of the screen
      "gaze"        {"valid": bool, "x", "y"}  0..1, origin TOP-LEFT
      "error"       {"message": str}

Coordinates are fractions of the area Unity drew the calibration dots in,
so they map straight back onto Unity's window.
"""

import argparse
import json
import socket
import time

import numpy as np
from gazefollower import GazeFollower
from gazefollower.misc import DefaultConfig
from gazefollower.misc.Enumeration import CameraRunningState

INVALID = -65536


def log(*parts):
    # Unity reads this process's output and shows it in the Console as [gaze] lines.
    print(*parts, flush=True)


class HeadlessPreview:
    """Stands in for GazeFollower's pygame preview window; just keeps the latest face status."""

    def __init__(self):
        self.face_info_dict = {}

    def update_images(self, *args, **kwargs):
        pass


class GazeService:
    def __init__(self, args):
        self.unity_addr = ("127.0.0.1", args.unity)
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.bind(("127.0.0.1", args.listen))
        self.sock.setblocking(False)

        config = DefaultConfig()
        config.cali_mode = args.points
        # Single process so this script can reach the calibration controller directly.
        self.gf = GazeFollower(config=config, use_multiprocessing=False)
        self.ctrl = self.gf._calibration_controller
        self.preview = HeadlessPreview()
        self.gf.camera_previewer_ui = self.preview
        self.gf.add_subscriber(self._on_sample)

        self.screen = np.asarray(self.gf.screen_size, dtype=float)
        self.mode = "idle"
        self.running = True

    # ---------- messaging ----------
    def send(self, msg):
        try:
            self.sock.sendto(json.dumps(msg).encode("utf-8"), self.unity_addr)
        except OSError:
            pass

    def poll_command(self):
        try:
            data, _ = self.sock.recvfrom(4096)
            cmd = json.loads(data.decode("utf-8")).get("cmd")
            log("command:", cmd)
            return cmd
        except (BlockingIOError, ConnectionResetError, ValueError):
            return None

    # ---------- camera state ----------
    def stop_camera(self):
        cam = self.gf.camera
        state = cam.camera_running_state
        if state == CameraRunningState.PREVIEWING:
            cam.stop_previewing()
        elif state == CameraRunningState.SAMPLING:
            cam.stop_sampling()
        elif state == CameraRunningState.CALIBRATING:
            cam.stop_calibrating()
        self.mode = "idle"

    def start_preview(self):
        self.stop_camera()
        self.preview.face_info_dict = {}
        self.gf.camera.start_previewing()
        self.mode = "preview"

    def start_sampling(self):
        if not self.gf.calibration.has_calibrated:
            self.send({"type": "error", "message": "Not calibrated yet"})
            return
        self.stop_camera()
        self.gf.camera.start_sampling()
        self.mode = "sampling"

    # ---------- sampling (called on the camera thread) ----------
    def _on_sample(self, face_info, gaze_info):
        valid, x, y = False, 0.0, 0.0
        coords = gaze_info.filtered_gaze_coordinates
        if gaze_info.status and coords is not None:
            gx, gy = float(coords[0]), float(coords[1])
            if gx != INVALID and gy != INVALID:
                valid = True
                x, y = gx / self.screen[0], gy / self.screen[1]
        self.send({"type": "gaze", "valid": valid, "x": x, "y": y})

    # ---------- calibration ----------
    def calibrate(self):
        try:
            self._calibrate()
        except Exception as e:
            import traceback
            log("calibration failed:", repr(e))
            log(traceback.format_exc())
            self.send({"type": "error", "message": f"Calibration failed: {e}"})
            try:
                self.stop_camera()
            except Exception:
                pass

    def _calibrate(self):
        log("calibration: stopping camera")
        self.stop_camera()
        self.gf._new_calibration_session()
        self.ctrl.new_session()
        log("calibration: reopening camera")
        t0 = time.time()
        self.gf.camera.start_calibrating()
        log(f"calibration: camera ready after {time.time() - t0:.1f}s, collecting points")
        self.mode = "calibrating"
        total = int(self.ctrl.cali_mode.value)

        # Collect: the controller moves the dot and gathers features on the camera thread.
        while self.ctrl.calibrating:
            cmd = self.poll_command()
            if cmd in ("abort", "quit"):
                self.stop_camera()
                if cmd == "quit":
                    self.running = False
                return
            self.send({
                "type": "cali",
                "x": float(self.ctrl.x),
                "y": float(self.ctrl.y),
                "index": int(self.ctrl._current_index),
                "total": total,
                "progress": int(self.ctrl.progress),
            })
            time.sleep(1 / 60)

        # Fit: happens on the next camera frame.
        deadline = time.time() + 20
        while not self.ctrl.cali_model_fitted and time.time() < deadline:
            time.sleep(0.05)
        self.stop_camera()

        ok = bool(self.ctrl.cali_model_fitted and self.ctrl.cali_available)
        log(f"calibration: fitted={self.ctrl.cali_model_fitted} ok={ok} error={self.ctrl.mean_euclidean_error}")
        error = float(self.ctrl.mean_euclidean_error) if ok else -1.0
        if ok:
            self.gf.calibration.save_model()  # reloaded automatically next launch
        points, jitter_x, jitter_y = self._per_point_summary() if ok else ([], 0.0, 0.0)
        self.send({"type": "cali_result", "ok": ok, "error": error,
                   "points": points, "jitter_x": jitter_x, "jitter_y": jitter_y})

    def _per_point_summary(self):
        """
        Split the calibration error into its two parts, as GazeFollower's own result screen does:
        - per-point offset: average prediction vs target for each dot (accuracy / bias)
        - jitter: spread of single-frame predictions around that average (precision / noise)
        All values are fractions of the screen, origin top-left.
        """
        try:
            labels = np.asarray(self.ctrl.labels, dtype=float).reshape(-1, 2)
            preds = np.asarray(self.ctrl.predictions, dtype=float).reshape(-1, 2)
            ids = np.asarray(self.ctrl.feature_ids).reshape(-1)
            if len(labels) != len(preds) or len(ids) != len(preds):
                return [], 0.0, 0.0
            points, dev = [], []
            for pid in np.unique(ids):
                m = ids == pid
                target = labels[m].mean(axis=0)
                mean_pred = preds[m].mean(axis=0)
                points.append({"tx": float(target[0]), "ty": float(target[1]),
                               "px": float(mean_pred[0]), "py": float(mean_pred[1])})
                dev.append(preds[m] - mean_pred)
            dev = np.concatenate(dev)
            jitter = np.sqrt((dev ** 2).mean(axis=0))  # RMS spread per axis
            return points, float(jitter[0]), float(jitter[1])
        except Exception as e:
            log("could not summarise calibration:", repr(e))
            return [], 0.0, 0.0

    # ---------- main loop ----------
    def run(self):
        log("gaze service ready")
        last_hello = 0.0
        last_face = 0.0
        try:
            while self.running:
                cmd = self.poll_command()
                if cmd == "preview":
                    self.start_preview()
                elif cmd == "calibrate":
                    self.calibrate()
                elif cmd == "start":
                    self.start_sampling()
                elif cmd == "stop":
                    self.stop_camera()
                elif cmd == "quit":
                    break

                now = time.time()
                if self.mode == "preview" and now - last_face > 0.1:
                    status = self.preview.face_info_dict.get("Status", "Face Not Detected")
                    self.send({"type": "face", "status": status})
                    last_face = now
                if self.mode == "idle" and now - last_hello > 1.0:
                    self.send({"type": "hello", "calibrated": bool(self.gf.calibration.has_calibrated)})
                    last_hello = now
                time.sleep(0.01)
        finally:
            self.stop_camera()
            self.gf.release()
            self.sock.close()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--listen", type=int, default=5006, help="port for commands from Unity")
    parser.add_argument("--unity", type=int, default=5005, help="port Unity listens on")
    parser.add_argument("--points", type=int, default=9, choices=[5, 9, 13])
    GazeService(parser.parse_args()).run()


if __name__ == "__main__":
    main()
