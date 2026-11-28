using System.Collections;
using UnityEngine;
using UnityEngine.AI;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace UrbanOps
{
    /// <summary>
    /// Barricada / vehículo móvil con NavMeshObstacle en modo Carving.
    /// Alterna entre "bloqueando" (posición inicial) y "abierto" (posición + offset).
    /// Al moverse recorta el NavMesh en tiempo real y obliga a los guardias a
    /// recalcular su ruta, por ejemplo rodeando la manzana.
    ///
    /// IMPORTANTE: el objeto debe EXCLUIRSE del bake (NavMeshModifier > Ignore From Build);
    /// si no, quedaría "horneado" como un agujero permanente. El asistente
    /// 'Urban Ops' lo hace automáticamente.
    /// </summary>
    [RequireComponent(typeof(NavMeshObstacle))]
    [DisallowMultipleComponent]
    public class DynamicRoadblock : MonoBehaviour
    {
        public enum RoadblockMode
        {
            TimedCycle, // Se abre y se cierra sola cada X segundos.
            Manual      // Solo con Open() / Close() / Toggle() (p. ej. desde un UnityEvent).
        }

        #region Inspector

        [Header("Comportamiento")]
        [SerializeField] private RoadblockMode mode = RoadblockMode.TimedCycle;
        [Tooltip("true = empieza bloqueando el paso (en la posición donde la colocaste).")]
        [SerializeField] private bool startBlocking = true;
        [Tooltip("Desplazamiento hasta la posición ABIERTA. Debe ser mayor que el ancho del paso.")]
        [SerializeField] private Vector3 openOffset = new Vector3(7f, 0f, 0f);
        [Tooltip("true = el offset se interpreta en los ejes locales del objeto.")]
        [SerializeField] private bool offsetInLocalSpace = true;
        [SerializeField, Min(0.1f)] private float moveSpeed = 2.5f;
        [SerializeField, Min(0f)] private float blockedHoldTime = 8f;
        [SerializeField, Min(0f)] private float openHoldTime = 8f;
        [Tooltip("Retraso inicial: útil para desfasar varias barricadas.")]
        [SerializeField, Min(0f)] private float initialDelay = 2f;

        [Header("Carving del NavMeshObstacle")]
        [Tooltip("false = el agujero se actualiza MIENTRAS se mueve (más vistoso para el video).")]
        [SerializeField] private bool carveOnlyStationary;
        [SerializeField, Min(0f)] private float carvingMoveThreshold = 0.1f;
        [SerializeField, Min(0f)] private float carvingTimeToStationary = 0.2f;

        [Header("Feedback visual (opcional)")]
        [SerializeField] private Renderer statusRenderer;
        [SerializeField] private Color blockingColor = new Color(0.9f, 0.2f, 0.15f);
        [SerializeField] private Color movingColor = new Color(1f, 0.7f, 0.1f);
        [SerializeField] private Color openColor = new Color(0.25f, 0.8f, 0.35f);

        #endregion

        #region Estado interno

        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorId = Shader.PropertyToID("_Color");

        private NavMeshObstacle obstacle;
        private MaterialPropertyBlock propertyBlock;
        private Vector3 blockingPosition;
        private Vector3 openPosition;
        private Coroutine moveRoutine;

        public bool IsBlocking { get; private set; }
        public bool IsMoving { get; private set; }

        #endregion

        #region Ciclo de vida

        private void Reset()
        {
            // Ajusta el obstáculo a la malla del objeto (coordenadas locales).
            obstacle = GetComponent<NavMeshObstacle>();
            obstacle.shape = NavMeshObstacleShape.Box;
            obstacle.carving = true;

            var meshFilter = GetComponent<MeshFilter>();
            if (meshFilter != null && meshFilter.sharedMesh != null)
            {
                obstacle.center = meshFilter.sharedMesh.bounds.center;
                obstacle.size = meshFilter.sharedMesh.bounds.size;
            }

            statusRenderer = GetComponent<Renderer>();
        }

        private void Awake()
        {
            obstacle = GetComponent<NavMeshObstacle>();
            obstacle.carving = true;
            obstacle.carveOnlyStationary = carveOnlyStationary;
            obstacle.carvingMoveThreshold = carvingMoveThreshold;
            obstacle.carvingTimeToStationary = carvingTimeToStationary;

            propertyBlock = new MaterialPropertyBlock();

            blockingPosition = transform.position;
            openPosition = blockingPosition + GetWorldOffset();

            IsBlocking = startBlocking;
            transform.position = startBlocking ? blockingPosition : openPosition;
            UpdateVisual();
        }

        private void OnEnable()
        {
            if (mode == RoadblockMode.TimedCycle)
            {
                StartCoroutine(CycleLoop());
            }
        }

        private void OnDisable()
        {
            StopAllCoroutines();
            moveRoutine = null;
            IsMoving = false;
        }

        #endregion

        #region API pública

        public void Close() => SetBlocking(true);
        public void Open() => SetBlocking(false);
        public void Toggle() => SetBlocking(!IsBlocking);

        #endregion

        #region Lógica

        private void SetBlocking(bool blocking)
        {
            if (blocking == IsBlocking && !IsMoving)
            {
                return;
            }

            IsBlocking = blocking;
            if (moveRoutine != null)
            {
                StopCoroutine(moveRoutine);
            }
            moveRoutine = StartCoroutine(MoveRoutine(blocking ? blockingPosition : openPosition));
        }

        private IEnumerator MoveRoutine(Vector3 target)
        {
            IsMoving = true;
            UpdateVisual();

            while ((transform.position - target).sqrMagnitude > 0.0001f)
            {
                transform.position = Vector3.MoveTowards(transform.position, target, moveSpeed * Time.deltaTime);
                yield return null;
            }

            transform.position = target;
            IsMoving = false;
            moveRoutine = null;
            UpdateVisual();
        }

        private IEnumerator CycleLoop()
        {
            if (initialDelay > 0f)
            {
                yield return new WaitForSeconds(initialDelay);
            }

            while (true)
            {
                yield return new WaitForSeconds(IsBlocking ? blockedHoldTime : openHoldTime);
                Toggle();
                while (IsMoving)
                {
                    yield return null;
                }
            }
        }

        private Vector3 GetWorldOffset()
        {
            return offsetInLocalSpace ? transform.TransformDirection(openOffset) : openOffset;
        }

        private void UpdateVisual()
        {
            if (statusRenderer == null)
            {
                return;
            }

            Color c = IsMoving ? movingColor : (IsBlocking ? blockingColor : openColor);
            statusRenderer.GetPropertyBlock(propertyBlock);
            propertyBlock.SetColor(BaseColorId, c);
            propertyBlock.SetColor(ColorId, c);
            statusRenderer.SetPropertyBlock(propertyBlock);
        }

        #endregion

        #region Gizmos

        private void OnDrawGizmos()
        {
            Vector3 blocking = Application.isPlaying ? blockingPosition : transform.position;
            Vector3 open = Application.isPlaying ? openPosition : transform.position + GetWorldOffset();

            Matrix4x4 previous = Gizmos.matrix;

            Gizmos.color = new Color(blockingColor.r, blockingColor.g, blockingColor.b, 0.9f);
            Gizmos.matrix = Matrix4x4.TRS(blocking, transform.rotation, transform.lossyScale);
            Gizmos.DrawWireCube(Vector3.zero, Vector3.one);

            Gizmos.color = new Color(openColor.r, openColor.g, openColor.b, 0.9f);
            Gizmos.matrix = Matrix4x4.TRS(open, transform.rotation, transform.lossyScale);
            Gizmos.DrawWireCube(Vector3.zero, Vector3.one);

            Gizmos.matrix = previous;
            Gizmos.color = Color.white;
            Gizmos.DrawLine(blocking, open);

#if UNITY_EDITOR
            string state = Application.isPlaying
                ? (IsMoving ? "MOVIÉNDOSE" : (IsBlocking ? "BLOQUEANDO" : "ABIERTA"))
                : mode.ToString();
            Handles.Label(transform.position + Vector3.up * (transform.lossyScale.y + 0.5f), "Barricada [" + state + "] · Carving");
#endif
        }

        #endregion
    }
}
