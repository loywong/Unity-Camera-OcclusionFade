using System;
using System.Collections.Generic;
using UnityEngine;

namespace LowoUN.Camera {
    // Runs after the default LateUpdate (for example CinemachineBrain) so the ray uses the final camera pose of this frame.
    [DefaultExecutionOrder (1000)]
    public class CameraOcclusionMgr : MonoBehaviour {
        [SerializeField, Tooltip ("Draws occlusion debug rays while playing in the Editor.")]
        bool isOpenTest;

        [SerializeField]
        Transform character;

        [SerializeField]
        float maxDistance = 100f;

        [SerializeField, Tooltip ("Ray origin offset above the character pivot.")]
        float characterHeightOffset = 0.8f;

        [SerializeField, Min (0f), Tooltip ("Skip raycasts until the character or camera moves more than this distance.")]
        float detectMoveThreshold = 0.05f;

        [SerializeField, Min (0f), Tooltip ("Skip raycasts until the camera rotates more than this angle in degrees.")]
        float detectRotateThreshold = 0.5f;

        [SerializeField, Min (0f), Tooltip ("Also re-detect at this interval (unscaled seconds) while the character and camera are still, so moving occluders are picked up. 0 disables periodic re-detection.")]
        float detectInterval = 0.1f;

        [SerializeField]
        LayerMask groundLayer;
        [SerializeField]
        LayerMask wallLayer;
        [SerializeField]
        LayerMask obstacleLayer;
        [SerializeField]
        LayerMask specLayer; // special abstract layer

        [SerializeField, Tooltip ("Fade material template used for the runtime fade material.")]
        Material hdrMaterial;
        [SerializeField, Tooltip ("Optional low-quality fade material template.")]
        Material lowMaterial;
        [SerializeField, Range (0f, 1f), Tooltip ("Opacity of an occluded object.")]
        float occludedAlpha = 0.35f;
        [SerializeField, Min (0f), Tooltip ("Fade in/out duration in seconds.")]
        float fadeDuration = 0.15f;
        [SerializeField, Min (0f), Tooltip ("Delay before a no-longer-occluded object starts fading back in, in unscaled seconds.")]
        float restoreDelay = 0.15f;

        /// <summary>Optional host hook, e.g. disable detection while the character is dead or in a result screen.</summary>
        public Func<bool> CanCheckObstacle { get; set; } = () => true;

        Material fadeMaterial;
        UnityEngine.Camera targetCamera;

        readonly Dictionary<Renderer, OccluderState> occluders = new ();
        readonly Dictionary<Renderer, float> pendingRestoreTimes = new ();
        readonly List<Renderer> pendingRestoreBuffer = new ();
        readonly HashSet<Renderer> desiredRenderers = new ();
        readonly List<OccluderState> activeFades = new ();
        readonly Stack<OccluderState> statePool = new ();
        readonly Dictionary<int, Material[]> fadeMaterialsByCount = new ();
        readonly Dictionary<Collider, CameraOcclusionObjs> occluderBindingsCache = new ();
        readonly HashSet<Transform> visitedHitTransforms = new ();
        MaterialPropertyBlock fadeBlock;

        const int MaxOcclusionHits = 32;
        const int MaxOverlapHits = 8;
        const float RayOriginProbeRadius = 0.05f;
        static readonly int baseMapPropertyId = Shader.PropertyToID ("_BaseMap");
        static readonly int baseColorPropertyId = Shader.PropertyToID ("_BaseColor");

        RaycastHit[] occlusionHits;
        Collider[] overlapHits;
        int occlusionMask;
        Vector3 rayStart;
        Vector3 raydir_specs;
        Vector3 characterToCameraVec;

        Vector3 lastDetectCharacterPosition;
        Vector3 lastDetectCameraPosition;
        Quaternion lastDetectCameraRotation;
        float lastDetectTime;
        bool hasLastDetectState;

        sealed class OccluderState {
            public Renderer renderer;
            public Material[] originalMaterials;
            public Texture baseMap;
            public Color color;
            public float fade = 1f;
            public bool isActive;
        }

        void Awake () {
            occlusionHits = new RaycastHit[MaxOcclusionHits];
            overlapHits = new Collider[MaxOverlapHits];
            occlusionMask = groundLayer.value | wallLayer.value | obstacleLayer.value | specLayer.value;
            // MaterialPropertyBlock 底层是原生对象，不能在 MonoBehaviour 构造/字段初始化阶段创建，必须放到 Awake。
            fadeBlock = new MaterialPropertyBlock ();

#if !UNITY_EDITOR
            isOpenTest = false;
#endif
        }

