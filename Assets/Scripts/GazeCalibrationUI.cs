using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

// In-game calibration screen. Builds its own full-screen overlay at runtime,
// so you only need to add this component next to GazeService (or anywhere in the scene).
//
// Flow: starting eye tracker -> face check -> dots -> result (accept / redo) -> tracking starts.
// Call Recalibrate() from a pause menu to run it again.
public class GazeCalibrationUI : MonoBehaviour
{
    [Header("Behaviour")]
    [Tooltip("Run the calibration screen automatically when the scene starts")]
    public bool runOnStart = true;
    [Tooltip("If a calibration from a previous session exists, start tracking straight away")]
    public bool reuseSavedCalibration = false;
    [Tooltip("Average offset (fraction of screen width) above which redoing is suggested")]
    public float goodOffsetThreshold = 0.05f;
    [Tooltip("How long the face must be detected before calibration can start (s)")]
    public float faceStableTime = 1f;

    [Header("Look")]
    public Sprite dotSprite;              // assign a circle sprite; square if empty
    public Color backgroundColor = new Color(0.08f, 0.08f, 0.1f, 1f);
    public Color dotColor = Color.white;
    public float dotSize = 60f;
    public Font font;                     // optional; uses Unity's built-in font if empty

    public UnityEvent onCalibrationComplete;

    private enum State { Hidden, WaitingForService, FaceCheck, Calibrating, Result }
    private State state = State.Hidden;

    private GazeService gaze;
    private Canvas canvas;
    private RectTransform dot;
    private Image dotCentre;
    private Text message;
    private readonly System.Collections.Generic.List<Image> resultMarkers = new System.Collections.Generic.List<Image>();
    private float faceOkSince = -1f;
    private float lastFaceSeen = -999f;
    private float calibrationSentAt;
    private bool lastResultOk;

    // Face detection flickers frame to frame; a short dropout doesn't reset the countdown.
    private const float FaceLostGrace = 0.5f;

    void Start()
    {
        gaze = GazeService.Instance;
        if (gaze == null) { Debug.LogError("GazeCalibrationUI needs a GazeService in the scene."); return; }

        gaze.CalibrationPoint += OnCalibrationPoint;
        gaze.CalibrationFinished += OnCalibrationFinished;

        BuildUI();
        canvas.gameObject.SetActive(false);
        if (runOnStart) Recalibrate();
    }

    void OnDestroy()
    {
        if (gaze == null) return;
        gaze.CalibrationPoint -= OnCalibrationPoint;
        gaze.CalibrationFinished -= OnCalibrationFinished;
    }

    public void Recalibrate()
    {
        gaze.StopTracking();
        canvas.gameObject.SetActive(true);
        dot.gameObject.SetActive(false);
        state = State.WaitingForService;
        SetMessage("Starting the eye tracker...");
    }

    void Update()
    {
        if (state == State.Hidden || gaze == null) return;
        bool confirm = ConfirmPressed();
        float now = Time.unscaledTime;

        switch (state)
        {
            case State.WaitingForService:
                if (gaze.IsConnected)
                {
                    if (reuseSavedCalibration && gaze.IsCalibrated) { Finish(); break; }
                    EnterFaceCheck();
                }
                break;

            case State.FaceCheck:
                bool faceNow = gaze.FaceStatus == "Face Detected";
                if (faceNow)
                {
                    lastFaceSeen = now;
                    if (faceOkSince < 0f) faceOkSince = now;
                }
                else if (now - lastFaceSeen > FaceLostGrace)
                {
                    faceOkSince = -1f;
                }
                bool ready = faceOkSince >= 0f && now - faceOkSince >= faceStableTime;

                if (ready)
                    SetMessage("Face found.\n\nKeep your head still and follow the dot with your eyes.\n\nPress Space to start.");
                else if (faceOkSince >= 0f)
                    SetMessage("Face found. Hold still...");
                else if (gaze.FaceStatus == "Face Out of Boundary")
                    SetMessage("Move so your whole face is in view of the webcam.");
                else
                    SetMessage("Sit in front of the screen, facing the webcam.\nMake sure your face is well lit.");

                if (confirm)
                {
                    if (ready)
                    {
                        Debug.Log("[GazeCalibrationUI] Starting calibration");
                        SetMessage("Get ready...");
                        state = State.Calibrating;
                        calibrationSentAt = now;
                        gaze.StartCalibration();
                    }
                    else
                    {
                        Debug.Log($"[GazeCalibrationUI] Space ignored: face status is '{gaze.FaceStatus}'");
                    }
                }
                break;

            case State.Calibrating:
                // No dot within a few seconds usually means the service is stuck reopening the camera.
                if (!dot.gameObject.activeSelf && now - calibrationSentAt > 8f)
                    SetMessage("Waiting for the eye tracker...\n(Esc to go back)");
                if (CancelPressed())
                {
                    gaze.AbortCalibration();
                    dot.gameObject.SetActive(false);
                    EnterFaceCheck();
                }
                break;

            case State.Result:
                if (RedoPressed()) EnterFaceCheck();
                else if (lastResultOk && confirm) Finish();
                break;
        }
    }

    private void EnterFaceCheck()
    {
        HideMarkers();
        gaze.StartFaceCheck();
        faceOkSince = -1f;
        lastFaceSeen = -999f;
        state = State.FaceCheck;
    }

    private void SetMessage(string text)
    {
        if (message.text != text) message.text = text;
    }

    private void Finish()
    {
        HideMarkers();
        state = State.Hidden;
        canvas.gameObject.SetActive(false);
        gaze.StartTracking();
        onCalibrationComplete?.Invoke();
    }

