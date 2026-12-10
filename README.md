# Compute Stochastic Screen Space Reflections
Compute Stochastic Screen Space Reflections for Unity: URP (Render Graph), HDRP and the built-in pipeline with Post Processing v2.

> **3.0: URP and a rewritten HDRP path.** URP and HDRP run the same compute shader
> (`Resources/Shaders/Common/StochasticReflections.compute`, dispatched by `StochasticReflectionsCompute`); each pipeline
> only prepares its inputs and composites the result. The PPv2 / built-in path is unchanged. The URP and HDRP work was
> carried out with the help of an AI coding agent.

# Contents
* [Features](#Features)
* [Requirements](#Requirements)
* [Installation](#Installation)
* [Usage (URP)](#usage-urp-render-graph--unity-6)
* [Usage (HDRP)](#usage-hdrp-17--unity-6)
* [Usage (Post Processing v2)](#usage-post-processing-v2)
* [References](#References)
* [Showcase](#Showcase)
* [Performance](#Performance)

# Features
URP and HDRP:
* Hi-Z ray march through a nearest-depth pyramid, GGX importance sampling with a mirror bias
* Ray noise (`noise`), read per ray texel so half-res rays keep its spectrum:
  * **Blue noise** (default): void-and-cluster, each pixel stepped along the R2 sequence per frame. Even grain and the
    least flicker
  * **Filter adapted**: spatiotemporal noise after Donnelly et al. 2024 ("FAST"), 32 frames whose order is optimised
    for this effect's ray reuse and temporal blend
  * **Interleaved gradient**: held still, values turned per frame. Least noise, but its diagonal lattice shows
  * **White**: per pixel and frame hash, for comparison

  The noise stands still while the temporal pass is off. The textures' generators are in `Tools~` (Python with numpy
  and Pillow; the filter-adapted one also needs numba)
* Ratio-estimator resolve that reuses 4 or 8 neighbours' rays per pixel, the pattern turned per pixel (fixed over frames)
* Colour pyramid built with a 1-3-3-1 filter (each level read as a UAV of the one above), read with a cubic B-spline
  at one fractional mip per pixel, sized by the reflection cone at the hit distance the temporal pass averaged.
  A blurred level only counts the light that sits at the hit's depth (`mipDepthTolerance`), so a far wall beside a
  bright, near object on screen does not reflect its glow
* Temporal accumulation at the reflection's virtual image (and the surface, weighted by closeness), variance clipping
  in tonemapped space (`temporalClip`, 2 sigma by default), a disocclusion test that allows the surface's own depth slope
* Extra rays (up to 3) only where the reflection flickered in the last frames
* Optional 3x3 median and an edge-aware spatial filter that widens where hits and misses meet
* Half-res rays (start pixel rotating per frame) and/or half-res resolve with a depth-aware upsample
* Reflects last frame's TAA image (reprojected) instead of the jittered raw frame, so thin bright lines don't blink in
  reflections; a transparent-coverage mask keeps TAA's transparents off the surfaces behind them (`previousFrameColor`,
  needs TAA on the camera)
* Quality presets (Off / Low / Medium / High / Custom) and debug views: Reflections, HitShare, Fallback, ExtraRays and
  Rays (each pixel's own ray, before reuse and every filter: shows the ray noise itself)

URP only:
* The composite **swaps** the hit share of URP Lit's reflection-probe reflection for the traced one
  (`colour += envBRDF * (ssr.rgb - ssr.a * probe)`, probes sampled like URP Lit, scaled by URP's SSAO when it ran),
  so probes and screen-space reflections never stack and misses keep exactly the probe reflection
* Specular F0 and smoothness from each renderer's own URP Lit material (override draw)

Post Processing v2 (original version): Hierarchical Z casting, temporal reprojection, median filtering, colour mip
pyramid, raycast / resolve downsampling, multi-bounce reprojection, specular elongation, contact hardening.

# Requirements
* Compute shader capable video card
* URP: Unity 6 with URP 17 (Render Graph). Normals texture (the feature requests it), depth texture
* HDRP: Unity 6 with HDRP 17, Lit Shader Mode `Deferred Only` (the pass reads the normal buffer), MSAA off
* Built-in: deferred rendering and [Post Processing v2](https://github.com/Unity-Technologies/PostProcessing)

Each implementation compiles only when its pipeline package is installed (`SR_URP`, `SR_HDRP`, `SR_PPV2` version defines);
the pipeline's shaders carry `PackageRequirements`, so the package has no hard dependency on any of them.

| Pipeline | Entry point | Rendering hook |
| --- | --- | --- |
| URP 17 (Render Graph) | `StochasticReflectionsFeature` renderer feature | after opaques |
| HDRP 17 | `StochasticReflectionsVolume` volume override | `StochasticReflectionsPass` custom pass |
| Post Processing v2 / built-in | `StochasticReflections` effect in a PPv2 profile | PPv2 renderer |

# Installation
In a unity project go to your `Packages` folder. Open `manifest.json` and add into the dependencies the following line: 

```
"com.simeonradivoev.stochastic-reflections": "https://github.com/simeonradivoev/ComputeStochasticReflections.git"
```

# Usage (URP Render Graph / Unity 6)
Add **Stochastic Reflections Feature** to your Universal Renderer asset and pick a quality. Shaders and the compute
shader are found in `Resources` when the feature is created.

* Materials need URP Lit's properties (`_BaseMap`, `_BaseColor`, `_Metallic` / `_MetallicGlossMap`, `_SpecColor` /
  `_SpecGlossMap`, `_Smoothness`) for the spec override; others come out rough and get no rays.
* The composite rebuilds each pixel's probe reflection from that F0 / smoothness and the normals texture, so both must
  describe the surface the colour pass shaded. A shader that changes them in its forward pass (wetness, for example)
  must make the same change in its DepthNormals pass, or the probe shows under the traced reflection.
* Objects drawn by the GPU Resident Drawer are left out of the spec and transparent-mask override draws (Unity ignores
  override shaders for them), so they get no rays and no transparent mask.
* `previousFrameColor` needs TAA; without it (Scene view, paused Game view) this frame's colour is used.
  `StochasticReflectionsFeature.UsedPreviousFrameColor` says whether the last Game frame used it.
* Any texture attached next to the camera's depth uses that depth's MSAA sample count, so MSAA is supported.

# Usage (HDRP 17 / Unity 6)
The HDRP version is a `CustomPass` plus a `VolumeComponent`. `StochasticReflectionsHDRP.compute` turns HDRP's depth,
normal buffer (normal + roughness) and colour into the shared compute's inputs; specular F0 comes from each opaque's
HDRP Lit material (`_BaseColor`, `_Metallic`, `_MaskMap` with the metallic remap, specular-colour mode) through an
override draw, or a dielectric 0.04 with **Specular From Materials** off.

Setup:

1. On the HDRP asset set **Lit Shader Mode** to `Deferred Only` and disable **MSAA**.
2. Disable **Screen Space Reflection** on the HDRP asset, otherwise both effects stack.
3. Add a `Custom Pass Volume` (Global, Injection Point `Before Transparent`) with the `Stochastic Reflections` pass.
4. Add a global `Volume` and override **Post-processing > Stochastic Screen Space Reflections (HDRP)**. Tick its
   **Enabled** checkbox: the effect is off until a volume turns it on.

Both objects can be created at once with `GameObject > Rendering > Stochastic Reflections (HDRP)`.
`Tools > Rendering > Validate Stochastic Reflections (HDRP) Setup` checks the HDRP asset settings.

Notes:

* **The reflection is added on top of HDRP's lighting.** HDRP has no separable reflection buffer, so unlike URP its
  probe and sky reflections are not swapped out where the rays hit: both show there. Lower **Intensity** if that is
  too strong.
* Objects drawn by the GPU Resident Drawer are left out of the material F0 draw (Unity ignores override shaders for
  them) and keep the dielectric F0 0.04; their smoothness still comes from the normal buffer.
* **Previous Frame Color** reads HDRP's TAA history: it needs TAA on the camera (`Anti-aliasing` = Temporal
  Anti-aliasing) and works on Game cameras only; otherwise this frame's colour is used. Transparents are masked out of
  it like in URP (the pass draws their coverage after the reflections ran). `StochasticReflectionsPass.UsedPreviousFrameColor`
  says whether the last Game frame used it.
* The history is per camera; it resets on a camera jump (`historyResetDistance`) or a quality change.
* Single-pass instanced XR is not supported (the pass reads slice 0 of HDRP's texture-array buffers).
* Use the volume's **Enabled** checkbox to turn the effect off. The **Active** checkbox of the component in a profile
  is not a `VolumeParameter`, so it is not blended into the volume stack.

# Usage (Post Processing v2)
Just add a new effect in a post processing profile under `Custom/Stochastic Screen Space Reflections`
For VR use the test branch called `StereoRendering`. It currently only supports multi pass rendering.

# References
* Rewritten from [Xerxes1138](https://github.com/Xerxes1138/StochasticScreenSpaceReflection)
* Based mainly on [Tomasz Stachowiak and Yasin Uludag, Siggraph15](https://www.ea.com/frostbite/news/stochastic-screen-space-reflections)

# Showcase
[![](https://img.youtube.com/vi/9D0kRA7vSCQ/default.jpg)](https://www.youtube.com/watch?v=9D0kRA7vSCQ)
[![](https://img.youtube.com/vi/LuLO25cPwyI/default.jpg)](https://www.youtube.com/watch?v=LuLO25cPwyI)

# Real life usage
[![](https://img.youtube.com/vi/MtAYmqzJM5g/default.jpg)](https://www.youtube.com/watch?v=MtAYmqzJM5g)

# Screenshots

![](https://simeonradivoev.com/assets/img/sOaJn-um7v-1371.png)
![](https://simeonradivoev.com/assets/img/eg_SptG5HM-1375.png)

# Before and After
![Before](https://simeonradivoev.com/assets/img/ZV3xQ7PYAB-1373.png) ![After](https://simeonradivoev.com/assets/img/2OiSyBw8dJ-1373.png)

# Performance
## Post Processing v2 / built-in
Tested on a GTX 1070 at 1080p (the original built-in pipeline version). The URP / HDRP version has not been
measured in this package yet.

* Highest Quality, High Quality Blur
	* Raycasting: 1.4 ms
	* Blur: 0.73 ms
	* Temporal: 0.67 ms
	* Resolve: 0.55 ms
	* **Total + Others: 4.15 ms**

* Raycast and Resolved downsampled, Low Quality Blur
	* Raycasting: 0.5 ms
	* Temporal: 0.19 ms
	* Resolve: 0.19 ms
	* **Total + Others: 1.7 ms**
