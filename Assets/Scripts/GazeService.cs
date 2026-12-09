using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;
using Debug = UnityEngine.Debug;

// Starts gaze_service.py (or its packaged .exe) in the background, sends it commands,
// and exposes calibration events and the live gaze point to the rest of the game.
// Put one in the scene. Replaces GazeReceiver.cs from the earlier setup.
public class GazeService : MonoBehaviour
{
    public static GazeService Instance { get; private set; }

    [Header("Launching the Python service")]
    public bool launchService = true;
    [Tooltip("Editor: Python interpreter that has gazefollower installed (full path if it is not on PATH)")]
    public string editorPython = "python";
    [Tooltip("Editor: script path, relative to the project folder (the one containing Assets)")]
    public string editorScript = "GazeService/gaze_service.py";
    [Tooltip("Builds: executable path, relative to StreamingAssets (from PyInstaller)")]
    public string buildExecutable = "GazeService/gaze_service.exe";
    [Range(5, 13)] public int calibrationPoints = 9;   // 5, 9 or 13

    [Header("Network")]
    public int unityPort = 5005;
    public int servicePort = 5006;

    [Header("Gaze output")]
    [Range(0f, 0.95f)] public float smoothing = 0.5f;
    public float gazeTimeout = 0.5f;

    // ---- state other scripts can read ----
    public bool IsConnected => Time.unscaledTime - lastMessageTime < 2f;
    public bool IsCalibrated { get; private set; }
    public string FaceStatus { get; private set; } = "";
    public bool HasGaze { get; private set; }
    public Vector2 Normalized { get; private set; }      // 0..1, origin bottom-left (Unity convention)
    public Vector2 ScreenPosition { get; private set; }  // Unity screen pixels

    // ---- events (raised on the main thread) ----
    public event Action<string> FaceStatusChanged;
    public event Action<Vector2, int, int, int> CalibrationPoint;  // position (0..1, bottom-left), index, total, progress %
    public event Action<CalibrationResult> CalibrationFinished;
    public event Action<string> ServiceError;

    public class CalibrationResult
    {
        public bool ok;
        public Vector2[] targets;     // dot positions, 0..1 bottom-left
        public Vector2[] predicted;   // average predicted gaze for each dot, 0..1 bottom-left
        public float offsetPixels;    // accuracy: mean distance between target and average prediction
        public float jitterPixels;    // precision: RMS spread of single frames around that average
        public float rawFrameError;   // single-frame error from the service, fraction of screen (includes jitter)
    }

    [Serializable]
    private class PointMsg { public float tx, ty, px, py; }

    [Serializable]
    private class Msg
    {
        public string type;
        public bool calibrated, ok, valid;
        public string status, message;
        public float x, y, error, jitter_x, jitter_y;
        public int index, total, progress;
        public PointMsg[] points;
    }

    private Process process;
    private UdpClient client;
    private Thread thread;
    private volatile bool running;
    private readonly ConcurrentQueue<string> inbox = new ConcurrentQueue<string>();
    private IPEndPoint serviceEndPoint;
    private float lastMessageTime = -999f;
    private float lastGazeTime = -999f;

    void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(gameObject); return; }
        Instance = this;
        DontDestroyOnLoad(gameObject);

        serviceEndPoint = new IPEndPoint(IPAddress.Loopback, servicePort);
        client = new UdpClient(new IPEndPoint(IPAddress.Loopback, unityPort));
        running = true;
        thread = new Thread(Listen) { IsBackground = true };
        thread.Start();

        if (launchService) LaunchProcess();
    }

    // ---------- commands ----------
    public void StartFaceCheck() => Send("preview");
    public void StartCalibration() => Send("calibrate");
    public void AbortCalibration() => Send("abort");
    public void StartTracking() => Send("start");
    public void StopTracking() { Send("stop"); HasGaze = false; }

    private void Send(string cmd)
    {
        Debug.Log("[GazeService] -> " + cmd);
        byte[] data = Encoding.UTF8.GetBytes("{\"cmd\":\"" + cmd + "\"}");
        try { client.Send(data, data.Length, serviceEndPoint); }
        catch (Exception e) { Debug.LogWarning("Gaze service send failed: " + e.Message); }
    }

    // ---------- process ----------
    private void LaunchProcess()
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        string args = $"--listen {servicePort} --unity {unityPort} --points {calibrationPoints}";

