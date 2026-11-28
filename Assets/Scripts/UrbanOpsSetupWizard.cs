using System.Collections.Generic;
using System.IO;
using Unity.AI.Navigation;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.SceneManagement;

namespace UrbanOps.EditorTools
{
    /// <summary>
    /// Asistente de montaje para "Operación Callejón" sobre una escena EXISTENTE.
    /// Menú: Urban Ops > ...  (ejecútalos en orden 1 → 7).
    /// Nunca modifica tus scripts (PlayerMovement, CollectibleJuice, etc.).
    /// </summary>
    public static class UrbanOpsSetupWizard
    {
        private const string BuildingsLayer = "Buildings";
        private const string RoughAreaName = "Obra";

        private static readonly string[] DefaultBuildingNames =
        {
            "Building 14", "Building 14 (1)", "Building 12", "Building 12 (1)", "Building 5", "Building 2"
        };

        private static readonly string[] DefaultExcludeNames = { "Paco", "Item_01", "Item_02", "Item_03" };

        #region 1) Edificios

        [MenuItem("Urban Ops/1) Marcar edificios (selección o por nombre)", false, 1)]
        public static void MarkBuildings()
        {
            int layer = EnsureLayer(BuildingsLayer);
            if (layer < 0)
            {
                EditorUtility.DisplayDialog("Urban Ops", "No hay capas libres para crear 'Buildings'. Libera una en Project Settings > Tags and Layers.", "OK");
                return;
            }

            var targets = new List<GameObject>();
            foreach (GameObject candidate in GetSelectionOrNames(DefaultBuildingNames))
            {
                if (ContainsTerrain(candidate))
                {
                    Debug.LogWarning("[Urban Ops] '" + candidate.name + "' es (o contiene) el Terrain: se omite, no es un edificio.");
                    continue;
                }
                targets.Add(candidate);
            }

            if (targets.Count == 0)
            {
                EditorUtility.DisplayDialog("Urban Ops",
                    "No encontré edificios. Selecciona SOLO los edificios (no el Terrain) y vuelve a ejecutar este comando.", "OK");
                return;
            }

            foreach (GameObject building in targets)
            {
                ApplyBuildingSetup(building, layer);
            }

            MarkSceneDirty();
            Debug.Log("[Urban Ops] " + targets.Count + " edificio(s): capa '" + BuildingsLayer + "', collider y NavMeshModifier (Not Walkable).");
        }

        private static bool ContainsTerrain(GameObject go)
        {
            return go.GetComponentInChildren<Terrain>(true) != null;
        }

        /// <summary>Capa Buildings + collider + NavMeshModifier (Not Walkable) para un edificio.</summary>
        private static void ApplyBuildingSetup(GameObject building, int layer)
        {
            // Capa 'Buildings' en el objeto y todos sus hijos (bloquea el Raycast de visión).
            foreach (Transform t in building.GetComponentsInChildren<Transform>(true))
            {
                t.gameObject.layer = layer;
            }

            // Necesitan Collider para bloquear el Raycast.
            if (building.GetComponentInChildren<Collider>(true) == null)
            {
                foreach (MeshFilter mf in building.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (mf.sharedMesh != null && mf.GetComponent<Collider>() == null)
                    {
                        mf.gameObject.AddComponent<MeshCollider>();
                    }
                }
            }

            // No caminable: el NavMesh no debe cubrir ni los techos ni las paredes.
            NavMeshModifier modifier = building.GetComponent<NavMeshModifier>();
            if (modifier == null)
            {
                modifier = building.AddComponent<NavMeshModifier>();
            }
            modifier.ignoreFromBuild = false;
            modifier.overrideArea = true;
            modifier.area = 1; // Not Walkable
            modifier.applyToChildren = true;

            EditorUtility.SetDirty(building);
        }

        #endregion

        #region 2) Excluir del bake

        [MenuItem("Urban Ops/2) Excluir del bake (selección o Paco + ítems)", false, 2)]
        public static void ExcludeFromBake()
        {
            List<GameObject> targets = GetSelectionOrNames(DefaultExcludeNames);
            foreach (GameObject go in targets)
            {
                SetIgnoreFromBuild(go);
            }

            MarkSceneDirty();
            Debug.Log("[Urban Ops] Excluidos del bake: " + targets.Count + " objeto(s). " +
                      "(Paco, ítems, guardias y barricadas NO deben hornearse.)");
        }