    // ---------- input (works with either the Input System package or the old Input Manager) ----------
#if ENABLE_INPUT_SYSTEM
    private static bool ConfirmPressed()
    {
        var kb = Keyboard.current;
        var mouse = Mouse.current;
        return (kb != null && (kb.spaceKey.wasPressedThisFrame || kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame))
            || (mouse != null && mouse.leftButton.wasPressedThisFrame);
    }
    private static bool CancelPressed() => Keyboard.current != null && Keyboard.current.escapeKey.wasPressedThisFrame;
    private static bool RedoPressed() => Keyboard.current != null && Keyboard.current.rKey.wasPressedThisFrame;
#else
    private static bool ConfirmPressed() =>
        Input.GetKeyDown(KeyCode.Space) || Input.GetKeyDown(KeyCode.Return) || Input.GetMouseButtonDown(0);
    private static bool CancelPressed() => Input.GetKeyDown(KeyCode.Escape);
    private static bool RedoPressed() => Input.GetKeyDown(KeyCode.R);
#endif

    // ---------- service events ----------
    private void OnCalibrationPoint(Vector2 pos, int index, int total, int progress)
    {
        if (state != State.Calibrating) return;
        if (!dot.gameObject.activeSelf)
        {
            Debug.Log("[GazeCalibrationUI] First calibration point received");
            SetMessage("");
            dot.gameObject.SetActive(true);
        }
        dot.anchorMin = dot.anchorMax = pos;
        dot.anchoredPosition = Vector2.zero;
        // Dot shrinks while samples for this point are collected, which pulls the eyes to its centre.
        float t = Mathf.Clamp01(progress / 100f);
        dot.localScale = Vector3.one * Mathf.Lerp(1f, 0.35f, t);
    }

    private void OnCalibrationFinished(GazeService.CalibrationResult r)
    {
        if (state != State.Calibrating) return;
        dot.gameObject.SetActive(false);
        state = State.Result;
        lastResultOk = r.ok;

        if (!r.ok)
        {
            SetMessage("Calibration didn't work.\n\nCheck the lighting and keep your face in view.\n\nPress R to try again.");
            return;
        }

        // Same picture as GazeFollower's own result screen: red = where the dot was,
        // green = average of where the tracker thought you were looking.
        for (int i = 0; i < r.targets.Length; i++)
        {
            ShowMarker(2 * i, r.targets[i], new Color(0.9f, 0.2f, 0.2f));
            ShowMarker(2 * i + 1, r.predicted[i], new Color(0.2f, 0.9f, 0.3f));
        }

        float offsetFraction = r.offsetPixels / Screen.width;
        string quality = offsetFraction <= goodOffsetThreshold ? "Good result." : "Not very accurate. Redoing it may help.";
        message.alignment = TextAnchor.LowerCenter;
        SetMessage($"Calibration done. {quality}\n" +
                   $"Average offset: {r.offsetPixels:0} px ({offsetFraction * 100f:0.0}% of screen width). Jitter: {r.jitterPixels:0} px.\n" +
                   "Red = dot, green = where the tracker placed your gaze.\n\nPress Space to continue, or R to redo.\n\n");
    }

    private void ShowMarker(int index, Vector2 normalizedPos, Color color)
    {
        while (resultMarkers.Count <= index)
        {
            var img = NewChild("ResultMarker", canvas.transform).AddComponent<Image>();
            img.sprite = dotSprite;
            img.rectTransform.sizeDelta = new Vector2(18f, 18f);
            img.raycastTarget = false;
            resultMarkers.Add(img);
        }
        var m = resultMarkers[index];
        m.color = color;
        m.rectTransform.anchorMin = m.rectTransform.anchorMax = normalizedPos;
        m.rectTransform.anchoredPosition = Vector2.zero;
        m.gameObject.SetActive(true);
    }

    private void HideMarkers()
    {
        foreach (var m in resultMarkers) m.gameObject.SetActive(false);
        message.alignment = TextAnchor.MiddleCenter;
    }

    // ---------- UI construction ----------
    private void BuildUI()
    {
        var go = new GameObject("GazeCalibrationCanvas", typeof(Canvas), typeof(CanvasScaler));
        go.transform.SetParent(transform, false);
        canvas = go.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 1000;

        var bg = NewChild("Background", go.transform).AddComponent<Image>();
        Stretch(bg.rectTransform);
        bg.color = backgroundColor;

        if (font == null)
        {
            try { font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); } catch { }  // Unity 2022.2+
            if (font == null) { try { font = Resources.GetBuiltinResource<Font>("Arial.ttf"); } catch { } }
        }
        message = NewChild("Message", go.transform).AddComponent<Text>();
        Stretch(message.rectTransform);
        message.font = font;
        message.fontSize = 32;
        message.alignment = TextAnchor.MiddleCenter;
        message.color = Color.white;

        var dotImage = NewChild("Dot", go.transform).AddComponent<Image>();
        dot = dotImage.rectTransform;
        dot.sizeDelta = new Vector2(dotSize, dotSize);
        dotImage.sprite = dotSprite;
        dotImage.color = dotColor;

        dotCentre = NewChild("Centre", dot).AddComponent<Image>();
        dotCentre.sprite = dotSprite;
        dotCentre.color = Color.black;
        dotCentre.rectTransform.sizeDelta = new Vector2(dotSize * 0.2f, dotSize * 0.2f);
    }

    private static GameObject NewChild(string name, Transform parent)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        return go;
    }

    private static void Stretch(RectTransform rt)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = rt.offsetMax = Vector2.zero;
    }
}
