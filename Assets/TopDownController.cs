using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Top-down character and follow camera in one component. Attach to the player.
/// </summary>
[RequireComponent(typeof(CharacterController))]
public class TopDownController : MonoBehaviour
{
    [Header("References")]
    [Tooltip("Leave empty to use the Main Camera.")]
    [SerializeField] private Camera viewCamera;
    [SerializeField] private Animator animator; // optional

    [Header("Movement")]
    [Min(0)] public float moveSpeed = 6f;
    [Min(0)] public float acceleration = 60f;
    [Min(0)] public float deceleration = 80f;
    [Tooltip("Degrees per second.")]
    [Min(0)] public float turnSpeed = 900f;
    public float gravity = 30f;

    [Header("Dodge")]
    [Min(0)] public float dodgeDistance = 4f;
    [Min(0.05f)] public float dodgeDuration = 0.25f;
    [Min(0)] public float dodgeCooldown = 0.8f;

    [Header("Mouse")]
    public bool holdLeftClickToMove = true;
    [Min(0)] public float clickStopDistance = 0.2f;
    public LayerMask groundMask = ~0;

    [Header("Camera view (editable during Play)")]
    [Min(1)] public float distance = 22f;
    [Range(-180, 180)] public float yaw = 45f;
    [Range(10, 89)] public float pitch = 50f;
    [Range(-45, 45)] public float roll = 0f;
    [Range(10, 90)] public float fieldOfView = 30f;
    public Vector3 targetOffset = Vector3.zero;

    [Header("Camera limits for player control")]
    public Vector2 distanceLimits = new Vector2(10f, 35f);
    public Vector2 pitchLimits = new Vector2(30f, 75f);
    public Vector2 rollLimits = new Vector2(-20f, 20f);

    [Header("Camera player control")]
    public bool allowZoom = true;
    public bool allowYaw = true;
    public bool allowPitch = true;
    public bool allowRoll = false;
    public float yawSpeed = 120f;
    public float pitchSpeed = 45f;
    public float rollSpeed = 30f;
    public float zoomSpeed = 15f;
    public float scrollStep = 2f;

    [Header("Camera smoothing (seconds, 0 = instant)")]
    [Min(0)] public float followSmoothTime = 0.12f;
    [Min(0)] public float viewSmoothTime = 0.1f;

    [Header("Animator parameters (optional)")]
    [SerializeField] private string speedParameter = "Speed";     // float, 0..1
    [SerializeField] private string dodgeParameter = "Dodge";     // trigger

    public bool IsDodging => dodgeTimeLeft > 0f;

    private CharacterController body;
    private InputAction move, aim, dodge, clickMove, mouseAim;
    private InputAction yawAction, pitchAction, rollAction, zoomAction, scrollAction, resetAction;
    private InputAction[] actions;

    private Vector3 planarVelocity, dodgeDirection;
    private float verticalVelocity, dodgeTimeLeft, nextDodgeTime;
    private bool hasSpeedParameter, hasDodgeParameter;
    private readonly RaycastHit[] hits = new RaycastHit[16];

    private float currentYaw, currentPitch, currentRoll, currentDistance;
    private float yawVelocity, pitchVelocity, rollVelocity, distanceVelocity;
    private Vector3 focus, focusVelocity;
    private Vector4 defaultView; // yaw, pitch, roll, distance

    // ---------- Setup ----------

    private void Awake()
    {
        body = GetComponent<CharacterController>();
        if (viewCamera == null) viewCamera = Camera.main;
        if (viewCamera == null)
        {
            Debug.LogError("TopDownController needs a camera tagged MainCamera or one assigned.", this);
            enabled = false;
            return;
        }

        CreateActions();
        FindAnimatorParameters();
        defaultView = new Vector4(yaw, pitch, roll, distance);
        SnapCamera();
    }