        private static void SetIgnoreFromBuild(GameObject go)
        {
            NavMeshModifier modifier = go.GetComponent<NavMeshModifier>();
            if (modifier == null)
            {
                modifier = go.AddComponent<NavMeshModifier>();
            }
            modifier.ignoreFromBuild = true;
            modifier.applyToChildren = true;
            EditorUtility.SetDirty(go);
        }

        #endregion

        #region 3) Zona de obra

        [MenuItem("Urban Ops/3) Crear zona de obra (área con mayor costo)", false, 3)]
        public static void CreateRoughZone()
        {
            int area = EnsureArea(RoughAreaName, 3f);

            Vector3 position = GetSceneViewPoint();
            var zone = new GameObject("Zona_Obra");
            zone.transform.position = position;

            var volume = zone.AddComponent<NavMeshModifierVolume>();
            volume.size = new Vector3(12f, 6f, 12f);
            volume.center = Vector3.zero;
            volume.area = area;

            Selection.activeGameObject = zone;
            MarkSceneDirty();
            Debug.Log("[Urban Ops] 'Zona_Obra' creada (área '" + RoughAreaName + "', índice " + area + "). " +
                      "Muévela/escálala sobre una avenida y vuelve a hacer el Bake (paso 4).");
        }

        #endregion

        #region 4) NavMeshSurface + Bake

        [MenuItem("Urban Ops/4) NavMeshSurface en el Terrain + Bake", false, 4)]
        public static void BakeNavMesh()
        {
            HealBakeSetup();

            Terrain terrain = Object.FindFirstObjectByType<Terrain>();
            GameObject host = terrain != null ? terrain.gameObject : null;
            if (host == null)
            {
                host = GameObject.Find("NavMesh Surface");
                if (host == null)
                {
                    host = new GameObject("NavMesh Surface");
                }
                Debug.LogWarning("[Urban Ops] No hay Terrain en la escena: se usa un objeto vacío 'NavMesh Surface'.");
            }

            NavMeshSurface surface = host.GetComponent<NavMeshSurface>();
            if (surface == null)
            {
                surface = host.AddComponent<NavMeshSurface>();
            }

            surface.collectObjects = CollectObjects.All;
            surface.layerMask = ~0;

            string oldAssetPath = surface.navMeshData != null ? AssetDatabase.GetAssetPath(surface.navMeshData) : string.Empty;

            // Se prueban los dos modos de geometría y se conserva el que cubre mejor el suelo.
            NavMeshCollectGeometry[] modes = { NavMeshCollectGeometry.RenderMeshes, NavMeshCollectGeometry.PhysicsColliders };
            NavMeshCollectGeometry bestMode = modes[0];
            float bestCoverage = -1f;

            foreach (NavMeshCollectGeometry mode in modes)
            {
                surface.useGeometry = mode;
                Physics.SyncTransforms();
                surface.BuildNavMesh();

                float coverage = MeasureGroundCoverage(terrain, out int tested);
                Debug.Log("[Urban Ops] Bake con '" + mode + "': suelo cubierto en " + Mathf.RoundToInt(coverage * 100f) +
                          " % de " + tested + " puntos de muestra.");

                if (coverage > bestCoverage)
                {
                    bestCoverage = coverage;
                    bestMode = mode;
                }
                if (coverage >= GroundCoverageThreshold)
                {
                    break;
                }
            }

            if (surface.useGeometry != bestMode)
            {
                surface.useGeometry = bestMode;
                Physics.SyncTransforms();
                surface.BuildNavMesh();
            }

            if (surface.navMeshData == null)
            {
                Debug.LogError("[Urban Ops] El bake no produjo datos. Ejecuta '8) Diagnóstico' y revisa la consola.");
                return;
            }

            string assetPath = !string.IsNullOrEmpty(oldAssetPath) ? oldAssetPath : GetNavMeshAssetPath();
            if (AssetDatabase.LoadAssetAtPath<Object>(assetPath) != null)
            {
                AssetDatabase.DeleteAsset(assetPath);
            }
            AssetDatabase.CreateAsset(surface.navMeshData, assetPath);

            EditorUtility.SetDirty(surface);
            MarkSceneDirty();
            AssetDatabase.SaveAssets();

            if (bestCoverage < GroundCoverageThreshold)
            {
                Debug.LogError("[Urban Ops] El suelo SIGUE sin hornearse (" + Mathf.RoundToInt(bestCoverage * 100f) + " %). " +
                               "Ejecuta '8) Diagnóstico' y copia aquí lo que salga en la consola.");
            }
            else
            {
                Debug.Log("[Urban Ops] NavMesh listo (" + bestMode + ", suelo " + Mathf.RoundToInt(bestCoverage * 100f) +
                          " %) y guardado en " + assetPath + ". Guarda la escena (Ctrl+S).");
            }
        }

