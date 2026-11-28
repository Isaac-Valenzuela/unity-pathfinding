using System.Collections;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace UrbanOps
{
    public enum LoopPhase
    {
        Playing,
        Victory,
        Caught
    }

    /// <summary>
    /// Bucle de juego ligero y DESACOPLADO de los scripts de Paco:
    ///  - Victoria: cuando Item_01, Item_02 e Item_03 dejan de estar activos (o se destruyen),
    ///    que es lo que normalmente hace un coleccionable al recogerse. No modifica CollectibleJuice.
    ///  - Derrota: cuando un UrbanGuardAI atrapa a Paco (evento estático) → reinicio rápido.
    ///  - HUD IMGUI con objetivos, fase y estado de los guardias (útil para el video).
    /// </summary>
    [DefaultExecutionOrder(-50)]
    [DisallowMultipleComponent]
    public class GameLoopManager : MonoBehaviour
    {
        public static GameLoopManager Instance { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => Instance = null;

        #region Inspector

        [Header("Jugador (todo opcional)")]
        [SerializeField] private Transform player;
        [SerializeField] private string playerTag = "Player";
        [SerializeField] private string playerName = "Paco";
        [Tooltip("Scripts de Paco a desactivar al terminar (p. ej. su PlayerMovement). " +
                 "Si se deja vacío se intenta desactivar uno llamado 'PlayerMovement'.")]
        [SerializeField] private Behaviour[] disableOnEnd = System.Array.Empty<Behaviour>();

        [Header("Objetivos")]
        [Tooltip("Ítems a recolectar. Si está vacío se buscan por nombre (activos al empezar).")]
        [SerializeField] private GameObject[] items = System.Array.Empty<GameObject>();
        [SerializeField] private string[] itemNames = { "Item_01", "Item_02", "Item_03" };
        [Tooltip("Solo si tus ítems NO se desactivan al recogerse: cuenta como recogido si Paco " +
                 "se acerca a este radio (0 = desactivado).")]
        [SerializeField, Min(0f)] private float proximityFallbackRadius = 0f;

        [Header("Flujo")]
        [SerializeField, Min(0f)] private float restartDelayCaught = 2.5f;
        [SerializeField, Min(0f)] private float restartDelayVictory = 6f;
        [SerializeField] private bool allowManualRestart = true;

        [Header("HUD")]
        [SerializeField] private bool showHud = true;

        #endregion

        #region Estado

        public LoopPhase Phase { get; private set; } = LoopPhase.Playing;
        public int CollectedCount { get; private set; }
        public int TotalItems => trackedItems.Length;
        public float ElapsedTime { get; private set; }

        private GameObject[] trackedItems = System.Array.Empty<GameObject>();
        private bool[] seenActive = System.Array.Empty<bool>();
        private bool[] collected = System.Array.Empty<bool>();

        private string message = "Recoge los 3 objetos sin que los guardias te atrapen.";
        private float messageUntil = 6f;
        private GUIStyle boxStyle;
        private GUIStyle centerStyle;
        private readonly StringBuilder hud = new StringBuilder(256);

        #endregion

        #region Ciclo de vida

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
        }

        private void OnEnable()
        {
            UrbanGuardAI.PlayerCaught += HandlePlayerCaught;
        }

        private void OnDisable()
        {
            UrbanGuardAI.PlayerCaught -= HandlePlayerCaught;
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }
        }

        private void Start()
        {
            ResolvePlayer();
            ResolveItems();
        }

        private void Update()
        {
            if (Phase == LoopPhase.Playing)
            {
                ElapsedTime += Time.deltaTime;
                UpdateCollection();
            }

            if (allowManualRestart && RestartPressed())
            {
                Restart();
            }
        }

        #endregion

        #region Recolección (sin tocar CollectibleJuice)

        private void ResolvePlayer()
        {
            if (player == null && !string.IsNullOrEmpty(playerTag))
            {
                try
                {
                    GameObject byTag = GameObject.FindGameObjectWithTag(playerTag);
                    if (byTag != null)
                    {
                        player = byTag.transform;
                    }
                }
                catch (UnityException)
                {
                    // Tag inexistente: se intenta por nombre.
                }
            }

            if (player == null && !string.IsNullOrEmpty(playerName))
            {
                GameObject byName = GameObject.Find(playerName);
                if (byName != null)
                {
                    player = byName.transform;
                }
            }
        }

        private void ResolveItems()
        {
            var list = new System.Collections.Generic.List<GameObject>();

            if (items != null)
            {
                for (int i = 0; i < items.Length; i++)
                {
                    if (items[i] != null)
                    {
                        list.Add(items[i]);
                    }
                }
            }

            if (list.Count == 0 && itemNames != null)
            {
                for (int i = 0; i < itemNames.Length; i++)
                {
                    GameObject found = GameObject.Find(itemNames[i]);
                    if (found != null)
                    {
                        list.Add(found);
                    }
                    else
                    {
                        Debug.LogWarning($"[GameLoopManager] No se encontró el ítem activo '{itemNames[i]}'. " +
                                         "Arrástralo al campo 'Items'.", this);
                    }
                }
            }

            trackedItems = list.ToArray();
            seenActive = new bool[trackedItems.Length];
            collected = new bool[trackedItems.Length];
        }

        private void UpdateCollection()
        {
            if (trackedItems.Length == 0)
            {
                return;
            }

            int count = 0;
            for (int i = 0; i < trackedItems.Length; i++)
            {
                if (!collected[i])
                {
                    GameObject item = trackedItems[i];

                    if (item == null)
                    {
                        collected[i] = true; // Destruido = recogido.
                    }
                    else if (item.activeInHierarchy)
                    {
                        seenActive[i] = true;
                        if (proximityFallbackRadius > 0f && player != null &&
                            (item.transform.position - player.position).sqrMagnitude <= proximityFallbackRadius * proximityFallbackRadius)
                        {
                            collected[i] = true;
                        }
                    }
                    else if (seenActive[i])
                    {
                        collected[i] = true; // Estaba activo y ahora no: recogido.
                    }
                }

                if (collected[i])
                {
                    count++;
                }
            }

            if (count != CollectedCount)
            {
                CollectedCount = count;
                ShowMessage($"Objeto recogido ({CollectedCount}/{TotalItems})", 2.5f);
            }

            if (CollectedCount >= TotalItems)
            {
                Victory();
            }
        }

        #endregion

        #region Fin de partida

        private void Victory()
        {
            if (Phase != LoopPhase.Playing)
            {
                return;
            }

            Phase = LoopPhase.Victory;
            EndRound();
            ShowMessage($"¡VICTORIA! Recogiste todo en {ElapsedTime:0.0} s  (R para reiniciar)", 999f);
            StartCoroutine(RestartAfterDelay(restartDelayVictory));
        }

        private void HandlePlayerCaught(UrbanGuardAI guard)
        {
            if (Phase != LoopPhase.Playing)
            {
                return;
            }

            Phase = LoopPhase.Caught;
            EndRound();
            ShowMessage("¡Te atraparon! Reiniciando...", restartDelayCaught + 1f);
            StartCoroutine(RestartAfterDelay(restartDelayCaught));
        }

        private void EndRound()
        {
            UrbanGuardAI.FreezeAll();

            if (disableOnEnd != null)
            {
                for (int i = 0; i < disableOnEnd.Length; i++)
                {
                    if (disableOnEnd[i] != null)
                    {
                        disableOnEnd[i].enabled = false;
                    }
                }
            }

            if (player != null && (disableOnEnd == null || disableOnEnd.Length == 0))
            {
                // Sin referencia al tipo (desacoplado): se busca por nombre de clase.
                MonoBehaviour[] behaviours = player.GetComponents<MonoBehaviour>();
                for (int i = 0; i < behaviours.Length; i++)
                {
                    if (behaviours[i] != null && behaviours[i].GetType().Name == "PlayerMovement")
                    {
                        behaviours[i].enabled = false;
                    }
                }
            }
        }

        public void Restart()
        {
            Scene scene = SceneManager.GetActiveScene();
#if UNITY_EDITOR
            if (scene.buildIndex < 0)
            {
                UnityEditor.SceneManagement.EditorSceneManager.LoadSceneInPlayMode(
                    scene.path, new LoadSceneParameters(LoadSceneMode.Single));
                return;
            }
#endif
            SceneManager.LoadScene(scene.buildIndex);
        }

        private IEnumerator RestartAfterDelay(float delay)
        {
            yield return new WaitForSeconds(delay);
            Restart();
        }

        private static bool RestartPressed()
        {
#if ENABLE_INPUT_SYSTEM
            return Keyboard.current != null && Keyboard.current.rKey.wasPressedThisFrame;
#else
            return Input.GetKeyDown(KeyCode.R);
#endif
        }

        private void ShowMessage(string text, float duration)
        {
            message = text;
            messageUntil = Time.time + duration;
        }

        #endregion

        #region HUD

        private void OnGUI()
        {
            if (boxStyle == null)
            {
                boxStyle = new GUIStyle(GUI.skin.box) { alignment = TextAnchor.UpperLeft, fontSize = 13, richText = true };
                centerStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 22, fontStyle = FontStyle.Bold, richText = true };
            }

            if (Time.time < messageUntil && !string.IsNullOrEmpty(message))
            {
                GUI.Label(new Rect(0f, 20f, Screen.width, 40f), "<color=#FFE066>" + message + "</color>", centerStyle);
            }

            if (!showHud)
            {
                return;
            }

            hud.Clear();
            hud.Append("<b>OPERACIÓN CALLEJÓN</b>\n");
            hud.Append("Objetos: <b>").Append(CollectedCount).Append('/').Append(TotalItems).Append("</b>   Tiempo: ")
               .Append(ElapsedTime.ToString("0.0")).Append(" s\n");

            var guards = UrbanGuardAI.AllGuards;
            for (int i = 0; i < guards.Count; i++)
            {
                UrbanGuardAI g = guards[i];
                if (g == null)
                {
                    continue;
                }

                string color;
                switch (g.CurrentState)
                {
                    case UrbanGuardState.Patrol: color = "#77DD77"; break;
                    case UrbanGuardState.Investigate: color = "#FFD24D"; break;
                    default: color = "#FF5555"; break;
                }
                hud.Append(g.name).Append(": <color=").Append(color).Append('>').Append(g.CurrentState).Append("</color>\n");
            }
            hud.Append("<i>R = reiniciar</i>");

            GUI.Box(new Rect(10f, 10f, 260f, 70f + guards.Count * 18f), hud.ToString(), boxStyle);
        }

        #endregion
    }
}
