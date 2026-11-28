using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Rendering;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace UrbanOps
{
    /// <summary>Estados de la Máquina de Estados Finita (FSM) del guardia urbano.</summary>
    public enum UrbanGuardState
    {
        Patrol,       // Recorre waypoints entre los edificios a velocidad moderada.
        Investigate,  // Va a la última posición vista, mira alrededor y vuelve a patrullar.
        Chase         // Persigue a Paco recalculando la ruta en tiempo real.
    }

    /// <summary>Costo de un área de navegación según el "modo mental" del guardia.</summary>
    [Serializable]
    public struct AreaCostEntry
    {
        [Tooltip("Nombre EXACTO del área (Window > AI > Navigation > Areas), p. ej. 'Obra'.")]
        public string areaName;
        [Tooltip("Costo en Patrulla/Investigación. Unity exige >= 1. Alto = rodea la zona.")]
        public float calmCost;
        [Tooltip("Costo en Persecución. Bajo = acepta cruzar la zona si es más corto.")]
        public float chaseCost;
    }

    /// <summary>
    /// Guardia / dron de seguridad para "Operación Callejón".
    ///
    /// - FSM: Patrullar → (ve a Paco) → Perseguir → (lo pierde) → Investigar → Patrullar.
    /// - Detección: cono de visión + Physics.Raycast que los edificios bloquean.
    /// - Velocidad balanceada: se calcula como RATIO de la velocidad de caminata de Paco
    ///   (medida en vivo), de modo que el jugador pueda escapar doblando esquinas.
    /// - Costos de área por estado (zona de obra) vía NavMeshAgent.SetAreaCost.
    /// - Visualización: Gizmos (Scene) + LineRenderers autogenerados (Game) de la ruta
    ///   (NavMeshPath) y del cono de visión recortado por los edificios.
    /// - Desacoplado: no depende de PlayerMovement ni de los ítems. Solo necesita el
    ///   Transform de Paco (referencia, tag o nombre).
    /// </summary>
    [RequireComponent(typeof(NavMeshAgent))]
    [DisallowMultipleComponent]
    public class UrbanGuardAI : MonoBehaviour
    {
        #region Estáticos (registro y eventos)

        private static readonly List<UrbanGuardAI> allGuards = new List<UrbanGuardAI>();
        private static Material lineMaterial;

        /// <summary>Guardias activos en escena (sin usar FindObjectsOfType).</summary>
        public static IReadOnlyList<UrbanGuardAI> AllGuards => allGuards;

        /// <summary>Se dispara cuando un guardia atrapa a Paco. Lo escucha GameLoopManager.</summary>
        public static event Action<UrbanGuardAI> PlayerCaught;

        /// <summary>(guardia, estadoAnterior, estadoNuevo)</summary>
        public static event Action<UrbanGuardAI, UrbanGuardState, UrbanGuardState> StateChanged;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            allGuards.Clear();
            PlayerCaught = null;
            StateChanged = null;
            lineMaterial = null;
        }

        /// <summary>Detiene a todos los guardias (victoria o derrota).</summary>
        public static void FreezeAll()
        {
            for (int i = 0; i < allGuards.Count; i++)
            {
                if (allGuards[i] != null)
                {
                    allGuards[i].Freeze();
                }
            }
        }

        #endregion

        #region Inspector

        [Header("Referencias (todas opcionales)")]
        [Tooltip("Transform de Paco. Si está vacío se busca por tag y luego por nombre.")]
        [SerializeField] private Transform player;
        [SerializeField] private string playerTag = "Player";
        [SerializeField] private string playerName = "Paco";
        [Tooltip("Punto de los ojos. Si está vacío se usa la altura 'Eye Height'.")]
        [SerializeField] private Transform eyes;
        [SerializeField, Min(0f)] private float eyeHeight = 1.7f;
        [Tooltip("Altura sobre los pies de Paco a la que apunta el raycast de visión.")]
        [SerializeField, Min(0f)] private float targetHeight = 1.0f;
        [Tooltip("Renderer opcional que cambia de color según el estado (luz del dron, casco...).")]
        [SerializeField] private Renderer stateIndicator;

        [Header("Patrullaje")]
        [SerializeField] private Transform[] waypoints = Array.Empty<Transform>();
        [Tooltip("true = ida y vuelta. false = circuito cerrado.")]
        [SerializeField] private bool pingPong;
        [SerializeField, Min(0f)] private float waypointWaitTime = 1.2f;

        [Header("Balance de velocidad (Paco solo camina)")]
        [Tooltip("Velocidad de caminata de Paco (m/s). Se usa si no hay calibración automática.")]
        [SerializeField, Min(0.1f)] private float playerWalkSpeed = 3.5f;
        [Tooltip("Mide la velocidad real de Paco en juego y la usa en lugar del valor anterior.")]
        [SerializeField] private bool autoCalibrate = true;
        [SerializeField, Range(0.2f, 1f)] private float patrolRatio = 0.55f;
        [SerializeField, Range(0.3f, 1.2f)] private float investigateRatio = 0.75f;
        [Tooltip("Al empezar la persecución el guardia es MÁS LENTO que Paco (ventaja inicial).")]
        [SerializeField, Range(0.4f, 1.2f)] private float chaseStartRatio = 0.8f;
        [Tooltip("Tras 'Chase Ramp Time' segundos con contacto sube a este ratio. " +
                 "< 1 = Paco puede huir en línea recta; el guardia gana terreno cortando esquinas. " +
                 "Sube a 1.0-1.08 si resulta demasiado fácil.")]
        [SerializeField, Range(0.5f, 1.4f)] private float chaseMaxRatio = 0.95f;
        [SerializeField, Min(0.1f)] private float chaseRampTime = 5f;
        [SerializeField, Min(1f)] private float maxCalibratedSpeed = 8f;

        [Header("Movimiento del NavMeshAgent (se aplican al cambiar de estado)")]
        [SerializeField, Min(1f)] private float calmAcceleration = 8f;
        [SerializeField, Min(1f)] private float calmAngularSpeed = 200f;
        [SerializeField, Min(0f)] private float patrolStoppingDistance = 0.4f;
        [SerializeField, Min(1f)] private float chaseAcceleration = 14f;
        [SerializeField, Min(1f)] private float chaseAngularSpeed = 300f;
        [SerializeField, Min(0f)] private float chaseStoppingDistance = 0.8f;

        [Header("Visión")]
        [SerializeField, Min(1f)] private float viewDistance = 14f;
        [SerializeField, Range(20f, 180f)] private float viewAngle = 100f;
        [Tooltip("Radio de 'sexto sentido': ignora el ángulo (sigue necesitando línea de visión).")]
        [SerializeField, Min(0f)] private float closeSenseRadius = 2f;
        [Tooltip("Capas que BLOQUEAN la visión: los edificios (capa 'Buildings').")]
        [SerializeField] private LayerMask visionBlockers;
        [Tooltip("Tiempo con Paco a la vista antes de empezar a perseguir (el guardia se detiene y lo mira).")]
        [SerializeField, Min(0f)] private float reactionTime = 0.4f;

        [Header("Persecución")]
        [SerializeField, Min(0.05f)] private float repathInterval = 0.2f;
        [SerializeField, Min(0f)] private float predictionTime = 0.5f;
        [Tooltip("Tiempo sin ver a Paco antes de pasar a Investigar.")]
        [SerializeField, Min(0f)] private float loseSightGraceTime = 1.2f;
        [SerializeField, Min(0f)] private float lostTargetPredictionTime = 1f;
        [SerializeField, Min(0.1f)] private float catchDistance = 1.2f;

        [Header("Investigación")]
        [SerializeField, Min(0.5f)] private float lookAroundTime = 3f;
        [SerializeField, Min(0f)] private float lookAroundSpeed = 150f;
        [SerializeField, Min(1f)] private float investigateTimeout = 20f;

        [Header("Costos de área (zona de obra / terreno irregular)")]
        [SerializeField] private AreaCostEntry[] areaCosts =
        {
            new AreaCostEntry { areaName = "Obra", calmCost = 30f, chaseCost = 3f }
        };
        [Tooltip("En Patrulla/Investigación el guardia NO PUEDE entrar en estas áreas (solo en persecución). " +
                 "Úsalo si la zona cubre todo el ancho de la avenida y quieres que la rodee sí o sí.")]
        [SerializeField] private bool forbidZonesInCalm;

        [Header("Anti-atascos y colocación")]
        [SerializeField, Min(0.2f)] private float stuckTimeout = 1.5f;
        [Tooltip("Si el guardia nace fuera del NavMesh, se recoloca en el punto navegable más cercano dentro de este radio.")]
        [SerializeField, Min(0.5f)] private float spawnSearchRadius = 8f;

        [Header("Visualización")]
        [SerializeField] private bool drawGizmos = true;
        [Tooltip("Crea LineRenderers para ver ruta y cono en la vista Game (ideal para el video).")]
        [SerializeField] private bool showLinesInGame = true;
        [SerializeField, Min(0.01f)] private float lineWidth = 0.1f;
        [SerializeField, Min(0f)] private float lineLift = 0.3f;
        [SerializeField] private Color patrolColor = new Color(0.2f, 0.9f, 0.35f);
        [SerializeField] private Color investigateColor = new Color(1f, 0.8f, 0.1f);
        [SerializeField] private Color chaseColor = new Color(1f, 0.15f, 0.15f);

        #endregion

        #region Estado interno

        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorId = Shader.PropertyToID("_Color");

        private NavMeshAgent agent;
        private NavMeshPath scratchPath;
        private readonly Vector3[] cornerBuffer = new Vector3[64];
        private int[] areaIndices = Array.Empty<int>();
        private MaterialPropertyBlock propertyBlock;
        private LineRenderer pathLine;
        private LineRenderer coneLine;
        private Vector3[] conePoints;
        private float visualTimer;

        private UrbanGuardState currentState = UrbanGuardState.Patrol;
        private float stateTimer;
        private int waypointIndex;
        private int patrolDirection = 1;
        private float waitTimer;

        private bool isPlayerVisible;
        private float seenTimer;
        private float lastSeenTime = -999f;
        private Vector3 lastKnownPosition;
        private Vector3 lastKnownVelocity;
        private Vector3 previousPlayerPosition;
        private Vector3 playerVelocity;
        private float observedPlayerSpeed;
        private float movingTime;

        private Vector3 investigatePoint;
        private bool reachedInvestigatePoint;
        private float scanTimer;
        private float repathTimer;
        private float stuckTimer;
        private float placementRetryTimer;
        private bool frozen;
        private bool caught;

#if UNITY_EDITOR
        private static GUIStyle labelStyle;
#endif

        #endregion

        #region Propiedades públicas

        public UrbanGuardState CurrentState => currentState;
        public bool IsPlayerVisible => isPlayerVisible;
        public bool HasCaughtPlayer => caught;

        /// <summary>Velocidad de Paco usada como referencia (medida o configurada).</summary>
        public float ReferencePlayerSpeed =>
            autoCalibrate && movingTime >= 2f && observedPlayerSpeed >= 0.5f ? observedPlayerSpeed : playerWalkSpeed;

        private bool HasWaypoints => waypoints != null && waypoints.Length > 0;
        private Vector3 EyePosition => eyes != null ? eyes.position : transform.position + Vector3.up * eyeHeight;

        #endregion

        #region Ciclo de vida

        /// <summary>Restablece SOLO el balance (velocidades y costos); no toca referencias ni waypoints.</summary>
        [ContextMenu("Aplicar balance recomendado")]
        public void ApplyRecommendedBalance()
        {
            autoCalibrate = true;
            patrolRatio = 0.55f;
            investigateRatio = 0.75f;
            chaseStartRatio = 0.8f;
            chaseMaxRatio = 0.95f;
            chaseRampTime = 5f;
            areaCosts = new[] { new AreaCostEntry { areaName = "Obra", calmCost = 30f, chaseCost = 3f } };
#if UNITY_EDITOR
            EditorUtility.SetDirty(this);
#endif
        }

        private void Reset()
        {
            // Valores por defecto al añadir el componente desde el editor.
            visionBlockers = LayerMask.GetMask("Buildings");
            NavMeshAgent a = GetComponent<NavMeshAgent>();
            if (a != null)
            {
                a.radius = 0.4f;
                a.height = 1.8f;
                a.acceleration = calmAcceleration;
                a.angularSpeed = calmAngularSpeed;
                a.stoppingDistance = patrolStoppingDistance;
                a.autoBraking = true;
                a.obstacleAvoidanceType = ObstacleAvoidanceType.HighQualityObstacleAvoidance;
            }
        }

        private void Awake()
        {
            agent = GetComponent<NavMeshAgent>();
            agent.obstacleAvoidanceType = ObstacleAvoidanceType.HighQualityObstacleAvoidance;
            agent.avoidancePriority = UnityEngine.Random.Range(40, 61);

            scratchPath = new NavMeshPath();
            propertyBlock = new MaterialPropertyBlock();

            ResolvePlayer();
            CacheAreaIndices();

            if (visionBlockers.value == 0)
            {
                Debug.LogWarning($"[{name}] 'Vision Blockers' está vacío: los edificios NO bloquearán la visión. " +
                                 "Asigna la capa 'Buildings'.", this);
            }
        }

        private void OnEnable()
        {
            if (!allGuards.Contains(this))
            {
                allGuards.Add(this);
            }
        }

        private void OnDisable()
        {
            allGuards.Remove(this);
        }

        private void Start()
        {
            if (!EnsureOnNavMesh())
            {
                Debug.LogWarning($"[{name}] No hay NavMesh a menos de {spawnSearchRadius} m. " +
                                 "Haz el Bake (Urban Ops > 4) y revisa que el suelo (Terrain) esté horneado. " +
                                 "Se reintentará cada segundo.", this);
            }

            if (showLinesInGame)
            {
                pathLine = CreateLine("PathLine");
                coneLine = CreateLine("VisionConeLine");
            }

            ChangeState(UrbanGuardState.Patrol, true);
        }

        private void Update()
        {
            if (frozen || caught)
            {
                return;
            }

            float dt = Time.deltaTime;
            stateTimer += dt;

            UpdatePerception(dt);

            if (!agent.isOnNavMesh)
            {
                placementRetryTimer -= dt;
                if (placementRetryTimer <= 0f)
                {
                    placementRetryTimer = 1f;
                    if (EnsureOnNavMesh())
                    {
                        ChangeState(UrbanGuardState.Patrol, true); // Ya hay NavMesh: arranca la patrulla.
                    }
                }
            }
            else
            {
                agent.speed = GetDesiredSpeed();
                UpdateSuspicion(dt);

                switch (currentState)
                {
                    case UrbanGuardState.Patrol: UpdatePatrol(dt); break;
                    case UrbanGuardState.Investigate: UpdateInvestigate(dt); break;
                    case UrbanGuardState.Chase: UpdateChase(dt); break;
                }

                UpdateStuckDetection(dt);
            }

            UpdateVisuals(dt);
        }

        #endregion

        #region FSM

        private void ChangeState(UrbanGuardState newState, bool force = false)
        {
            if (newState == currentState && !force)
            {
                return;
            }

            UrbanGuardState previous = currentState;
            currentState = newState;
            stateTimer = 0f;
            stuckTimer = 0f;
            repathTimer = 0f;

            if (agent.isOnNavMesh)
            {
                agent.isStopped = false;
            }

            switch (newState)
            {
                case UrbanGuardState.Patrol: EnterPatrol(); break;
                case UrbanGuardState.Investigate: EnterInvestigate(); break;
                case UrbanGuardState.Chase: EnterChase(); break;
            }

            StateChanged?.Invoke(this, previous, newState);
        }

        // ---------- Patrullar ----------

        private void EnterPatrol()
        {
            ApplyMotionProfile(false);
            ApplyAreaCosts(false);
            waitTimer = 0f;

            if (HasWaypoints)
            {
                waypointIndex = FindNearestWaypointByPath();
                GoToCurrentWaypoint();
            }
        }

        private void UpdatePatrol(float dt)
        {
            if (!HasWaypoints || agent.isStopped || !HasArrived())
            {
                return;
            }

            waitTimer += dt;
            if (waitTimer < waypointWaitTime)
            {
                return;
            }

            waitTimer = 0f;
            AdvanceWaypoint();
            GoToCurrentWaypoint();
        }

        private void AdvanceWaypoint()
        {
            int count = waypoints.Length;
            if (count <= 1)
            {
                return;
            }

            if (pingPong)
            {
                int next = waypointIndex + patrolDirection;
                if (next < 0 || next >= count)
                {
                    patrolDirection = -patrolDirection;
                    next = waypointIndex + patrolDirection;
                }
                waypointIndex = next;
            }
            else
            {
                waypointIndex = (waypointIndex + 1) % count;
            }
        }

        private void GoToCurrentWaypoint()
        {
            // Si un waypoint no es alcanzable con las reglas actuales (p. ej. zona prohibida), pasa al siguiente.
            for (int attempt = 0; attempt < waypoints.Length; attempt++)
            {
                Transform wp = waypoints[waypointIndex];
                if (wp != null && IsReachable(wp.position))
                {
                    SetDestinationSafe(wp.position);
                    return;
                }
                AdvanceWaypoint();
            }
        }

        private bool IsReachable(Vector3 point)
        {
            if (!agent.isOnNavMesh || !NavMesh.SamplePosition(point, out NavMeshHit hit, 3f, agent.areaMask))
            {
                return false;
            }
            return agent.CalculatePath(hit.position, scratchPath) && scratchPath.status == NavMeshPathStatus.PathComplete;
        }

        private int FindNearestWaypointByPath()
        {
            int best = Mathf.Clamp(waypointIndex, 0, waypoints.Length - 1);
            if (!agent.isOnNavMesh)
            {
                return best;
            }

            float bestLength = float.MaxValue;
            for (int i = 0; i < waypoints.Length; i++)
            {
                if (waypoints[i] == null)
                {
                    continue;
                }

                // agent.CalculatePath respeta los costos de área PROPIOS de este agente.
                if (agent.CalculatePath(waypoints[i].position, scratchPath) &&
                    scratchPath.status == NavMeshPathStatus.PathComplete)
                {
                    float length = GetPathLength(scratchPath);
                    if (length < bestLength)
                    {
                        bestLength = length;
                        best = i;
                    }
                }
            }
            return best;
        }

        // ---------- Investigar ----------

        /// <summary>Ordena investigar un punto (no interrumpe una persecución).</summary>
        public void Investigate(Vector3 point)
        {
            if (currentState == UrbanGuardState.Chase || caught || frozen)
            {
                return;
            }
            investigatePoint = point;
            ChangeState(UrbanGuardState.Investigate, true);
        }

        private void EnterInvestigate()
        {
            ApplyMotionProfile(false);
            ApplyAreaCosts(false);
            reachedInvestigatePoint = false;
            scanTimer = 0f;
            SetDestinationSafe(investigatePoint);
        }

        private void UpdateInvestigate(float dt)
        {
            if (stateTimer >= investigateTimeout)
            {
                ChangeState(UrbanGuardState.Patrol);
                return;
            }

            if (agent.isStopped)
            {
                return; // Pausa de sospecha: ve algo y se queda mirando.
            }

            if (!reachedInvestigatePoint)
            {
                if (!HasArrived())
                {
                    return;
                }
                reachedInvestigatePoint = true;
                scanTimer = 0f;
            }

            // Mira alrededor (barrido sinusoidal) unos segundos y vuelve a patrullar.
            scanTimer += dt;
            transform.Rotate(0f, Mathf.Cos(scanTimer * 2.5f) * lookAroundSpeed * dt, 0f);

            if (scanTimer >= lookAroundTime)
            {
                ChangeState(UrbanGuardState.Patrol);
            }
        }

        // ---------- Perseguir ----------

        private void EnterChase()
        {
            ApplyMotionProfile(true);
            ApplyAreaCosts(true);
        }

        private void UpdateChase(float dt)
        {
            if (player == null)
            {
                ChangeState(UrbanGuardState.Patrol);
                return;
            }

            Vector3 flat = player.position - transform.position;
            flat.y = 0f;
            if (flat.sqrMagnitude <= catchDistance * catchDistance && Mathf.Abs(player.position.y - transform.position.y) < 2.5f)
            {
                CatchPlayer();
                return;
            }

            repathTimer -= dt;
            if (repathTimer <= 0f)
            {
                repathTimer = repathInterval;
                SetDestinationSafe(isPlayerVisible ? PredictPlayerPosition() : lastKnownPosition);
            }

            if (!isPlayerVisible && Time.time - lastSeenTime >= loseSightGraceTime)
            {
                // Lo perdió: va a donde Paco probablemente fue (última posición + velocidad proyectada).
                Vector3 projected = Vector3.ClampMagnitude(lastKnownVelocity * lostTargetPredictionTime, 6f);
                Vector3 target = lastKnownPosition + projected;
                investigatePoint = NavMesh.SamplePosition(target, out NavMeshHit hit, 3f, agent.areaMask)
                    ? hit.position
                    : lastKnownPosition;
                ChangeState(UrbanGuardState.Investigate);
            }
        }

        private Vector3 PredictPlayerPosition()
        {
            float distance = Vector3.Distance(transform.position, player.position);
            float lead = Mathf.Min(predictionTime, distance / Mathf.Max(0.1f, agent.speed));
            Vector3 predicted = player.position + playerVelocity * lead;

            return NavMesh.SamplePosition(predicted, out NavMeshHit hit, 1.5f, agent.areaMask)
                ? hit.position
                : player.position;
        }

        private void CatchPlayer()
        {
            if (caught)
            {
                return;
            }

            caught = true;
            if (agent.isOnNavMesh)
            {
                agent.isStopped = true;
                agent.ResetPath();
            }

            ClearLines();
            PlayerCaught?.Invoke(this);
        }

        /// <summary>Detiene al guardia (fin de partida).</summary>
        public void Freeze()
        {
            frozen = true;
            if (agent != null && agent.isOnNavMesh)
            {
                agent.isStopped = true;
                agent.ResetPath();
            }
            ClearLines();
        }

        #endregion

        #region Percepción y velocidad

        private void UpdatePerception(float dt)
        {
            if (player == null)
            {
                isPlayerVisible = false;
                return;
            }

            TrackPlayerSpeed(dt);
            isPlayerVisible = CanSeePlayer(out float distance);

            if (isPlayerVisible)
            {
                lastSeenTime = Time.time;
                lastKnownPosition = player.position;
                lastKnownVelocity = playerVelocity;

                seenTimer += dt;
                float needed = Mathf.Lerp(reactionTime * 0.5f, reactionTime * 1.5f, Mathf.Clamp01(distance / viewDistance));
                if (currentState != UrbanGuardState.Chase && seenTimer >= needed)
                {
                    ChangeState(UrbanGuardState.Chase);
                }
            }
            else
            {
                seenTimer = Mathf.Max(0f, seenTimer - dt * 2f);
            }
        }

        /// <summary>
        /// Cono de visión + raycast. Si hay un edificio (capa en 'Vision Blockers') entre el
        /// ojo y Paco, NO lo ve, por cerca que esté.
        /// </summary>
        private bool CanSeePlayer(out float distance)
        {
            Vector3 eye = EyePosition;
            Vector3 toTarget = player.position + Vector3.up * targetHeight - eye;
            distance = toTarget.magnitude;

            if (distance > viewDistance)
            {
                return false;
            }
            if (distance < 0.01f)
            {
                return true;
            }

            if (distance > closeSenseRadius)
            {
                Vector3 flat = new Vector3(toTarget.x, 0f, toTarget.z);
                if (flat.sqrMagnitude > 0.0001f && Vector3.Angle(transform.forward, flat) > viewAngle * 0.5f)
                {
                    return false;
                }
            }

            return !Physics.Raycast(eye, toTarget / distance, distance, visionBlockers, QueryTriggerInteraction.Ignore);
        }

        /// <summary>
        /// Estima la velocidad de Paco. Ignora teletransportes/reapariciones (velocidades instantáneas
        /// imposibles) y calcula un PROMEDIO móvil de la velocidad mientras camina, no un máximo.
        /// </summary>
        private void TrackPlayerSpeed(float dt)
        {
            if (dt <= 0f || dt > 0.25f)
            {
                previousPlayerPosition = player.position;
                return;
            }

            Vector3 velocity = (player.position - previousPlayerPosition) / dt;
            previousPlayerPosition = player.position;

            float instant = new Vector2(velocity.x, velocity.z).magnitude;
            if (instant > maxCalibratedSpeed * 1.5f)
            {
                return; // Salto de posición (spawn, teletransporte): no es una velocidad real.
            }

            playerVelocity = Vector3.Lerp(playerVelocity, velocity, 0.25f);

            float horizontal = new Vector2(playerVelocity.x, playerVelocity.z).magnitude;
            if (horizontal >= 0.5f && horizontal <= maxCalibratedSpeed)
            {
                movingTime += dt;
                float blend = 1f - Mathf.Exp(-dt / 1.5f);
                observedPlayerSpeed = observedPlayerSpeed <= 0f ? horizontal : Mathf.Lerp(observedPlayerSpeed, horizontal, blend);
            }
        }

        private float GetDesiredSpeed()
        {
            float reference = ReferencePlayerSpeed;
            switch (currentState)
            {
                case UrbanGuardState.Patrol:
                    return reference * patrolRatio;
                case UrbanGuardState.Investigate:
                    return reference * investigateRatio;
                default:
                    float t = Mathf.Clamp01(stateTimer / Mathf.Max(0.01f, chaseRampTime));
                    return reference * Mathf.Lerp(chaseStartRatio, chaseMaxRatio, t);
            }
        }

        /// <summary>Si ve algo sospechoso (aún sin perseguir): se detiene y gira hacia Paco.</summary>
        private void UpdateSuspicion(float dt)
        {
            bool suspicious = isPlayerVisible && seenTimer > 0f && currentState != UrbanGuardState.Chase;
            if (suspicious)
            {
                agent.isStopped = true;
                Vector3 look = player.position - transform.position;
                look.y = 0f;
                if (look.sqrMagnitude > 0.01f)
                {
                    transform.rotation = Quaternion.RotateTowards(
                        transform.rotation, Quaternion.LookRotation(look), 360f * dt);
                }
            }
            else if (agent.isStopped)
            {
                agent.isStopped = false;
            }
        }

        #endregion

        #region Navegación

        /// <summary>Si el agente no está sobre el NavMesh, lo coloca en el punto navegable más cercano.</summary>
        private bool EnsureOnNavMesh()
        {
            if (agent.isOnNavMesh)
            {
                return true;
            }

            if (NavMesh.SamplePosition(transform.position, out NavMeshHit hit, spawnSearchRadius, NavMesh.AllAreas))
            {
                agent.Warp(hit.position);
                return agent.isOnNavMesh;
            }
            return false;
        }

        private bool SetDestinationSafe(Vector3 target)
        {
            if (!agent.isOnNavMesh)
            {
                return false;
            }

            if (NavMesh.SamplePosition(target, out NavMeshHit hit, 3f, agent.areaMask))
            {
                return agent.SetDestination(hit.position);
            }
            return false;
        }

        private bool HasArrived()
        {
            if (agent.pathPending)
            {
                return false;
            }
            if (agent.remainingDistance > agent.stoppingDistance + 0.1f)
            {
                return false;
            }
            return !agent.hasPath || agent.velocity.sqrMagnitude < 0.04f;
        }

        private float GetPathLength(NavMeshPath path)
        {
            int count = path.GetCornersNonAlloc(cornerBuffer);
            float length = 0f;
            for (int i = 1; i < count; i++)
            {
                length += Vector3.Distance(cornerBuffer[i - 1], cornerBuffer[i]);
            }
            return length;
        }

        private void ApplyMotionProfile(bool chase)
        {
            agent.acceleration = chase ? chaseAcceleration : calmAcceleration;
            agent.angularSpeed = chase ? chaseAngularSpeed : calmAngularSpeed;
            agent.stoppingDistance = chase ? chaseStoppingDistance : patrolStoppingDistance;
            agent.autoBraking = !chase; // En persecución no frena en cada repath: movimiento fluido.
        }

        private void CacheAreaIndices()
        {
            if (areaCosts == null)
            {
                areaCosts = Array.Empty<AreaCostEntry>();
            }

            areaIndices = new int[areaCosts.Length];
            for (int i = 0; i < areaCosts.Length; i++)
            {
                areaIndices[i] = NavMesh.GetAreaFromName(areaCosts[i].areaName);
                if (areaIndices[i] < 0)
                {
                    Debug.LogWarning($"[{name}] El área '{areaCosts[i].areaName}' no existe " +
                                     "(Window > AI > Navigation > Areas). Su costo se ignora.", this);
                }
            }
        }

        /// <summary>
        /// Sobrescribe los costos SOLO para este agente. Va seguido de un SetDestination
        /// para que A* replanifique con los nuevos pesos.
        /// </summary>
        private void ApplyAreaCosts(bool chase)
        {
            // SetAreaCost exige un agente activo y colocado sobre el NavMesh.
            if (!agent.isOnNavMesh)
            {
                return;
            }

            int zoneMask = 0;
            for (int i = 0; i < areaCosts.Length && i < areaIndices.Length; i++)
            {
                if (areaIndices[i] < 0)
                {
                    continue;
                }

                float cost = chase ? areaCosts[i].chaseCost : areaCosts[i].calmCost;
                agent.SetAreaCost(areaIndices[i], Mathf.Max(1f, cost));
                zoneMask |= 1 << areaIndices[i];
            }

            // Opcional: en calma la zona queda prohibida; en persecución se vuelve a permitir.
            if (forbidZonesInCalm && !chase)
            {
                agent.areaMask &= ~zoneMask;
            }
            else
            {
                agent.areaMask |= zoneMask;
            }
        }

        private void UpdateStuckDetection(float dt)
        {
            bool wantsToMove = agent.hasPath && !agent.pathPending && !agent.isStopped &&
                               agent.remainingDistance > agent.stoppingDistance + 0.5f;

            if (wantsToMove && agent.velocity.sqrMagnitude < 0.01f)
            {
                stuckTimer += dt;
            }
            else
            {
                stuckTimer = 0f;
            }

            if (stuckTimer < stuckTimeout)
            {
                return;
            }

            stuckTimer = 0f;
            agent.ResetPath();

            if (currentState == UrbanGuardState.Patrol && HasWaypoints)
            {
                AdvanceWaypoint();
                GoToCurrentWaypoint();
            }
            else if (currentState == UrbanGuardState.Investigate)
            {
                SetDestinationSafe(investigatePoint);
            }
            else
            {
                repathTimer = 0f;
            }
        }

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
                    // El tag no existe en el proyecto: se intenta por nombre.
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

            if (player != null)
            {
                previousPlayerPosition = player.position;
                lastKnownPosition = player.position;
            }
            else
            {
                Debug.LogWarning($"[{name}] No se encontró a Paco (tag '{playerTag}' / nombre '{playerName}'). " +
                                 "Asigna 'Player' en el Inspector.", this);
            }
        }

        #endregion

        #region Visualización en runtime (Game view)

        private Color GetStateColor()
        {
            if (caught)
            {
                return Color.magenta;
            }

            switch (currentState)
            {
                case UrbanGuardState.Patrol: return patrolColor;
                case UrbanGuardState.Investigate: return investigateColor;
                default: return chaseColor;
            }
        }

        private LineRenderer CreateLine(string lineName)
        {
            var go = new GameObject(lineName);
            go.transform.SetParent(transform, false);

            LineRenderer line = go.AddComponent<LineRenderer>();
            line.useWorldSpace = true;
            line.widthMultiplier = lineWidth;
            line.numCornerVertices = 2;
            line.positionCount = 0;
            line.shadowCastingMode = ShadowCastingMode.Off;
            line.receiveShadows = false;
            line.sharedMaterial = GetLineMaterial();
            return line;
        }

        private static Material GetLineMaterial()
        {
            if (lineMaterial == null)
            {
                Shader shader = Shader.Find("Sprites/Default");
                if (shader == null) shader = Shader.Find("Universal Render Pipeline/Unlit");
                if (shader == null) shader = Shader.Find("Unlit/Color");
                lineMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            }
            return lineMaterial;
        }

        private void ClearLines()
        {
            if (pathLine != null) pathLine.positionCount = 0;
            if (coneLine != null) coneLine.positionCount = 0;
        }

        private void UpdateVisuals(float dt)
        {
            visualTimer -= dt;
            if (visualTimer > 0f)
            {
                return;
            }
            visualTimer = 0.05f;

            Color color = GetStateColor();
            UpdateIndicator(color);
            UpdatePathLine(color);
            UpdateConeLine(color);
        }

        private void UpdateIndicator(Color color)
        {
            if (stateIndicator == null)
            {
                return;
            }
            stateIndicator.GetPropertyBlock(propertyBlock);
            propertyBlock.SetColor(BaseColorId, color);
            propertyBlock.SetColor(ColorId, color);
            stateIndicator.SetPropertyBlock(propertyBlock);
        }

        private void UpdatePathLine(Color color)
        {
            if (pathLine == null)
            {
                return;
            }

            if (!agent.hasPath)
            {
                pathLine.positionCount = 0;
                return;
            }

            int count = agent.path.GetCornersNonAlloc(cornerBuffer); // agent.path asigna un objeto pequeño a 20 Hz: aceptable.
            pathLine.positionCount = count;
            for (int i = 0; i < count; i++)
            {
                pathLine.SetPosition(i, cornerBuffer[i] + Vector3.up * lineLift);
            }
            pathLine.startColor = color;
            pathLine.endColor = new Color(color.r, color.g, color.b, 0.3f);
        }

        /// <summary>Contorno del cono de visión recortado por los edificios (se ve la oclusión).</summary>
        private void UpdateConeLine(Color color)
        {
            if (coneLine == null)
            {
                return;
            }

            const int segments = 28;
            if (conePoints == null || conePoints.Length != segments + 3)
            {
                conePoints = new Vector3[segments + 3];
            }

            Vector3 eye = EyePosition;
            float groundY = transform.position.y + lineLift;
            Vector3 origin = new Vector3(eye.x, groundY, eye.z);
            float half = viewAngle * 0.5f;

            conePoints[0] = origin;
            for (int i = 0; i <= segments; i++)
            {
                float angle = -half + viewAngle * i / segments;
                Vector3 dir = Quaternion.AngleAxis(angle, Vector3.up) * transform.forward;
                float d = viewDistance;
                if (Physics.Raycast(eye, dir, out RaycastHit hit, viewDistance, visionBlockers, QueryTriggerInteraction.Ignore))
                {
                    d = hit.distance;
                }
                Vector3 p = eye + dir * d;
                conePoints[i + 1] = new Vector3(p.x, groundY, p.z);
            }
            conePoints[segments + 2] = origin;

            coneLine.positionCount = conePoints.Length;
            coneLine.SetPositions(conePoints);
            coneLine.startColor = color;
            coneLine.endColor = color;
        }

        #endregion

        #region Gizmos (Scene view y Game view con Gizmos activados)

        private void OnDrawGizmos()
        {
            if (!drawGizmos)
            {
                return;
            }

            Color color = Application.isPlaying ? GetStateColor() : patrolColor;

            DrawWaypointGizmos();
            DrawVisionGizmos(color);

            if (Application.isPlaying && agent != null && agent.isOnNavMesh)
            {
                DrawNavigationGizmos();
            }

#if UNITY_EDITOR
            if (labelStyle == null)
            {
                labelStyle = new GUIStyle(EditorStyles.boldLabel) { fontSize = 12, alignment = TextAnchor.MiddleCenter };
            }
            labelStyle.normal.textColor = color;

            string label = Application.isPlaying
                ? $"{currentState}  ·  v={(agent != null ? agent.speed : 0f):0.0} m/s  (Paco≈{ReferencePlayerSpeed:0.0})"
                : name;
            Handles.Label(transform.position + Vector3.up * (eyeHeight + 1f), label, labelStyle);
#endif
        }

        private void DrawWaypointGizmos()
        {
            if (!HasWaypoints)
            {
                return;
            }

            Gizmos.color = new Color(0.25f, 0.8f, 1f, 0.9f);
            for (int i = 0; i < waypoints.Length; i++)
            {
                Transform wp = waypoints[i];
                if (wp == null)
                {
                    continue;
                }

                Gizmos.DrawWireSphere(wp.position, 0.4f);

                bool last = i == waypoints.Length - 1;
                if (last && pingPong)
                {
                    continue;
                }

                Transform next = waypoints[last ? 0 : i + 1];
                if (next != null)
                {
                    Gizmos.DrawLine(wp.position, next.position);
                }
            }
        }

        private void DrawVisionGizmos(Color color)
        {
            Vector3 eye = EyePosition;
            float half = viewAngle * 0.5f;
            Vector3 left = Quaternion.AngleAxis(-half, Vector3.up) * transform.forward;
            Vector3 right = Quaternion.AngleAxis(half, Vector3.up) * transform.forward;

#if UNITY_EDITOR
            Handles.color = new Color(color.r, color.g, color.b, 0.12f);
            Handles.DrawSolidArc(eye, Vector3.up, left, viewAngle, viewDistance);
            Handles.color = new Color(color.r, color.g, color.b, 0.7f);
            Handles.DrawWireArc(eye, Vector3.up, left, viewAngle, viewDistance);
            Handles.color = new Color(color.r, color.g, color.b, 0.35f);
            Handles.DrawWireDisc(transform.position + Vector3.up * 0.05f, Vector3.up, closeSenseRadius);
#endif
            Gizmos.color = color;
            Gizmos.DrawLine(eye, eye + left * viewDistance);
            Gizmos.DrawLine(eye, eye + right * viewDistance);

            if (Application.isPlaying && player != null)
            {
                Gizmos.color = isPlayerVisible ? Color.red : new Color(1f, 1f, 1f, 0.15f);
                Gizmos.DrawLine(eye, player.position + Vector3.up * targetHeight);
            }
        }

        private void DrawNavigationGizmos()
        {
            if (agent.hasPath)
            {
                NavMeshPath path = agent.path;
                int count = path.GetCornersNonAlloc(cornerBuffer);

                switch (path.status)
                {
                    case NavMeshPathStatus.PathComplete: Gizmos.color = Color.green; break;
                    case NavMeshPathStatus.PathPartial: Gizmos.color = Color.yellow; break;
                    default: Gizmos.color = Color.red; break;
                }

                for (int i = 0; i < count; i++)
                {
                    Gizmos.DrawSphere(cornerBuffer[i] + Vector3.up * 0.1f, 0.15f);
                    if (i > 0)
                    {
                        Gizmos.DrawLine(cornerBuffer[i - 1] + Vector3.up * 0.1f, cornerBuffer[i] + Vector3.up * 0.1f);
                    }
                }

                Gizmos.DrawWireCube(agent.destination + Vector3.up * 0.3f, Vector3.one * 0.6f);

                // Siguiente esquina del algoritmo del embudo (Funnel).
                Gizmos.color = Color.cyan;
                Gizmos.DrawLine(transform.position + Vector3.up * 0.2f, agent.steeringTarget + Vector3.up * 0.2f);
                Gizmos.DrawWireSphere(agent.steeringTarget + Vector3.up * 0.2f, 0.25f);
            }

            if (currentState == UrbanGuardState.Investigate)
            {
                Gizmos.color = investigateColor;
                Gizmos.DrawWireSphere(investigatePoint, 0.5f);
            }

            if (Time.time - lastSeenTime < 6f)
            {
                Gizmos.color = chaseColor;
                Gizmos.DrawWireCube(lastKnownPosition + Vector3.up * 0.5f, Vector3.one * 0.6f);
            }
        }

        #endregion
    }
}