#if UNITY_EDITOR
        string script = Path.GetFullPath(Path.Combine(Application.dataPath, "..", editorScript));
        psi.FileName = editorPython;
        psi.Arguments = $"-u \"{script}\" {args}";   // -u: unbuffered, so log lines arrive at once
#else
        psi.FileName = Path.Combine(Application.streamingAssetsPath, buildExecutable);
        psi.Arguments = args;
#endif
        try
        {
            process = Process.Start(psi);
            process.OutputDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) Debug.Log("[gaze] " + e.Data); };
            process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) Debug.Log("[gaze] " + e.Data); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (Exception e)
        {
            Debug.LogError($"Could not start gaze service ({psi.FileName}): {e.Message}");
            ServiceError?.Invoke("Could not start the eye tracker.");
        }
    }

    // ---------- receiving ----------
    private void Listen()
    {
        var remote = new IPEndPoint(IPAddress.Any, 0);
        while (running)
        {
            try { inbox.Enqueue(Encoding.UTF8.GetString(client.Receive(ref remote))); }
            catch (SocketException) { if (!running) break; }
            catch (ObjectDisposedException) { break; }
        }
    }

    void Update()
    {
        Msg latestGaze = null;
        while (inbox.TryDequeue(out string json))
        {
            Msg m;
            try { m = JsonUtility.FromJson<Msg>(json); } catch { continue; }
            lastMessageTime = Time.unscaledTime;

            switch (m.type)
            {
                case "hello":
                    IsCalibrated = m.calibrated;
                    break;
                case "face":
                    if (m.status != FaceStatus) { FaceStatus = m.status; FaceStatusChanged?.Invoke(m.status); }
                    break;
                case "cali":
                    CalibrationPoint?.Invoke(new Vector2(m.x, 1f - m.y), m.index, m.total, m.progress);
                    break;
                case "cali_result":
                    if (m.ok) IsCalibrated = true;
                    CalibrationFinished?.Invoke(BuildResult(m));
                    break;
                case "gaze":
                    latestGaze = m;
                    break;
                case "error":
                    Debug.LogWarning("Gaze service: " + m.message);
                    ServiceError?.Invoke(m.message);
                    break;
            }
        }

        if (latestGaze != null)
        {
            lastGazeTime = Time.unscaledTime;
            if (latestGaze.valid)
            {
                // Service sends top-left origin; Unity screen space is bottom-left.
                var n = new Vector2(Mathf.Clamp01(latestGaze.x), Mathf.Clamp01(1f - latestGaze.y));
                Normalized = HasGaze ? Vector2.Lerp(Normalized, n, 1f - smoothing) : n;
                ScreenPosition = new Vector2(Normalized.x * Screen.width, Normalized.y * Screen.height);
                HasGaze = true;
            }
            else HasGaze = false;
        }
        if (Time.unscaledTime - lastGazeTime > gazeTimeout) HasGaze = false;
    }

    private static CalibrationResult BuildResult(Msg m)
    {
        var r = new CalibrationResult { ok = m.ok, rawFrameError = m.error };
        int n = m.points?.Length ?? 0;
        r.targets = new Vector2[n];
        r.predicted = new Vector2[n];
        float w = Screen.width, h = Screen.height, offsetSum = 0f;
        for (int i = 0; i < n; i++)
        {
            var p = m.points[i];
            r.targets[i] = new Vector2(p.tx, 1f - p.ty);
            r.predicted[i] = new Vector2(p.px, 1f - p.py);
            offsetSum += Vector2.Distance(Vector2.Scale(r.targets[i], new Vector2(w, h)),
                                          Vector2.Scale(r.predicted[i], new Vector2(w, h)));
        }
        r.offsetPixels = n > 0 ? offsetSum / n : float.NaN;
        r.jitterPixels = Mathf.Sqrt(Mathf.Pow(m.jitter_x * w, 2) + Mathf.Pow(m.jitter_y * h, 2));
        return r;
    }

    // ---------- shutdown ----------
    void OnApplicationQuit() => Shutdown();
    void OnDestroy() { if (Instance == this) Shutdown(); }

    private void Shutdown()
    {
        if (!running) return;
        Send("quit");
        running = false;
        client?.Close();
        thread?.Join(200);
        if (process != null)
        {
            try { if (!process.WaitForExit(1500)) process.Kill(); } catch { }
            process.Dispose();
            process = null;
        }
    }
}