        private const float GroundCoverageThreshold = 0.35f;

        /// <summary>
        /// Repara los fallos típicos antes de hornear: el Terrain (o algún padre suyo) marcado como
        /// 'Ignore From Build', y edificios sin 'Not Walkable' (techos caminables) o excluidos por error.
        /// </summary>
        private static void HealBakeSetup()
        {
            int layer = EnsureLayer(BuildingsLayer);
            Terrain terrain = Object.FindFirstObjectByType<Terrain>();

            if (terrain != null)
            {
                // 1) El Terrain y sus padres nunca deben excluirse ni sobrescribir el área.
                foreach (NavMeshModifier modifier in terrain.GetComponentsInParent<NavMeshModifier>(true))
                {
                    bool changed = false;
                    if (modifier.ignoreFromBuild) { modifier.ignoreFromBuild = false; changed = true; }
                    if (modifier.overrideArea) { modifier.overrideArea = false; changed = true; }
                    if (changed)
                    {
                        EditorUtility.SetDirty(modifier);
                        Debug.LogWarning("[Urban Ops] '" + modifier.gameObject.name + "' contenía al Terrain con 'Ignore From Build' u 'Override Area': corregido.");
                    }
                }

                // 2) Capa 'Buildings' asignada por error al Terrain o a un padre suyo: se restaura a Default.
                if (layer >= 0)
                {
                    for (Transform t = terrain.transform; t != null; t = t.parent)
                    {
                        if (t.gameObject.layer != layer)
                        {
                            continue;
                        }

                        foreach (Transform child in t.GetComponentsInChildren<Transform>(true))
                        {
                            if (child.gameObject.layer == layer)
                            {
                                child.gameObject.layer = 0;
                            }
                        }
                        Debug.LogWarning("[Urban Ops] '" + t.name + "' (que contiene al Terrain) estaba en la capa '" + BuildingsLayer +
                                         "': restaurada a Default. Los edificios se vuelven a marcar uno por uno.");
                    }
                }
            }

            // 3) Edificios por nombre (idempotente).
            if (layer >= 0)
            {
                foreach (GameObject building in GetNamedObjects(DefaultBuildingNames))
                {
                    if (!ContainsTerrain(building))
                    {
                        ApplyBuildingSetup(building, layer);
                    }
                }
            }

            if (GetBuildingRoots().Count == 0)
            {
                Debug.LogWarning("[Urban Ops] No hay edificios marcados. Selecciona SOLO los edificios y ejecuta '1) Marcar edificios'.");
            }

            // 4) Paco e ítems fuera del bake.
            foreach (GameObject go in GetNamedObjects(DefaultExcludeNames))
            {
                SetIgnoreFromBuild(go);
            }
        }

        /// <summary>Objetos raíz de la capa 'Buildings' (los edificios marcados con el paso 1).</summary>
        private static List<GameObject> GetBuildingRoots()
        {
            var roots = new List<GameObject>();
            int layer = LayerMask.NameToLayer(BuildingsLayer);
            if (layer < 0)
            {
                return roots;
            }

            foreach (Transform t in Object.FindObjectsByType<Transform>(FindObjectsSortMode.None))
            {
                if (t.gameObject.layer == layer && (t.parent == null || t.parent.gameObject.layer != layer) &&
                    !ContainsTerrain(t.gameObject))
                {
                    roots.Add(t.gameObject);
                }
            }
            return roots;
        }

