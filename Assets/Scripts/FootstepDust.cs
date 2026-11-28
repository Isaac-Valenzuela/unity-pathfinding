using UnityEngine;


[RequireComponent(typeof(CharacterController))]
public class FootstepDust : MonoBehaviour
{
    [Header("Referencias")]
    [SerializeField] private ParticleSystem dust;          // Si se deja vacío, busca uno en los hijos

    [Header("Ajustes")]
    [SerializeField] private float minSpeed = 0.5f;        // Velocidad mínima para soltar polvo
    [SerializeField] private float emissionRate = 25f;     // Partículas por segundo al caminar

    private CharacterController controller;
    private ParticleSystem.EmissionModule emission;

    private void Awake()
    {
        controller = GetComponent<CharacterController>();

        if (dust == null)
            dust = GetComponentInChildren<ParticleSystem>();

        if (dust != null)
            emission = dust.emission;
        else
            Debug.LogWarning("FootstepDust: no hay ParticleSystem asignado.", this);
    }

    private void Update()
    {
        if (dust == null) return;

        // Solo velocidad horizontal (ignoramos la gravedad)
        Vector3 horizontalVelocity = controller.velocity;
        horizontalVelocity.y = 0f;

        bool walking = controller.isGrounded && horizontalVelocity.magnitude > minSpeed;
        emission.rateOverTime = walking ? emissionRate : 0f;
    }
}