    private void CreateActions()
    {
        move = new InputAction("Move", InputActionType.Value, expectedControlType: "Vector2");
        move.AddCompositeBinding("2DVector")
            .With("Up", "<Keyboard>/w").With("Down", "<Keyboard>/s")
            .With("Left", "<Keyboard>/a").With("Right", "<Keyboard>/d");
        move.AddCompositeBinding("2DVector")
            .With("Up", "<Keyboard>/upArrow").With("Down", "<Keyboard>/downArrow")
            .With("Left", "<Keyboard>/leftArrow").With("Right", "<Keyboard>/rightArrow");
        move.AddBinding("<Gamepad>/leftStick").WithProcessor("stickDeadzone");

        aim = new InputAction("Aim", InputActionType.Value, expectedControlType: "Vector2");
        aim.AddBinding("<Gamepad>/rightStick").WithProcessor("stickDeadzone");

        dodge = new InputAction("Dodge", InputActionType.Button);
        dodge.AddBinding("<Keyboard>/space");
        dodge.AddBinding("<Gamepad>/buttonEast");

        clickMove = new InputAction("ClickMove", InputActionType.Button, "<Mouse>/leftButton");
        mouseAim = new InputAction("MouseAim", InputActionType.Button, "<Mouse>/rightButton");

        yawAction = Axis("Yaw",
            ("<Keyboard>/q", "<Keyboard>/e"),
            ("<Gamepad>/leftShoulder", "<Gamepad>/rightShoulder"));
        pitchAction = Axis("Pitch",
            ("<Keyboard>/pageDown", "<Keyboard>/pageUp"),
            ("<Gamepad>/dpad/left", "<Gamepad>/dpad/right"));
        rollAction = Axis("Roll",
            ("<Keyboard>/z", "<Keyboard>/c"),
            ("<Gamepad>/leftTrigger", "<Gamepad>/rightTrigger"));
        // Positive moves the camera farther away.
        zoomAction = Axis("Zoom",
            ("<Keyboard>/equals", "<Keyboard>/minus"),
            ("<Gamepad>/dpad/up", "<Gamepad>/dpad/down"));

        scrollAction = new InputAction("Scroll", InputActionType.PassThrough, "<Mouse>/scroll/y");
        resetAction = new InputAction("Reset", InputActionType.Button);
        resetAction.AddBinding("<Keyboard>/home");
        resetAction.AddBinding("<Gamepad>/rightStickPress");

        actions = new[]
        {
            move, aim, dodge, clickMove, mouseAim,
            yawAction, pitchAction, rollAction, zoomAction, scrollAction, resetAction
        };
    }

    private static InputAction Axis(string name, params (string negative, string positive)[] pairs)
    {
        var action = new InputAction(name, InputActionType.Value);
        foreach (var pair in pairs)
        {
            action.AddCompositeBinding("1DAxis")
                .With("Negative", pair.negative)
                .With("Positive", pair.positive);
        }
        return action;
    }

    private void FindAnimatorParameters()
    {
        if (animator == null) return;
        foreach (AnimatorControllerParameter p in animator.parameters)
        {
            if (p.name == speedParameter && p.type == AnimatorControllerParameterType.Float)
                hasSpeedParameter = true;
            if (p.name == dodgeParameter && p.type == AnimatorControllerParameterType.Trigger)
                hasDodgeParameter = true;
        }
    }

    private void OnEnable()
    {
        if (actions == null) return;
        foreach (InputAction action in actions) action.Enable();
    }

    private void OnDisable()
    {
        if (actions == null) return;
        foreach (InputAction action in actions) action.Disable();
        planarVelocity = Vector3.zero;
        dodgeTimeLeft = 0f;
    }

    private void OnDestroy()
    {
        if (actions == null) return;
        foreach (InputAction action in actions) action.Dispose();
    }

    // ---------- Character ----------