        /// <summary>
        /// Porcentaje de puntos de suelo (en la zona de los edificios) que tienen NavMesh a la altura del Terrain.
        /// Si es ~0 %, el suelo no se horneó (solo se hornearon techos u otros objetos).
        /// </summary>
        private static float MeasureGroundCoverage(Terrain terrain, out int tested)
        {
            tested = 0;
            if (terrain == null)
            {
                return 1f;
            }

            Bounds area = GetPlayAreaBounds(terrain);
            Vector3 terrainOrigin = terrain.transform.position;
            int buildingsMask = LayerMask.GetMask(BuildingsLayer);
            const int steps = 10;
            int covered = 0;

            for (int ix = 0; ix < steps; ix++)
            {
                for (int iz = 0; iz < steps; iz++)
                {
                    float x = Mathf.Lerp(area.min.x, area.max.x, (ix + 0.5f) / steps);
                    float z = Mathf.Lerp(area.min.z, area.max.z, (iz + 0.5f) / steps);
                    float y = terrain.SampleHeight(new Vector3(x, 0f, z)) + terrainOrigin.y;
                    var ground = new Vector3(x, y, z);

                    // Los puntos dentro de un edificio no cuentan.
                    if (buildingsMask != 0 && Physics.CheckSphere(ground + Vector3.up * 1.5f, 0.4f, buildingsMask))
                    {
                        continue;
                    }

                    tested++;
                    if (NavMesh.SamplePosition(ground, out NavMeshHit hit, 0.8f, NavMesh.AllAreas) &&
                        Mathf.Abs(hit.position.y - y) < 0.8f)
                    {
                        covered++;
                    }
                }
            }

            return tested > 0 ? (float)covered / tested : 0f;
        }

        private static Bounds GetPlayAreaBounds(Terrain terrain)
        {
            Vector3 origin = terrain.transform.position;
            Vector3 size = terrain.terrainData.size;
            var terrainBounds = new Bounds(origin + size * 0.5f, size);

            bool any = false;
            var bounds = new Bounds();
            foreach (GameObject root in GetBuildingRoots())
            {
                foreach (Renderer r in root.GetComponentsInChildren<Renderer>(true))
                {
                    if (!any)
                    {
                        bounds = r.bounds;
                        any = true;
                    }
                    else
                    {
                        bounds.Encapsulate(r.bounds);
                    }
                }
            }

            if (!any)
            {
                return terrainBounds;
            }

            bounds.Expand(new Vector3(30f, 0f, 30f)); // 15 m por lado.
            Vector3 min = Vector3.Max(bounds.min, terrainBounds.min);
            Vector3 max = Vector3.Min(bounds.max, terrainBounds.max);
            var clipped = new Bounds();
            clipped.SetMinMax(min, max);
            return clipped;
        }

        private static string GetNavMeshAssetPath()
        {
            Scene scene = SceneManager.GetActiveScene();
            string folder = string.IsNullOrEmpty(scene.path) ? "Assets" : Path.GetDirectoryName(scene.path).Replace('\\', '/');
            string sceneName = string.IsNullOrEmpty(scene.name) ? "Escena" : scene.name;
            return folder + "/" + sceneName + "_UrbanNavMesh.asset";
        }

        #endregion

        #region 8) Diagnóstico

