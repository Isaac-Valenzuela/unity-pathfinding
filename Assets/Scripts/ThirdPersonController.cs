using UnityEngine;
using UnityEngine.InputSystem;

[RequireComponent(typeof(CharacterController))]
public class ThirdPersonController : MonoBehaviour
{
    private Animator animator;
    private CharacterController controller;

    private Vector2 moveInput;
    private float verticalVelocity;

    private static readonly int SpeedHash = Animator.StringToHash("Speed");

    [SerializeField] private float walkSpeed = 4f;
    [SerializeField] private float rotationSpeed = 10f;
    [SerializeField] private float gravity = -9.81f;
    [SerializeField] private Transform cameraTransform;

    void Start()
    {
        animator = GetComponent<Animator>();
        controller = GetComponent<CharacterController>();

        if (cameraTransform == null && Camera.main != null)
        {
            cameraTransform = Camera.main.transform;
        }
    }

    void Update()
    {
        MoveCharacter();
    }

    // Llamado automáticamente por Player Input (Behavior: Send Messages)
    public void OnMove(InputValue value)
    {
        moveInput = value.Get<Vector2>();
        Debug.Log("OnMove: " + moveInput);
    }

    private void MoveCharacter()
    {
        if (cameraTransform == null) return;

        // Direcciones de la cámara aplanadas al plano XZ
        Vector3 cameraForward = cameraTransform.forward;
        Vector3 cameraRight = cameraTransform.right;
        cameraForward.y = 0f;
        cameraRight.y = 0f;
        cameraForward.Normalize();
        cameraRight.Normalize();

        Vector3 moveDirection = cameraForward * moveInput.y + cameraRight * moveInput.x;
        bool isMoving = moveDirection.sqrMagnitude > 0.01f;

        // Movimiento horizontal
        Vector3 velocity = Vector3.zero;
        if (isMoving)
        {
            velocity = moveDirection.normalized * walkSpeed;

            Quaternion targetRotation = Quaternion.LookRotation(moveDirection);
            transform.rotation = Quaternion.Slerp(
                transform.rotation, targetRotation, rotationSpeed * Time.deltaTime);
        }

        // Gravedad
        if (controller.isGrounded && verticalVelocity < 0f)
        {
            verticalVelocity = -2f;
        }
        verticalVelocity += gravity * Time.deltaTime;
        velocity.y = verticalVelocity;

        controller.Move(velocity * Time.deltaTime);

        // Animación (parámetro Float "Speed" del Animator)
        if (animator != null)
        {
            float animSpeed = Mathf.Clamp01(moveInput.magnitude);
            animator.SetFloat(SpeedHash, animSpeed, 0.1f, Time.deltaTime);
        }
    }
}