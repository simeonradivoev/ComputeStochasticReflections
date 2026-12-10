#if SR_HDRP
using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace Trive.Rendering
{
	[Serializable]
	public sealed class StochasticReflectionsQualityParameter : VolumeParameter<StochasticReflectionsQuality>
	{
		public StochasticReflectionsQualityParameter(StochasticReflectionsQuality value, bool overrideState = false) : base(value, overrideState) { }
	}

	[Serializable]
	public sealed class StochasticReflectionsDebugViewParameter : VolumeParameter<StochasticReflectionsDebugView>
	{
		public StochasticReflectionsDebugViewParameter(StochasticReflectionsDebugView value, bool overrideState = false) : base(value, overrideState) { }
	}

	[Serializable]
	public sealed class StochasticReflectionsNoiseParameter : VolumeParameter<StochasticReflectionsNoise>
	{
		public StochasticReflectionsNoiseParameter(StochasticReflectionsNoise value, bool overrideState = false) : base(value, overrideState) { }
	}

	/// <summary>
	/// HDRP volume settings for the stochastic screen space reflections custom pass (<see cref="StochasticReflectionsPass"/>).
	/// A volume has to override <see cref="enabled"/> to true for the pass to do anything. The parameters are those of
	/// <see cref="StochasticReflectionsSettings"/>, which the URP feature uses as well; see its tooltips.
	/// </summary>
	[Serializable]
	[VolumeComponentMenu("Post-processing/Stochastic Screen Space Reflections (HDRP)")]
	public sealed class StochasticReflectionsVolume : VolumeComponent
	{
		[Tooltip("Turns the pass on. The effect is off until a volume overrides this to true.")]
		public BoolParameter enabled = new BoolParameter(false);

		[Tooltip("Low: half-res rays and resolve, 48 steps. Medium: half-res rays, full-res resolve, 96 steps. High: full res, 128 steps. Custom uses the values below.")]
		public StochasticReflectionsQualityParameter quality = new StochasticReflectionsQualityParameter(StochasticReflectionsQuality.Medium);

		[Header("Custom quality")]
		[Tooltip("One ray per 2x2 pixels (the start pixel rotates every frame).")]
		public BoolParameter halfResRays = new BoolParameter(true);
		[Tooltip("Resolve and filters at half resolution, depth-aware upsample in the composite.")]
		public BoolParameter halfResResolve = new BoolParameter(false);
		[Tooltip("Hi-Z march iterations per ray.")]
		public ClampedIntParameter maxSteps = new ClampedIntParameter(96, 8, 192);

		[Header("Rays")]
		[Tooltip("Random numbers that pick each ray in its lobe. Blue noise (default): the most even grain and the least flicker. Filter adapted: ordered for the ray reuse and the temporal blend, a little less noise, more flicker. Interleaved gradient: least noise, but its diagonal lattice shows. " +
		         "The pattern stands still while the temporal pass is off.")]
		public StochasticReflectionsNoiseParameter noise = new StochasticReflectionsNoiseParameter(StochasticReflectionsNoise.BlueNoise);
		[Tooltip("Ray length (m).")]
		public MinFloatParameter maxDistance = new MinFloatParameter(60f, 1f);
		[Tooltip("How far (m) a ray may be behind a depth-buffer surface and still hit it (+2 % of the distance).")]
		public ClampedFloatParameter thickness = new ClampedFloatParameter(0.15f, 0.02f, 1f);
		[Tooltip("Surfaces rougher than this (perceptual roughness) get no rays.")]
		public ClampedFloatParameter maxRoughness = new ClampedFloatParameter(0.6f, 0.1f, 1f);
		[Tooltip("Pulls the GGX samples toward the mirror direction (less noise, sharper).")]
		public ClampedFloatParameter brdfBias = new ClampedFloatParameter(0.7f, 0f, 1f);
		[Tooltip("Fade of hits near the screen edge (uv).")]
		public ClampedFloatParameter screenEdgeFade = new ClampedFloatParameter(0.2f, 0.01f, 0.5f);
		[Tooltip("Weight of the reflection added on top of HDRP's lighting.")]
		public ClampedFloatParameter intensity = new ClampedFloatParameter(1f, 0f, 1f);
		[Tooltip("Reflect last frame's anti-aliased image (TAA's history, reprojected) instead of this frame's raw one. The raw " +
		         "image is jittered by TAA: a bright line thinner than a pixel is drawn on some frames and not others, and its " +
		         "reflection blinked. Needs TAA on the camera (Game cameras only).")]
		public BoolParameter previousFrameColor = new BoolParameter(true);
		[Tooltip("Read each opaque's specular colour (F0) from its HDRP Lit material with an override draw. Off: dielectric F0 0.04 everywhere (metals reflect far too little).")]
		public BoolParameter specularFromMaterials = new BoolParameter(true);
		[Tooltip("Blur rough and far reflections by reading a mip of the image sized by the reflection cone.")]
		public BoolParameter colorMips = new BoolParameter(true);
		[Tooltip("A blurred (mip) read keeps only the light within this fraction of the hit's view depth; the rest comes from sharper levels.")]
		public ClampedFloatParameter mipDepthTolerance = new ClampedFloatParameter(0.2f, 0.05f, 1f);
		[Tooltip("Neighbours' rays each pixel reuses (4 or 8).")]
		public ClampedIntParameter reuseRays = new ClampedIntParameter(8, 4, 8);
		[Tooltip("Most extra rays per pixel where the reflection flickered in the last frames. 0 = off. Needs the temporal filter.")]
		public ClampedIntParameter extraRays = new ClampedIntParameter(2, 0, 3);
		[Tooltip("Frame-to-frame change (tonemapped luma) per extra ray.")]
		public ClampedFloatParameter extraRayThreshold = new ClampedFloatParameter(0.02f, 0.01f, 0.5f);

		[Header("Denoise")]
		public BoolParameter temporal = new BoolParameter(true);
		[Tooltip("History kept where the frame differs a lot from it.")]
		public ClampedFloatParameter temporalResponseMin = new ClampedFloatParameter(0.85f, 0f, 1f);
		[Tooltip("History kept where it matches.")]
		public ClampedFloatParameter temporalResponseMax = new ClampedFloatParameter(0.96f, 0f, 1f);
		[Tooltip("History clip box: mean +- this many standard deviations of the 3x3 neighbourhood.")]
		public ClampedFloatParameter temporalClip = new ClampedFloatParameter(2f, 0.5f, 4f);
		[Tooltip("Camera jump (m) that drops the history.")]
		public MinFloatParameter historyResetDistance = new MinFloatParameter(3f, 0f);
		[Tooltip("3x3 median after the temporal pass (fireflies).")]
		public BoolParameter median = new BoolParameter(false);
		[Tooltip("Edge-aware 5x5 blur after the temporal pass, radius growing with roughness.")]
		public BoolParameter spatialFilter = new BoolParameter(false);
		[Tooltip("Spatial filter radius (screen pixels) at the roughness cut-off.")]
		public ClampedFloatParameter spatialRadius = new ClampedFloatParameter(2f, 1f, 16f);
		[Tooltip("Where screen-space hits and misses meet, the spatial filter widens to this radius (screen pixels) at the roughness cut-off, less on smoother surfaces. 0 = off.")]
		public ClampedFloatParameter transitionSoftness = new ClampedFloatParameter(4f, 0f, 48f);

		[Header("Debug")]
		public BoolParameter sceneView = new BoolParameter(true);
		[Tooltip("Fallback: what HDRP lit without the reflection. ExtraRays: the reflection in grey, red where extra rays were traced (needs the spatial filter).")]
		public StochasticReflectionsDebugViewParameter debugView = new StochasticReflectionsDebugViewParameter(StochasticReflectionsDebugView.None);

		/// <remarks>
		/// <see cref="VolumeComponent.active"/> is not used: it is not a <see cref="VolumeParameter"/>, so the volume manager
		/// never copies it into the stack. <see cref="enabled"/> is blended like any other parameter.
		/// </remarks>
		public bool IsActive() => enabled.value && intensity.value > 0f && quality.value != StochasticReflectionsQuality.Off;

		/// <summary>Copies the blended values into the settings the shared compute takes.</summary>
		public void CopyTo(StochasticReflectionsSettings s)
		{
			s.quality = quality.value;
			s.halfResRays = halfResRays.value;
			s.halfResResolve = halfResResolve.value;
			s.maxSteps = maxSteps.value;
			s.noise = noise.value;
			s.maxDistance = maxDistance.value;
			s.thickness = thickness.value;
			s.maxRoughness = maxRoughness.value;
			s.brdfBias = brdfBias.value;
			s.screenEdgeFade = screenEdgeFade.value;
			s.intensity = intensity.value;
			s.previousFrameColor = previousFrameColor.value;
			s.colorMips = colorMips.value;
			s.mipDepthTolerance = mipDepthTolerance.value;
			s.reuseRays = reuseRays.value;
			s.extraRays = extraRays.value;
			s.extraRayThreshold = extraRayThreshold.value;
			s.temporal = temporal.value;
			s.temporalResponseMin = temporalResponseMin.value;
			s.temporalResponseMax = temporalResponseMax.value;
			s.temporalClip = temporalClip.value;
			s.historyResetDistance = historyResetDistance.value;
			s.median = median.value;
			s.spatialFilter = spatialFilter.value;
			s.spatialRadius = spatialRadius.value;
			s.transitionSoftness = transitionSoftness.value;
			s.sceneView = sceneView.value;
			s.debugView = debugView.value;
		}
	}
}
#endif