    private void Update()
    {
        float dt = Time.deltaTime;
        if (dt <= 0f) return; // paused

        Vector3 wish = ToWorld(Vector2.ClampMagnitude(move.ReadValue<Vector2>(), 1f));

        // Keys and stick take priority over the mouse.
        if (wish == Vector3.zero && holdLeftClickToMove && clickMove.IsPressed())
            wish = ClickDirection();

        if (dodge.WasPressedThisFrame() && !IsDodging && Time.time >= nextDodgeTime)
            StartDodge(wish);

        Vector3 frameMove;
        if (IsDodging)
        {
            // Clamp the last step so the dodge covers the same distance at any frame rate.
            float step = Mathf.Min(dt, dodgeTimeLeft);
            frameMove = dodgeDirection * (dodgeDistance / dodgeDuration * step);
            dodgeTimeLeft -= dt;
        }
        else
        {
            float rate = wish.sqrMagnitude > 0f ? acceleration : deceleration;
            planarVelocity = Vector3.MoveTowards(planarVelocity, wish * moveSpeed, rate * dt);
            frameMove = planarVelocity * dt;
            Turn(wish, dt);
        }

        if (body.isGrounded && verticalVelocity < 0f) verticalVelocity = -2f;
        verticalVelocity -= gravity * dt;
        frameMove.y = verticalVelocity * dt;

        body.Move(frameMove);

        if (hasSpeedParameter)
        {
            Vector3 v = body.velocity;
            v.y = 0f;
            float normalized = moveSpeed > 0f ? Mathf.Clamp01(v.magnitude / moveSpeed) : 0f;
            animator.SetFloat(speedParameter, normalized, 0.08f, dt);
        }
    }

    /// <summary>Converts screen-style input (x right, y up) to a world direction.</summary>
    private Vector3 ToWorld(Vector2 input)
    {
        // Undo camera roll first, so "up" on the stick stays "up" on screen.
        Vector3 unrolled = Quaternion.Euler(0f, 0f, currentRoll) * new Vector3(input.x, input.y, 0f);
        return Quaternion.Euler(0f, currentYaw, 0f) * new Vector3(unrolled.x, 0f, unrolled.y);
    }

    private void Turn(Vector3 moveDirection, float dt)
    {
        Vector3 facing = moveDirection;
        Vector2 stick = aim.ReadValue<Vector2>();

        if (stick.sqrMagnitude > 0.04f)
        {
            facing = ToWorld(stick);
        }
        else if (mouseAim.IsPressed() && TryGetCursorOnPlane(body.bounds.center.y, out Vector3 point))
        {
            facing = point - transform.position;
        }

        facing.y = 0f;
        if (facing.sqrMagnitude < 0.001f) return;

        transform.rotation = Quaternion.RotateTowards(
            transform.rotation, Quaternion.LookRotation(facing), turnSpeed * dt);
    }

    private void StartDodge(Vector3 wish)
    {
        dodgeDirection = wish.sqrMagnitude > 0.01f ? wish.normalized : transform.forward;
        dodgeTimeLeft = dodgeDuration;
        nextDodgeTime = Time.time + dodgeCooldown;
        planarVelocity = dodgeDirection * moveSpeed;
        transform.rotation = Quaternion.LookRotation(dodgeDirection);
        if (hasDodgeParameter) animator.SetTrigger(dodgeParameter);
    }

    // ---------- Mouse ----------

    private Vector3 ClickDirection()
    {
        if (!TryGetCursorOnGround(out Vector3 point)) return Vector3.zero;

        Vector3 delta = point - transform.position;
        delta.y = 0f;
        return delta.magnitude > clickStopDistance ? delta.normalized : Vector3.zero;
    }

    private bool TryGetCursorRay(out Ray ray)
    {
        ray = default;
        if (Mouse.current == null) return false;
        ray = viewCamera.ScreenPointToRay(Mouse.current.position.ReadValue());
        return true;
    }

    private bool TryGetCursorOnGround(out Vector3 point)
    {
        point = default;
        if (!TryGetCursorRay(out Ray ray)) return false;

        int count = Physics.RaycastNonAlloc(ray, hits, 500f, groundMask, QueryTriggerInteraction.Ignore);
        float nearest = float.MaxValue;
        for (int i = 0; i < count; i++)
        {
            if (hits[i].transform.IsChildOf(transform) || hits[i].distance >= nearest) continue;
            nearest = hits[i].distance;
            point = hits[i].point;
        }

        // Nothing hit (cursor over a gap): fall back to a plane at foot height.
        return nearest < float.MaxValue || TryGetCursorOnPlane(body.bounds.min.y, out point);
    }

