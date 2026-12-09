using UnityEngine;

// Example consumer: moves a UI element to the gaze point and reports which 3D object is being looked at.
// Put this on a small UI Image (e.g. a ring) inside a Screen Space - Overlay canvas.
public class GazeCursor : MonoBehaviour
{
    public Camera worldCamera;          // leave empty to use Camera.main
    public float maxRayDistance = 100f;

    private RectTransform rect;
    private GameObject lookedAt;

    void Start()
    {
        rect = GetComponent<RectTransform>();
        if (worldCamera == null) worldCamera = Camera.main;
    }

    void Update()
    {
        var gaze = GazeService.Instance;
        bool show = gaze != null && gaze.HasGaze;
        foreach (var g in GetComponentsInChildren<UnityEngine.UI.Graphic>()) g.enabled = show;
        if (!show) return;

        // Overlay canvas: screen pixels map directly to position.
        rect.position = gaze.ScreenPosition;

        // What 3D object is under the gaze point? (needs colliders on targets)
        Ray ray = worldCamera.ScreenPointToRay(gaze.ScreenPosition);
        GameObject hit = Physics.Raycast(ray, out RaycastHit info, maxRayDistance) ? info.collider.gameObject : null;
        if (hit != lookedAt)
        {
            lookedAt = hit;
            if (hit != null) Debug.Log("Looking at: " + hit.name);
        }
    }
}
