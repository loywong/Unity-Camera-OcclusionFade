# Unity Camera Occlusion Fade

> **中文摘要**：第三人称相机的遮挡淡出组件。角色/相机位移或旋转超过阈值时才从角色（带高度偏移）向相机做一次 `RaycastNonAlloc`（32 命中槽、扣除相机近裁剪面余量），静止时按 `detectInterval` 低频复检以支持移动遮挡物；命中带 `CameraOcclusionObjs` 的遮挡物后，用运行时创建的 URP Lit 透明材质和 `MaterialPropertyBlock` 保留原贴图/颜色并平滑淡出；离开遮挡并经过 `restoreDelay` 后淡入恢复。只有正在过渡的遮挡物会被逐帧更新，稳态时零材质写入；支持多层、多个遮挡物、`CanCheckObstacle` 状态钩子，并保证在 CinemachineBrain 之后执行。Unity 2021.3 LTS · URP 12.1 · MIT。

![Unity 2021.3.45f1](https://img.shields.io/badge/Unity-2021.3.45f1-black)
![URP 12.1.15](https://img.shields.io/badge/URP-12.1.15-blue)
![License MIT](https://img.shields.io/badge/License-MIT-green)

A small camera occlusion fade component for Unity URP third-person cameras. It raycasts from the character to the camera, collects occluders bound via `CameraOcclusionObjs`, and fades them by alpha while preserving their base map and color.

Part of the **LowoUN** series.

## Demo

> **TODO:** Add a short before/after GIF of `Assets/Sample.unity` showing the fade on and off.

## Features

- **Character-to-camera occlusion test** in `LateUpdate` (`DefaultExecutionOrder(1000)`, after `CinemachineBrain`), with a configurable height offset and the ray stopping before the camera near clip plane.
- **Throttled detection**: raycasts re-run when the character/camera moves past `detectMoveThreshold`, the camera rotates past `detectRotateThreshold`, or every `detectInterval` seconds while still (set `0` for strict zero-ray idle); fades and pending restores still advance every frame.
- **Single non-alloc raycast** over the combined ground / wall / obstacle / special layers (`Physics.RaycastNonAlloc`, 32 hits, trigger colliders ignored), plus an overlap probe at the character sample point so occluders that contain the character still fade; per-collider binding cache, per-hit-transform dedupe and `MeshRenderer` / `SkinnedMeshRenderer` filtering.
- **Occluder binding** through `CameraOcclusionObjs` via `GetComponentInParent`; the component can sit on the hit collider or any parent.
- **Runtime fade material** created from a URP Lit template, with each renderer's base map/color cached once and passed through a shared `MaterialPropertyBlock`.
- **Smooth fade in/out** between `1` and `occludedAlpha` over `fadeDuration` in unscaled time; a no-longer-occluded renderer waits `restoreDelay` before fading back, and restores its original materials and property block once fully visible.
- **Diff-based updates**: only transitioning renderers are touched per frame; settled occluders get no material writes, replacement material arrays are shared per slot count, and state objects are pooled.
- **State hooks**: `CanCheckObstacle` (`Func<bool>`) for dead/result/cutscene states; `OnDisable` / `OnDestroy` restore everything and clear caches.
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

1. `LateUpdate` runs after `CinemachineBrain`; runs the raycast when the character/camera moves or rotates, or at a low fixed rate (`detectInterval`) while still so moving occluders are still picked up. The ray goes from `character.position + Vector3.up * characterHeightOffset` to the camera, clamped to `maxDistance` and shortened by the camera near clip margin.
2. One `Physics.RaycastNonAlloc` finds all occluders on the combined layer masks (32 hits, triggers ignored).
3. Each hit collider is resolved once per detection with a cached `GetComponentInParent<CameraOcclusionObjs>()`; its bound `MeshRenderer` / `SkinnedMeshRenderer` instances are collected into a desired set.
4. The desired set is diffed against the currently faded renderers. A new renderer is registered: its original materials and first material's `_BaseMap` / `_BaseColor` are cached, its shared materials are replaced by the shared runtime fade material array, and it starts fading in. Only transitioning renderers update their `MaterialPropertyBlock` alpha each frame.
5. When a renderer is no longer hit it waits `restoreDelay` (unscaled time), then fades back to alpha `1`; once fully visible the original materials and property block are restored.

## Quick start

**Requirements:** Unity 2021.3.45f1 (2021.3 LTS), URP 12.1.15.

1. Open the project and `Assets/Sample.unity`.
2. Press Play. The sample has a `CameraOcclusionMgr` on the camera, a character reference, and a `CameraOcclusionObjs` on the occluder.
3. `isOpenTest` draws the occlusion ray and hit markers in the Editor.
4. Tune `maxDistance`, `characterHeightOffset`, `detectMoveThreshold`, `detectRotateThreshold`, `detectInterval`, `occludedAlpha`, `fadeDuration`, and `restoreDelay` on the `CameraOcclusionMgr` component.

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

- **URP Lit template required.** The runtime material copies `hdrMaterial` (or `lowMaterial` when `hdrMaterial` is missing) and expects URP Lit properties (`_Surface`, `_SrcBlend`, `_DstBlend`, `_BaseMap`, `_BaseColor`); templates without `_BaseMap` / `_BaseColor` are rejected with an error. A custom shader may not fade correctly.
- **Single appearance per renderer.** The fade uses the first original material's `_BaseMap` / `_BaseColor`; multi-material renderers may not preserve each slot's look.
- **Transparent fade.** The runtime material is alpha-blended, so overlapping occluders can have sorting/overdraw cost. A dither / alpha-clip fade is a future improvement.
- **32 hits per raycast.** `MaxOcclusionHits` is 32; increase it if more occluders can sit between the character and the camera.
- **Unscaled fade time.** Fade and restore delay use unscaled time, so fades keep working while `Time.timeScale` is `0`. The near clip margin uses the `Camera` on this GameObject or `Camera.main` (defaults to `0.05` when neither exists). `detectInterval` defaults to `0.1` seconds; set it to `0` if occluders are static and idle raycasts should be eliminated completely.
- **Colliders containing the character.** `Physics.Raycast` skips a collider that contains its origin, so an occluder the character is standing inside would not be reported by the ray alone; an `OverlapSphereNonAlloc` probe at the character sample point covers it (8 results, triggers ignored).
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