        [MenuItem("Urban Ops/8) Diagnóstico del NavMesh", false, 8)]
        public static void Diagnose()
        {
            var report = new System.Text.StringBuilder();
            report.AppendLine("[Urban Ops] ===== DIAGNÓSTICO =====");

            Terrain terrain = Object.FindFirstObjectByType<Terrain>();
            report.AppendLine("Terrain: " + (terrain != null ? terrain.name : "NO HAY"));
            if (terrain != null)
            {
                report.AppendLine("  Capa del Terrain: " + LayerMask.LayerToName(terrain.gameObject.layer) +
                                  (terrain.gameObject.layer == LayerMask.NameToLayer(BuildingsLayer) ? "  <-- ERROR: el Terrain NO debe estar en 'Buildings'" : string.Empty));
                report.AppendLine("  TerrainCollider: " + (terrain.GetComponent<TerrainCollider>() != null ? "sí" : "NO (añádelo si usas Physics Colliders)"));
                foreach (NavMeshModifier m in terrain.GetComponentsInParent<NavMeshModifier>(true))
                {
                    bool bad = m.ignoreFromBuild || m.overrideArea;
                    report.AppendLine("  NavMeshModifier en '" + m.gameObject.name + "': ignoreFromBuild=" + m.ignoreFromBuild +
                                      ", overrideArea=" + m.overrideArea + (bad ? "  <-- ESTO ANULA EL SUELO" : string.Empty));
                }
            }

            NavMeshSurface[] surfaces = Object.FindObjectsByType<NavMeshSurface>(FindObjectsSortMode.None);
            report.AppendLine("NavMeshSurface: " + surfaces.Length);
            foreach (NavMeshSurface sf in surfaces)
            {
                report.AppendLine("  '" + sf.gameObject.name + "': geometría=" + sf.useGeometry + ", objetos=" + sf.collectObjects +
                                  ", datos=" + (sf.navMeshData != null ? "sí" : "NO (sin bake)"));
            }

            List<GameObject> buildings = GetBuildingRoots();
            int notWalkable = 0;
            int ignored = 0;
            foreach (GameObject b in buildings)
            {
                NavMeshModifier m = b.GetComponent<NavMeshModifier>();
                if (m != null && m.overrideArea && m.area == 1) notWalkable++;
                if (m != null && m.ignoreFromBuild) ignored++;
            }
            var buildingNames = new List<string>();
            foreach (GameObject b in buildings) { buildingNames.Add(b.name); }
            report.AppendLine("Edificios en capa '" + BuildingsLayer + "': " + buildings.Count + " [" + string.Join(", ", buildingNames) + "]" +
                              " (Not Walkable: " + notWalkable + ", excluidos del bake: " + ignored + "; se esperan 6)");

            NavMeshTriangulation tri = NavMesh.CalculateTriangulation();
            report.AppendLine("NavMesh activo: " + tri.vertices.Length + " vértices, " + (tri.indices.Length / 3) + " triángulos");

            float coverage = MeasureGroundCoverage(terrain, out int tested);
            report.AppendLine("Cobertura de suelo: " + Mathf.RoundToInt(coverage * 100f) + " % (" + tested + " puntos)");

            UrbanGuardAI[] guards = Object.FindObjectsByType<UrbanGuardAI>(FindObjectsSortMode.None);
            foreach (UrbanGuardAI g in guards)
            {
                bool near = NavMesh.SamplePosition(g.transform.position, out NavMeshHit hit, 1.5f, NavMesh.AllAreas);
                report.AppendLine("Guardia '" + g.name + "': " + (near ? "sobre NavMesh" : "FUERA del NavMesh (se recolocará al jugar si hay NavMesh cerca)"));
            }

            report.AppendLine(coverage < GroundCoverageThreshold
                ? "RESULTADO: el suelo NO está horneado. Ejecuta '4) NavMeshSurface + Bake' (repara y prueba ambos modos)."
                : "RESULTADO: el suelo está horneado.");
            Debug.Log(report.ToString());
        }

        #endregion

        #region 5) Guardia

