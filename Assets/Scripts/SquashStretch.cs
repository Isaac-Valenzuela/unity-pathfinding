using UnityEngine;


public class SquashStretch : MonoBehaviour
{
    [SerializeField] private float amount = 0.15f;     // 0.15 = 15 % de deformación
    [SerializeField] private float duration = 0.25f;   // Segundos que dura el efecto

    private Vector3 baseScale;
    private float timer;
    private bool playing;

    private void Awake()
    {
        baseScale = transform.localScale;
    }

    public void Play()
    {
        Debug.Log("SquashStretch.Play llamado");
        timer = 0f;
        playing = true;
    }

    private void Update()
    {
        if (!playing) return;

        timer += Time.deltaTime;
        float t = timer / duration;

        if (t >= 1f)
        {
            transform.localScale = baseScale;
            playing = false;
            return;
        }

        // Onda 0 → 1 → 0: sube hasta el máximo y regresa suavemente
        float wave = Mathf.Sin(t * Mathf.PI);
        float stretch = wave * amount;

        transform.localScale = new Vector3(
            baseScale.x * (1f - stretch * 0.5f),   // Se estrecha
            baseScale.y * (1f + stretch),          // Se estira
            baseScale.z * (1f - stretch * 0.5f));
    }
}
