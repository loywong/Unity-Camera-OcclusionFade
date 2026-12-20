# Unity Camera Occlusion Fade

> **中文摘要**：第三人称相机的遮挡淡出组件。每帧从角色（带高度偏移）向相机做一次 `RaycastNonAlloc`，命中带 `CameraOcclusionObjs` 的遮挡物后，用运行时创建的 URP Lit 透明材质和 `MaterialPropertyBlock` 保留原贴图/颜色并平滑淡出；离开遮挡后自动恢复。支持多层、多个遮挡物、无 GC（稳态）和 `CanCheckObstacle` 状态钩子。Unity 2021.3 LTS · URP 12.1 · MIT。

![Unity 2021.3.45f1](https://img.shields.io/badge/Unity-2021.3.45f1-black)
![URP 12.1.15](https://img.shields.io/badge/URP-12.1.15-blue)
![License MIT](https://img.shields.io/badge/License-MIT-green)

A small camera occlusion fade component for Unity URP third-person cameras. It raycasts from the character to the camera, collects occluders bound via `CameraOcclusionObjs`, and fades them by alpha while preserving their base map and color.

Part of the **LowoUN** series.

## Demo

> **TODO:** Add a short before/after GIF of `Assets/Sample.unity` showing the fade on and off.

## Features

- **Character-to-camera occlusion test** in `LateUpdate`, with a configurable height offset and the ray stopping at the camera.
- **Single non-alloc raycast** over the combined ground / wall / obstacle / special layers (`Physics.RaycastNonAlloc`, 16 hits, trigger colliders ignored).
- **Occluder binding** through `CameraOcclusionObjs`; the component can sit on the hit collider or any parent.
- **Runtime fade material** created from a URP Lit template, with per-renderer base map/color copied through `MaterialPropertyBlock`.
- **Smooth fade in/out** between `1` and `occludedAlpha` over `fadeDuration`, then restores the original materials and property block.
- **State hooks**: `CanCheckObstacle` (`Func<bool>`) for dead/result/cutscene states; `OnDisable` / `OnDestroy` restore everything.
- **Debug rays** in the Editor (`isOpenTest`).

## How it works

```mermaid
flowchart TD
    A["LateUpdate"] --> B["Ray from character to camera"]
    B --> C["Physics.RaycastNonAlloc"]
    C --> D["CameraOcclusionObjs found on hit"]
    D --> E["Collect bound Renderers"]
    E --> F["Fade state per Renderer"]
    F --> G["MaterialPropertyBlock alpha"]
    F --> H["Restore original materials"]
```

1. `LateUpdate` builds a ray from `character.position + Vector3.up * characterHeightOffset` to the camera, clamped to `maxDistance`.
2. One `Physics.RaycastNonAlloc` finds all occluders on the combined layer masks.
3. Each hit is resolved with `GetComponentInParent<CameraOcclusionObjs>()`; its bound renderers are added to the current occluder set.
4. A fade state is created per renderer on demand. The renderer's shared materials are replaced by the runtime fade material, and a `MaterialPropertyBlock` carries the original `_BaseMap` / `_BaseColor` plus the current alpha.
5. When the renderer is no longer hit, its alpha fades back to `1`; once it reaches `1`, the original materials and property block are restored.

## Quick start

**Requirements:** Unity 2021.3.45f1 (2021.3 LTS), URP 12.1.15.

1. Open the project and `Assets/Sample.unity`.
2. Press Play. The sample has a `CameraOcclusionMgr` on the camera, a character reference, and a `CameraOcclusionObjs` on the occluder.
3. `isOpenTest` draws the occlusion ray and hit markers in the Editor.
4. Tune `maxDistance`, `characterHeightOffset`, `occludedAlpha`, and `fadeDuration` on the `CameraOcclusionMgr` component.

## Integrating into your project

1. Add **`CameraOcclusionMgr`** to your camera GameObject (or any object at the camera position).
2. Assign:
   - `character`: the tracked character transform.
   - `groundLayer` / `wallLayer` / `obstacleLayer` / `specLayer`: layers used by occluder colliders.
   - `hdrMaterial`: a URP Lit material used as the fade-material template (for example `Mat_Fade`). `lowMaterial` is an optional fallback template.
   - `occludedAlpha` (default `0.35`) and `fadeDuration` (default `0.15`).
3. For each occluder:
   - Put its collider on one of the layer masks above.
   - Add **`CameraOcclusionObjs`** to the collider object or any parent.
   - Add the occluder's `Renderer`s to `BindRenderers`.
4. Optional: disable detection while the character is dead or the result screen is open:

```csharp
var occlusion = camera.GetComponent<CameraOcclusionMgr>();
occlusion.CanCheckObstacle = () => !player.IsDead && !resultScreen.activeSelf;
```

`CanCheckObstacle` defaults to `() => true`. While it returns `false`, all faded renderers are restored immediately.

## Notes and limitations

- **URP Lit template required.** The runtime material copies `hdrMaterial` (or `lowMaterial` when `hdrMaterial` is missing) and assumes URP Lit properties (`_Surface`, `_SrcBlend`, `_DstBlend`, `_BaseMap`, `_BaseColor`). A custom shader may not fade correctly.
- **Single appearance per renderer.** The fade uses the first original material's `_BaseMap` / `_BaseColor`; multi-material renderers may not preserve each slot's look.
- **Transparent fade.** The runtime material is alpha-blended, so overlapping occluders can have sorting/overdraw cost. A dither / alpha-clip fade is a future improvement.
- **16 hits per raycast.** `MaxOcclusionHits` is 16; increase it if more occluders can sit between the character and the camera.
- **`Mat_Fade` is only a template.** The material used at runtime is a generated transparent instance; the template's own color is not the final look.
- No automated tests, CI, or UPM package yet.

## Project structure

```text
Assets/
├── CameraOcclusionMgr.cs
├── CameraOcclusionObjs.cs
├── Mat_Character.mat
├── Mat_Default.mat
├── Mat_Fade.mat
├── Sample.unity
└── URP/
```

## License

MIT — see [LICENSE](LICENSE).

Part of the **LowoUN** series by [Loy Wong](https://github.com/loywong).