        [MenuItem("Urban Ops/5) Crear guardia con 4 waypoints", false, 5)]
        public static void CreateGuard()
        {
            Vector3 center = SampleOnNavMesh(GetSceneViewPoint());

            string guardName = "Guardia_01";
            int guardNumber = 1;
            while (GameObject.Find(guardName) != null)
            {
                guardNumber++;
                guardName = "Guardia_" + guardNumber.ToString("00");
            }

            var guard = new GameObject(guardName);
            guard.transform.position = center;

            var agent = guard.AddComponent<NavMeshAgent>();
            agent.radius = 0.4f;
            agent.height = 1.8f;

            GameObject body = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            body.name = "Body";
            body.transform.SetParent(guard.transform, false);
            body.transform.localPosition = new Vector3(0f, 0.9f, 0f);
            body.transform.localScale = new Vector3(0.8f, 0.9f, 0.8f);
            Object.DestroyImmediate(body.GetComponent<Collider>());

            GameObject visor = GameObject.CreatePrimitive(PrimitiveType.Cube);
            visor.name = "Visor";
            visor.transform.SetParent(guard.transform, false);
            visor.transform.localPosition = new Vector3(0f, 1.5f, 0.35f);
            visor.transform.localScale = new Vector3(0.5f, 0.15f, 0.25f);
            Object.DestroyImmediate(visor.GetComponent<Collider>());

            GameObject indicator = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            indicator.name = "StateIndicator";
            indicator.transform.SetParent(guard.transform, false);
            indicator.transform.localPosition = new Vector3(0f, 2.2f, 0f);
            indicator.transform.localScale = Vector3.one * 0.3f;
            Object.DestroyImmediate(indicator.GetComponent<Collider>());

            SetIgnoreFromBuild(guard);

            // 4 waypoints en cuadrado alrededor del guardia. ¡Muévelos a tus avenidas!
            var group = new GameObject("Waypoints_" + guardName).transform;
            Vector3[] offsets = { new Vector3(10f, 0f, 0f), new Vector3(10f, 0f, 10f), new Vector3(-10f, 0f, 10f), new Vector3(-10f, 0f, 0f) };
            var waypoints = new Transform[offsets.Length];
            for (int i = 0; i < offsets.Length; i++)
            {
                var wp = new GameObject("WP_" + (i + 1)).transform;
                wp.SetParent(group, false);
                wp.position = SampleOnNavMesh(center + offsets[i]);
                waypoints[i] = wp;
            }

            var ai = guard.AddComponent<UrbanGuardAI>();
            var so = new SerializedObject(ai);
            so.FindProperty("stateIndicator").objectReferenceValue = indicator.GetComponent<Renderer>();
            SerializedProperty array = so.FindProperty("waypoints");
            array.arraySize = waypoints.Length;
            for (int i = 0; i < waypoints.Length; i++)
            {
                array.GetArrayElementAtIndex(i).objectReferenceValue = waypoints[i];
            }
            so.ApplyModifiedPropertiesWithoutUndo();

            Selection.activeGameObject = guard;
            MarkSceneDirty();
            Debug.Log("[Urban Ops] '" + guardName + "' creado. Mueve sus waypoints (WP_1..4) por las avenidas entre edificios.");
        }

        #endregion

        #region 6) Barricada

        [MenuItem("Urban Ops/6) Crear barricada móvil (carving)", false, 6)]
        public static void CreateRoadblock()
        {
            Vector3 position = SampleOnNavMesh(GetSceneViewPoint());

            GameObject block = GameObject.CreatePrimitive(PrimitiveType.Cube);
            block.name = "Barricada_Movil";
            block.transform.position = position + Vector3.up * 0.8f;
            block.transform.localScale = new Vector3(5f, 1.6f, 1.2f);

            SetIgnoreFromBuild(block); // No debe hornearse: su hueco lo crea el carving en tiempo real.
            block.AddComponent<DynamicRoadblock>(); // Añade NavMeshObstacle (RequireComponent).

            Selection.activeGameObject = block;
            MarkSceneDirty();
            Debug.Log("[Urban Ops] 'Barricada_Movil' creada. Colócala cruzando un paso entre edificios y ajusta su 'Open Offset' " +
                      "(debe ser mayor que el ancho del paso).");
        }

        #endregion

        #region 7) GameLoopManager

        [MenuItem("Urban Ops/7) Crear GameLoopManager", false, 7)]
        public static void CreateGameLoop()
        {
            if (Object.FindFirstObjectByType<GameLoopManager>() != null)
            {
                Debug.Log("[Urban Ops] Ya existe un GameLoopManager en la escena.");
                return;
            }

            var go = new GameObject("GameLoopManager");
            go.AddComponent<GameLoopManager>();
            Selection.activeGameObject = go;
            MarkSceneDirty();
            Debug.Log("[Urban Ops] GameLoopManager creado (busca a 'Paco' e 'Item_01..03' automáticamente).");
        }

        #endregion

        #region 9) Balance