    private bool TryGetCursorOnPlane(float height, out Vector3 point)
    {
        point = default;
        if (!TryGetCursorRay(out Ray ray)) return false;

        var plane = new Plane(Vector3.up, new Vector3(0f, height, 0f));
        if (!plane.Raycast(ray, out float enter)) return false;
        point = ray.GetPoint(enter);
        return true;
    }

    // ---------- Camera ----------

    private void LateUpdate()
    {
        if (Time.deltaTime > 0f)
        {
            ReadCameraInput(Time.unscaledDeltaTime);

            currentYaw = Mathf.SmoothDampAngle(currentYaw, yaw, ref yawVelocity, viewSmoothTime);
            currentPitch = Mathf.SmoothDamp(currentPitch, pitch, ref pitchVelocity, viewSmoothTime);
            currentRoll = Mathf.SmoothDamp(currentRoll, roll, ref rollVelocity, viewSmoothTime);
            currentDistance = Mathf.SmoothDamp(currentDistance, distance, ref distanceVelocity, viewSmoothTime);
            focus = Vector3.SmoothDamp(focus, transform.position + targetOffset,
                ref focusVelocity, followSmoothTime);
        }
        ApplyCamera();
    }

    private void ReadCameraInput(float dt)
    {
        if (allowYaw)
            yaw = Mathf.DeltaAngle(0f, yaw + yawAction.ReadValue<float>() * yawSpeed * dt);

        // Limits apply only when the player changes a value, so Inspector values are respected.
        if (allowPitch)
            pitch = Nudge(pitch, pitchAction.ReadValue<float>() * pitchSpeed * dt, pitchLimits);
        if (allowRoll)
            roll = Nudge(roll, rollAction.ReadValue<float>() * rollSpeed * dt, rollLimits);

        if (allowZoom)
        {
            float change = zoomAction.ReadValue<float>() * zoomSpeed * dt;
            float scroll = scrollAction.ReadValue<float>();
            // Sign only: scroll magnitude differs between platforms.
            if (scrollAction.WasPerformedThisFrame() && Mathf.Abs(scroll) > 0.01f)
                change -= Mathf.Sign(scroll) * scrollStep;
            distance = Nudge(distance, change, distanceLimits);
        }

        if (resetAction.WasPressedThisFrame()) ResetView();
    }

    private static float Nudge(float value, float change, Vector2 limits)
    {
        return change == 0f ? value : Mathf.Clamp(value + change, limits.x, limits.y);
    }

    private void ApplyCamera()
    {
        Quaternion rotation = Quaternion.Euler(currentPitch, currentYaw, currentRoll);
        viewCamera.fieldOfView = fieldOfView;
        viewCamera.transform.SetPositionAndRotation(
            focus - rotation * Vector3.forward * currentDistance, rotation);
    }

    /// <summary>Change the view from other scripts, e.g. a boss arena trigger.</summary>
    public void SetView(float newYaw, float newPitch, float newRoll, float newDistance)
    {
        yaw = newYaw;
        pitch = newPitch;
        roll = newRoll;
        distance = newDistance;
    }

    public void ResetView()
    {
        SetView(defaultView.x, defaultView.y, defaultView.z, defaultView.w);
    }

    /// <summary>Jump the camera straight to the player, e.g. after a teleport.</summary>
    public void SnapCamera()
    {
        currentYaw = yaw;
        currentPitch = pitch;
        currentRoll = roll;
        currentDistance = distance;
        yawVelocity = pitchVelocity = rollVelocity = distanceVelocity = 0f;
        focusVelocity = Vector3.zero;
        focus = transform.position + targetOffset;
        ApplyCamera();
    }
}