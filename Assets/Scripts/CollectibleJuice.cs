using UnityEngine;
using Unity.Cinemachine; // Cinemachine 2.x: cambiar por "using Cinemachine;"


[RequireComponent(typeof(Collider))]
public class CollectibleJuice : MonoBehaviour
{
    [Header("Detección")]
    [SerializeField] private string playerTag = "Player";

    [Header("Efectos")]
    [SerializeField] private GameObject collectEffectPrefab;   // Prefab con ParticleSystem (Stop Action: Destroy)
    [SerializeField] private AudioClip collectSound;           // Opcional
    [SerializeField, Range(0f, 1f)] private float soundVolume = 0.8f;
    [SerializeField] private float shakeForce = 0.5f;          // Intensidad del screen shake

    private CinemachineImpulseSource impulseSource;
    private bool collected;

    private void Awake()
    {
        // Opcional: si el prefab no tiene Impulse Source, simplemente no hay shake
        TryGetComponent(out impulseSource);
    }

    private void OnTriggerEnter(Collider other)
    {
        // Evita disparar el efecto dos veces o por objetos que no son el jugador
        if (collected || !other.CompareTag(playerTag)) return;
        collected = true;

        // 1. Partículas: se instancian aparte, así sobreviven aunque la moneda se destruya
        if (collectEffectPrefab != null)
            Instantiate(collectEffectPrefab, transform.position, Quaternion.identity);

        // 2. Screen shake
        if (impulseSource != null)
            impulseSource.GenerateImpulseWithForce(shakeForce);

        if (collectSound != null)
            AudioSource.PlayClipAtPoint(collectSound, transform.position, soundVolume);

        // 4. Squash & stretch en el jugador
        SquashStretch squash = other.GetComponentInChildren<SquashStretch>();
        if (squash != null)
            squash.Play();
    }
}