        void Start () {
            targetCamera = GetComponent<UnityEngine.Camera> ();
            if (!targetCamera)
                targetCamera = UnityEngine.Camera.main;

            Material template = hdrMaterial;
            if (!template)
                template = lowMaterial;

            fadeMaterial = CreateFadeMaterial (template);
            if (!fadeMaterial) {
                Debug.LogError ("[CameraOcclusion] No valid URP Lit fade material template (needs _BaseMap / _BaseColor).", this);
                enabled = false;
            }
        }

        static Material CreateFadeMaterial (Material template) {
            if (!template || !template.HasProperty (baseMapPropertyId) || !template.HasProperty (baseColorPropertyId))
                return null;

            // URP Lit is opaque by default; recreate it as an alpha-blended transparent material for the fade.
            Material material = new Material (template);
            material.name = template.name + " (Runtime Fade)";
            material.SetFloat ("_Surface", 1f);
            material.SetFloat ("_Blend", 0f);
            material.SetFloat ("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
            material.SetFloat ("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            material.SetFloat ("_ZWrite", 0f);
            material.EnableKeyword ("_SURFACE_TYPE_TRANSPARENT");
            material.SetOverrideTag ("RenderType", "Transparent");
            material.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
            return material;
        }

        void LateUpdate () {
            if (!character || (CanCheckObstacle != null && !CanCheckObstacle ())) {
                RecoverAll ();
                return;
            }

            Vector3 cameraPosition = transform.position;
            Quaternion cameraRotation = transform.rotation;

            // Skip raycasts while the character and camera are still; fades and pending restores still advance every frame.
            if (IsDetectNeeded (cameraPosition, cameraRotation)) {
                hasLastDetectState = true;
                lastDetectCharacterPosition = character.position;
                lastDetectCameraPosition = cameraPosition;
                lastDetectCameraRotation = cameraRotation;
                lastDetectTime = Time.unscaledTime;

                DetectObstacles (cameraPosition);
                ReconcileDesiredRenderers ();
            }

            ProcessPendingRestores ();
            UpdateActiveFades (Time.unscaledDeltaTime);
        }

        bool IsDetectNeeded (Vector3 cameraPosition, Quaternion cameraRotation) {
            if (!hasLastDetectState)
                return true;

            float moveThresholdSqr = detectMoveThreshold * detectMoveThreshold;
            if ((character.position - lastDetectCharacterPosition).sqrMagnitude > moveThresholdSqr)
                return true;
            if ((cameraPosition - lastDetectCameraPosition).sqrMagnitude > moveThresholdSqr)
                return true;
            if (Quaternion.Angle (cameraRotation, lastDetectCameraRotation) > detectRotateThreshold)
                return true;
            // Moving occluders do not move the character or camera, so re-detect at a low fixed rate while still.
            if (detectInterval > 0f && Time.unscaledTime - lastDetectTime >= detectInterval)
                return true;

            return false;
        }

        void DetectObstacles (Vector3 cameraPosition) {
            desiredRenderers.Clear ();
            visitedHitTransforms.Clear ();

            rayStart = character.position + Vector3.up * characterHeightOffset;
            characterToCameraVec = cameraPosition - rayStart;
            float distanceSqr = characterToCameraVec.sqrMagnitude;
            if (distanceSqr <= 0.0001f)
                return;

            float distance = Mathf.Sqrt (distanceSqr);
            // Geometry inside the camera near clip plane is clipped and cannot occlude the view.
            float nearClipMargin = targetCamera ? Mathf.Max (0.05f, targetCamera.nearClipPlane) : 0.05f;
            float rayDistance = Mathf.Min (maxDistance, distance - nearClipMargin);
            if (rayDistance <= 0f)
                return;

            raydir_specs = characterToCameraVec / distance;
            ShowDebugRay (rayDistance);

            int hitCount = Physics.RaycastNonAlloc (
                rayStart,
                raydir_specs,
                occlusionHits,
                rayDistance,
                occlusionMask,
                QueryTriggerInteraction.Ignore
            );

            for (int i = 0; i < hitCount; i++) {
                var hit = occlusionHits[i];
                if (!hit.collider)
                    continue;

                if (isOpenTest) {
                    Debug.DrawRay (rayStart, raydir_specs * hit.distance, Color.red, 0f);
#if UNITY_EDITOR
                    Debug.Log ($"CameraOcclusionMgr --> hit index:{i} - {hit.collider.name}");
#endif
                }

                AddOccluders (hit.collider);
            }

            // A raycast never reports a collider that contains its origin. While the character overlaps an
            // occluder (for example while walking through the demo Obstacle), collect those colliders explicitly
            // so the object starts fading as soon as it covers the character instead of after the character exits it.
            int overlapCount = Physics.OverlapSphereNonAlloc (
                rayStart,
                RayOriginProbeRadius,
                overlapHits,
                occlusionMask,
                QueryTriggerInteraction.Ignore
            );

            for (int i = 0; i < overlapCount; i++) {
                var overlap = overlapHits[i];
                if (!overlap)
                    continue;

                if (isOpenTest) {
#if UNITY_EDITOR
                    Debug.Log ($"CameraOcclusionMgr --> overlap index:{i} - {overlap.name}");
#endif
                }

                AddOccluders (overlap);
            }
        }

        void ShowDebugRay (float rayDistance) {
            if (isOpenTest)
                Debug.DrawRay (rayStart, raydir_specs * rayDistance, Color.green, 0f);
        }

        void AddOccluders (Collider hitCollider) {
            if (!hitCollider)
                return;

            // Multiple hits on the same object only need to be resolved once per detection.
            Transform hitTransform = hitCollider.transform;
            if (!visitedHitTransforms.Add (hitTransform))
                return;

            // Cache the binding lookup per collider; missing/unbound components are skipped silently.
            if (!occluderBindingsCache.TryGetValue (hitCollider, out var occluder)) {
                occluder = hitCollider.GetComponentInParent<CameraOcclusionObjs> ();
                occluderBindingsCache[hitCollider] = occluder;
            }

            if (!occluder)
                return;

            var bindRenderers = occluder.BindRenderers;
            if (bindRenderers == null)
                return;

            for (int i = 0; i < bindRenderers.Count; i++) {
                var renderer = bindRenderers[i];
                if (!renderer)
                    continue;
                if (renderer is not MeshRenderer && renderer is not SkinnedMeshRenderer)
                    continue;
                desiredRenderers.Add (renderer);
            }
        }

        // Only react to changes between the detection result and the currently faded set:
        // new occluders start fading in immediately, no-longer-occluded ones wait for restoreDelay
        // and then fade back. Still-occluded or settled renderers are not touched here.
        void ReconcileDesiredRenderers () {
            foreach (var renderer in desiredRenderers) {
                if (!renderer)
                    continue;

                // Re-occluded during the restore delay: cancel the pending restore and fade back in.
                pendingRestoreTimes.Remove (renderer);

                if (occluders.TryGetValue (renderer, out var existing)) {
                    if (!existing.isActive && !Mathf.Approximately (existing.fade, occludedAlpha))
                        ActivateFade (existing);
                    continue;
                }

                RegisterOccluder (renderer);
            }

            if (occluders.Count == 0)
                return;

            float expireTime = Time.unscaledTime + restoreDelay;
            foreach (var item in occluders) {
                var renderer = item.Key;
                if (!renderer || desiredRenderers.Contains (renderer))
                    continue;

                var state = item.Value;
                if (state.isActive || pendingRestoreTimes.ContainsKey (renderer))
                    continue;

                if (restoreDelay > 0f)
                    pendingRestoreTimes[renderer] = expireTime;
                else
                    ActivateFade (state);
            }
        }

        void RegisterOccluder (Renderer renderer) {
            Material[] originals = renderer.sharedMaterials;
            if (originals == null || originals.Length == 0)
                return;

            var state = statePool.Count > 0 ? statePool.Pop () : new OccluderState ();
            state.renderer = renderer;
            state.originalMaterials = originals;
            state.fade = 1f;
            state.isActive = false;

            // Cache the appearance once; the fade only changes alpha afterwards.
            Material source = originals[0];
            Texture baseMap = null;
            Color color = Color.white;
            if (source) {
                if (source.HasProperty (baseMapPropertyId))
                    baseMap = source.GetTexture (baseMapPropertyId);
                if (!baseMap)
                    baseMap = source.mainTexture;
                color = source.HasProperty (baseColorPropertyId) ? source.GetColor (baseColorPropertyId) : source.color;
            }

            state.baseMap = baseMap ? baseMap : Texture2D.whiteTexture;
            state.color = color;

            renderer.sharedMaterials = GetFadeMaterials (originals.Length);
            occluders.Add (renderer, state);
            ActivateFade (state);
        }

        // Share one replacement Material[] per material slot count instead of allocating per renderer.
        Material[] GetFadeMaterials (int count) {
            if (!fadeMaterialsByCount.TryGetValue (count, out var materials)) {
                materials = new Material[count];
                for (int i = 0; i < count; i++)
                    materials[i] = fadeMaterial;
                fadeMaterialsByCount[count] = materials;
            }
            return materials;
        }

        void ActivateFade (OccluderState state) {
            if (state.isActive)
                return;
            state.isActive = true;
            activeFades.Add (state);
        }

        void ProcessPendingRestores () {
            if (pendingRestoreTimes.Count == 0)
                return;

            float now = Time.unscaledTime;
            pendingRestoreBuffer.Clear ();
            foreach (var item in pendingRestoreTimes) {
                if (now >= item.Value)
                    pendingRestoreBuffer.Add (item.Key);
            }

            for (int i = 0; i < pendingRestoreBuffer.Count; i++) {
                var renderer = pendingRestoreBuffer[i];
                pendingRestoreTimes.Remove (renderer);
                if (!renderer || desiredRenderers.Contains (renderer))
                    continue;
                if (occluders.TryGetValue (renderer, out var state) && !state.isActive)
                    ActivateFade (state);
            }
        }

        // Only renderers that are actually transitioning are updated every frame;
        // settled occluded renderers keep their alpha without any per-frame material writes.
        void UpdateActiveFades (float deltaTime) {
            if (activeFades.Count == 0)
                return;

            float fadeStep = fadeDuration > 0.0001f ? deltaTime / fadeDuration : 1f;

            for (int i = activeFades.Count - 1; i >= 0; i--) {
                var state = activeFades[i];
                var renderer = state.renderer;
                if (!renderer) {
                    state.isActive = false;
                    activeFades.RemoveAt (i);
                    occluders.Remove (state.renderer);
                    pendingRestoreTimes.Remove (state.renderer);
                    RecycleState (state);
                    continue;
                }

                bool isOccluded = desiredRenderers.Contains (renderer);
                float target = isOccluded ? occludedAlpha : 1f;
                state.fade = Mathf.MoveTowards (state.fade, target, fadeStep);
                ApplyFade (state);

                if (!Mathf.Approximately (state.fade, target))
                    continue;

                state.isActive = false;
                activeFades.RemoveAt (i);

                if (!isOccluded && state.fade >= 1f) {
                    RestoreOccluder (state);
                    occluders.Remove (renderer);
                    pendingRestoreTimes.Remove (renderer);
                    RecycleState (state);
                }
            }
        }

        void ApplyFade (OccluderState state) {
            if (!state.renderer)
                return;

            // Defensive: some Unity flows (e.g. domain reload disabled) can reach this before Awake.
            if (fadeBlock == null)
                fadeBlock = new MaterialPropertyBlock ();

            Color color = state.color;
            color.a *= state.fade;
            fadeBlock.SetTexture (baseMapPropertyId, state.baseMap);
            fadeBlock.SetColor (baseColorPropertyId, color);
            state.renderer.SetPropertyBlock (fadeBlock);
        }

        void RestoreOccluder (OccluderState state) {
            if (!state.renderer)
                return;

            state.renderer.sharedMaterials = state.originalMaterials;
            state.renderer.SetPropertyBlock (null);
        }

        void RecycleState (OccluderState state) {
            state.renderer = null;
            state.originalMaterials = null;
            state.baseMap = null;
            state.color = Color.white;
            state.fade = 1f;
            state.isActive = false;
            statePool.Push (state);
        }

        void OnDisable () {
            RecoverAll ();
            occluderBindingsCache.Clear ();
        }

        void OnDestroy () {
            RecoverAll ();
            occluderBindingsCache.Clear ();
            statePool.Clear ();
            fadeMaterialsByCount.Clear ();
            if (fadeMaterial)
                Destroy (fadeMaterial);
        }

        void RecoverAll () {
            foreach (var item in occluders) {
                RestoreOccluder (item.Value);
                RecycleState (item.Value);
            }
            occluders.Clear ();
            desiredRenderers.Clear ();
            activeFades.Clear ();
            pendingRestoreTimes.Clear ();
            pendingRestoreBuffer.Clear ();
            visitedHitTransforms.Clear ();
            hasLastDetectState = false;
        }
    }
}