        [MenuItem("Urban Ops/9) Aplicar balance recomendado a los guardias", false, 9)]
        public static void ApplyBalanceToGuards()
        {
            UrbanGuardAI[] guards = Object.FindObjectsByType<UrbanGuardAI>(FindObjectsSortMode.None);
            foreach (UrbanGuardAI guard in guards)
            {
                Undo.RecordObject(guard, "Balance recomendado");
                guard.ApplyRecommendedBalance();
            }

            MarkSceneDirty();
            Debug.Log("[Urban Ops] Balance recomendado aplicado a " + guards.Length + " guardia(s): " +
                      "patrulla 0,55 · investigar 0,75 · persecución 0,80→0,95 (5 s) · obra 30 / 3. " +
                      "No se tocaron referencias ni waypoints.");
        }

        #endregion

        #region Utilidades

        private static List<GameObject> GetSelectionOrNames(string[] fallbackNames)
        {
            var result = new List<GameObject>();
            foreach (GameObject go in Selection.gameObjects)
            {
                if (go.scene.IsValid())
                {
                    result.Add(go);
                }
            }
            return result.Count > 0 ? result : GetNamedObjects(fallbackNames);
        }

        private static List<GameObject> GetNamedObjects(string[] names)
        {
            var result = new List<GameObject>();
            foreach (string objectName in names)
            {
                GameObject go = GameObject.Find(objectName);
                if (go != null)
                {
                    result.Add(go);
                }
            }
            return result;
        }

        private static Vector3 GetSceneViewPoint()
        {
            SceneView view = SceneView.lastActiveSceneView;
            return view != null ? view.pivot : Vector3.zero;
        }

        private static Vector3 SampleOnNavMesh(Vector3 point)
        {
            return NavMesh.SamplePosition(point, out NavMeshHit hit, 40f, NavMesh.AllAreas) ? hit.position : point;
        }

        private static void MarkSceneDirty()
        {
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
        }

        private static int EnsureLayer(string layerName)
        {
            int existing = LayerMask.NameToLayer(layerName);
            if (existing >= 0)
            {
                return existing;
            }

            Object[] assets = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/TagManager.asset");
            if (assets == null || assets.Length == 0)
            {
                return -1;
            }

            var tagManager = new SerializedObject(assets[0]);
            SerializedProperty layers = tagManager.FindProperty("layers");
            for (int i = 8; i < layers.arraySize; i++)
            {
                SerializedProperty slot = layers.GetArrayElementAtIndex(i);
                if (string.IsNullOrEmpty(slot.stringValue))
                {
                    slot.stringValue = layerName;
                    tagManager.ApplyModifiedPropertiesWithoutUndo();
                    AssetDatabase.SaveAssets();
                    return i;
                }
            }
            return -1;
        }

        /// <summary>Registra (o reutiliza) un área en ProjectSettings/NavMeshAreas.asset.</summary>
        private static int EnsureArea(string areaName, float cost)
        {
            Object[] assets = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/NavMeshAreas.asset");
            if (assets == null || assets.Length == 0)
            {
                Debug.LogWarning("[Urban Ops] No se pudo editar NavMeshAreas. Crea el área '" + areaName +
                                 "' en Window > AI > Navigation > Areas y asígnala al volumen.");
                return 3;
            }

            var so = new SerializedObject(assets[0]);
            SerializedProperty areas = so.FindProperty("areas");
            if (areas == null || !areas.isArray)
            {
                Debug.LogWarning("[Urban Ops] Formato inesperado de NavMeshAreas. Crea el área '" + areaName + "' manualmente.");
                return 3;
            }

            int free = -1;
            for (int i = 0; i < areas.arraySize; i++)
            {
                SerializedProperty nameProp = areas.GetArrayElementAtIndex(i).FindPropertyRelative("name");
                if (nameProp == null)
                {
                    continue;
                }
                if (nameProp.stringValue == areaName)
                {
                    return i;
                }
                if (i >= 3 && free < 0 && string.IsNullOrEmpty(nameProp.stringValue))
                {
                    free = i;
                }
            }

            if (free < 0)
            {
                Debug.LogWarning("[Urban Ops] No hay espacio libre para el área '" + areaName + "'.");
                return 3;
            }

            SerializedProperty element = areas.GetArrayElementAtIndex(free);
            element.FindPropertyRelative("name").stringValue = areaName;
            element.FindPropertyRelative("cost").floatValue = cost;
            so.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(assets[0]);
            AssetDatabase.SaveAssets();
            return free;
        }

        #endregion
    }
}
