using System.Collections.Generic;
using UnityEngine;

namespace LowoUN.Camera {
    public class CameraOcclusionMgr : MonoBehaviour {
        [SerializeField, Tooltip ("Draws occlusion debug rays while playing in the Editor.")]
        bool isOpenTest;

        [SerializeField]
        Transform character;

        [SerializeField]
        float maxDistance = 100f;

        [SerializeField, Tooltip ("Ray origin offset above the character pivot.")]
        float characterHeightOffset = 0.8f;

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

        Material fadeMaterial;

        readonly Dictionary<Renderer, OccluderState> occluders = new ();
        readonly HashSet<Renderer> currentOccluders = new ();
        readonly List<OccluderState> statesToRemove = new ();
        readonly MaterialPropertyBlock fadeBlock = new ();

        RaycastHit hit_ground;
        RaycastHit hit_wall;
        RaycastHit hit_obstacle;
        RaycastHit[] hit_specs;
        int hit_specs_count;

        Vector3 rayStart;
        Vector3 raydir_specs;
        Vector3 characterToCameraVec;

        sealed class OccluderState {
            public Renderer renderer;
            public Material[] originalMaterials;
            public Material[] fadeMaterials;
            public Material sourceMaterial;
            public float fade = 1f;
        }

        void Awake () {
            hit_specs = new RaycastHit[8];

#if !UNITY_EDITOR
            isOpenTest = false;
#endif
        }

        void Start () {
            fadeMaterial = CreateFadeMaterial (hdrMaterial ? hdrMaterial : lowMaterial);
            if (!fadeMaterial) {
                Debug.LogError ("[CameraOcclusion] No fade material template assigned.", this);
                enabled = false;
            }
        }

        static Material CreateFadeMaterial (Material template) {
            if (!template)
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
            if (!character) {
                RecoverAll ();
                return;
            }

            rayStart = character.position + Vector3.up * characterHeightOffset;
            characterToCameraVec = transform.position - rayStart;
            if (characterToCameraVec.sqrMagnitude <= 0.0001f) {
                RecoverAll ();
                return;
            }

            raydir_specs = characterToCameraVec.normalized;
            float rayDistance = Mathf.Min (maxDistance, characterToCameraVec.magnitude);

            ShowDebugRay ();
            currentOccluders.Clear ();

            if (Physics.Raycast (rayStart, raydir_specs, out hit_wall, rayDistance, wallLayer)) {
                if (isOpenTest)
                    Debug.DrawRay (rayStart, raydir_specs * hit_wall.distance, Color.red, 0f);
                AddOccluders (hit_wall.transform);
            }

            if (Physics.Raycast (rayStart, raydir_specs, out hit_ground, rayDistance, groundLayer)) {
                if (isOpenTest)
                    Debug.DrawRay (rayStart, raydir_specs * hit_ground.distance, Color.red, 0f);
                AddOccluders (hit_ground.transform);
            }

            if (Physics.Raycast (rayStart, raydir_specs, out hit_obstacle, rayDistance, obstacleLayer)) {
                if (isOpenTest)
                    Debug.DrawRay (rayStart, raydir_specs * hit_obstacle.distance, Color.red, 0f);
                AddOccluders (hit_obstacle.transform);
            }

            hit_specs_count = Physics.RaycastNonAlloc (
                rayStart,
                raydir_specs,
                hit_specs,
                rayDistance,
                specLayer
            );

            for (int i = 0; i < hit_specs_count; i++) {
                Transform hitTransform = hit_specs[i].transform;
                if (!hitTransform)
                    continue;

                if (isOpenTest)
                    Debug.DrawRay (rayStart, raydir_specs * hit_specs[i].distance, Color.red, 0f);
                AddOccluders (hitTransform);
            }

            UpdateOccluders (Time.deltaTime);
        }

        void ShowDebugRay () {
            if (isOpenTest)
                Debug.DrawRay (rayStart, characterToCameraVec, Color.green, 0f);
        }

        void AddOccluders (Transform hitTransform) {
            if (!hitTransform)
                return;

            var occluder = hitTransform.GetComponent<CameraOcclusionObjs> ();
            if (!occluder)
                return;

            var bindRenderers = occluder.BindRenderers;
            if (bindRenderers == null)
                return;

            for (int i = 0; i < bindRenderers.Count; i++) {
                var renderer = bindRenderers[i];
                if (renderer)
                    currentOccluders.Add (renderer);
            }
        }

        void UpdateOccluders (float deltaTime) {
            if (!fadeMaterial)
                return;

            foreach (var renderer in currentOccluders) {
                if (!renderer || occluders.ContainsKey (renderer))
                    continue;
                RegisterOccluder (renderer);
            }

            float fadeStep = fadeDuration > 0.0001f ? deltaTime / fadeDuration : 1f;
            statesToRemove.Clear ();

            foreach (var item in occluders) {
                var state = item.Value;
                if (!state.renderer) {
                    statesToRemove.Add (state);
                    continue;
                }

                bool isOccluded = currentOccluders.Contains (state.renderer);
                float target = isOccluded ? occludedAlpha : 1f;
                state.fade = Mathf.MoveTowards (state.fade, target, fadeStep);

                if (!isOccluded && state.fade >= 1f) {
                    statesToRemove.Add (state);
                    continue;
                }

                ApplyFade (state);
            }

            for (int i = 0; i < statesToRemove.Count; i++) {
                var state = statesToRemove[i];
                RestoreOccluder (state);
                occluders.Remove (state.renderer);
            }
        }

        void RegisterOccluder (Renderer renderer) {
            Material[] originals = renderer.sharedMaterials;
            if (originals == null || originals.Length == 0)
                return;

            var state = new OccluderState {
                renderer = renderer,
                originalMaterials = originals,
                sourceMaterial = originals[0],
                fade = 1f,
            };
            state.fadeMaterials = new Material[originals.Length];
            for (int i = 0; i < originals.Length; i++)
                state.fadeMaterials[i] = fadeMaterial;

            renderer.sharedMaterials = state.fadeMaterials;
            occluders.Add (renderer, state);
        }

        void ApplyFade (OccluderState state) {
            if (!state.renderer)
                return;

            Texture baseMap = null;
            Color color = Color.white;
            var source = state.sourceMaterial;
            if (source) {
                if (source.HasProperty ("_BaseMap"))
                    baseMap = source.GetTexture ("_BaseMap");
                if (!baseMap)
                    baseMap = source.mainTexture;
                color = source.HasProperty ("_BaseColor") ? source.GetColor ("_BaseColor") : source.color;
            }

            if (!baseMap)
                baseMap = Texture2D.whiteTexture;

            color.a *= state.fade;
            fadeBlock.SetTexture ("_BaseMap", baseMap);
            fadeBlock.SetColor ("_BaseColor", color);
            state.renderer.SetPropertyBlock (fadeBlock);
        }

        void RecoverAll () {
            foreach (var state in occluders.Values)
                RestoreOccluder (state);
            occluders.Clear ();
        }

        void RestoreOccluder (OccluderState state) {
            if (!state.renderer)
                return;

            state.renderer.sharedMaterials = state.originalMaterials;
            state.renderer.SetPropertyBlock (null);
        }
    }
}
