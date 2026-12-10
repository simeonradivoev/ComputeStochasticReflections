using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace Trive.Rendering
{
	public enum StochasticReflectionsQuality { Off, Low, Medium, High, Custom }

	/// <summary>
	/// Rays: each pixel's own ray only, before reuse, extra rays and every filter (the temporal pass included), to judge the
	/// ray noise itself. The noise still changes per frame while the temporal setting is on.
	/// </summary>
	public enum StochasticReflectionsDebugView { None, Reflections, HitShare, Fallback, ExtraRays, Rays }

	/// <summary>Random numbers that pick each pixel's ray in its GGX lobe.</summary>
	public static class StochasticReflectionsDebug
	{
		/// <summary>The view the composite draws: Rays is the Reflections view of an unfiltered resolve.</summary>
		public static float Composite(StochasticReflectionsDebugView v) =>
			(float)(v == StochasticReflectionsDebugView.Rays ? StochasticReflectionsDebugView.Reflections : v);
	}

	public enum StochasticReflectionsNoise
	{
		/// <summary>
		/// Filter-adapted spatiotemporal noise (after Donnelly et al. 2024, "FAST"), 32 frames of 64x64: each pixel's 32 values are
		/// spread evenly, and their order is optimised so what the reuse and the temporal blend leave is as little as possible.
		/// </summary>
		FilterAdapted,
		/// <summary>Blue noise texture (spatially even grain), shifted along the R2 sequence every frame (well spread over frames).</summary>
		BlueNoise,
		/// <summary>Interleaved gradient noise (Jimenez), a frame offset each frame. No texture; diagonal grain.</summary>
		InterleavedGradient,
		/// <summary>Hash per pixel and frame: no structure in space or time. For comparison: the slowest to converge.</summary>
		White,
	}

	/// <summary>
	/// Settings shared by the URP renderer feature and the HDRP volume (which copies its parameters into one each frame).
	/// </summary>
	[Serializable]
	public class StochasticReflectionsSettings
	{
		[Tooltip("Low: half-res rays and resolve, 48 steps. Medium: half-res rays, full-res resolve, 96 steps. " +
		         "High: full res, 128 steps. Custom uses the values below.")]
		public StochasticReflectionsQuality quality = StochasticReflectionsQuality.Medium;

		[Header("Custom quality")]
		[Tooltip("One ray per 2x2 pixels (the start pixel rotates every frame). Ignored (full-res rays) while the internal " +
		         "resolution is below 90 % of the screen: the upscaler would blow the grain up again.")]
		public bool halfResRays = true;
		[Tooltip("Resolve (and temporal, median, spatial) at half resolution, depth-aware upsample in the composite.")]
		public bool halfResResolve;
		[Tooltip("Hi-Z march iterations per ray.")]
		[Range(8, 192)] public int maxSteps = 96;

		[Header("Rays")]
		[Tooltip("Random numbers that pick each ray in its lobe. Blue noise (default): the most even grain and the least flicker. Filter adapted: ordered for the ray reuse and the temporal blend, a little less noise, more flicker. Interleaved gradient: least noise, but its diagonal lattice shows. " +
		         "The pattern stands still while the temporal pass is off.")]
		public StochasticReflectionsNoise noise = StochasticReflectionsNoise.BlueNoise;
		[Tooltip("Ray length (m); longer rays are misses and keep the fallback.")]
		public float maxDistance = 60f;
		[Tooltip("How far (m) a ray may be behind a depth-buffer surface and still hit it (+2 % of the distance).")]
		[Range(0.02f, 1f)] public float thickness = 0.15f;
		[Tooltip("Surfaces rougher than this (perceptual roughness) keep the fallback only.")]
		[Range(0.1f, 1f)] public float maxRoughness = 0.6f;
		[Tooltip("Pulls the GGX samples toward the mirror direction (less noise, sharper, less physically rough).")]
		[Range(0f, 1f)] public float brdfBias = 0.7f;
		[Tooltip("Fade of hits near the screen edge (uv, smoothstep): how gradually screen-space hits hand over to the fallback.")]
		[Range(0.01f, 0.5f)] public float screenEdgeFade = 0.2f;
		[Tooltip("Share of the screen-space hits over the fallback (0 = fallback only).")]
		[Range(0f, 1f)] public float intensity = 1f;
		[Tooltip("Reflect last frame's anti-aliased image (TAA's history, reprojected) instead of this frame's raw " +
		         "one. The raw image is jittered by TAA: a bright line thinner than a pixel is drawn on some frames and not " +
		         "others, and its reflection blinked. Needs TAA on the camera; without it (and in the Scene view) this frame's image is used.")]
		public bool previousFrameColor = true;
		[Tooltip("Blur rough and far reflections by reading a smaller copy (mip) of the image, sized by the reflection cone. " +
		         "Off: every hit reads the full-res image (bilinear), sharper but noisier; the pyramid's mips are not built.")]
		public bool colorMips = true;
		[Tooltip("A blurred (mip) read keeps only the light that sits within this fraction of the hit's view depth and takes " +
		         "the rest from sharper levels. Mips average across depth edges: without it a hit on a far wall beside a near, " +
		         "bright object on screen read that object's glow.")]
		[Range(0.05f, 1f)] public float mipDepthTolerance = 0.2f;
		[Tooltip("Neighbours' rays each pixel reuses (4 or 8). 8 is steadier on thin bright reflections, at twice the resolve cost.")]
		[Range(4, 8)] public int reuseRays = 8;
		[Tooltip("Most extra rays per pixel where the reflection flickered in the last frames (its frame-to-frame change, " +
		         "measured by the temporal pass). Costs only there. 0 = off. Needs the temporal filter.")]
		[Range(0, 3)] public int extraRays = 2;
		[Tooltip("Frame-to-frame change (tonemapped luma, 0-1) per extra ray: lower traces them in more places.")]
		[Range(0.01f, 0.5f)] public float extraRayThreshold = 0.02f;

		[Header("Denoise")]
		public bool temporal = true;
		[Tooltip("History kept where the frame differs a lot from it.")]
		[Range(0f, 1f)] public float temporalResponseMin = 0.85f;
		[Tooltip("History kept where it matches.")]
		[Range(0f, 1f)] public float temporalResponseMax = 0.96f;
		[Tooltip("History clip box: mean +- this many standard deviations of the 3x3 neighbourhood. Wider keeps more history " +
		         "(less flicker on thin bright reflections), narrower drops stale reflections sooner.")]
		[Range(0.5f, 4f)] public float temporalClip = 2f;
		[Tooltip("Camera jump (m) that drops the history.")]
		public float historyResetDistance = 3f;
		[Tooltip("3x3 median after the temporal pass (fireflies). Blocky on glossy floors; the spatial filter usually does better.")]
		public bool median;
		[Tooltip("Edge-aware 5x5 blur after the temporal pass, radius growing with roughness.")]
		public bool spatialFilter = false;
		[Tooltip("Spatial filter radius (screen pixels) at the roughness cut-off.")]
		[Range(1f, 16f)] public float spatialRadius = 2f;
		[Tooltip("Where screen-space hits and misses meet, the spatial filter widens to this radius (screen pixels) at the roughness cut-off, less on smoother surfaces. 0 = off.")]
		[Range(0f, 48f)] public float transitionSoftness = 4f;

		public bool sceneView = true;
		[Tooltip("Fallback: what the misses keep. ExtraRays: the reflection in grey, red where extra rays were traced (needs the spatial filter).")]
		public StochasticReflectionsDebugView debugView = StochasticReflectionsDebugView.None;

		public struct Preset { public bool HalfRays, HalfResolve; public int Steps; }

		public Preset Resolved => quality switch
		{
			StochasticReflectionsQuality.Custom => new Preset { HalfRays = halfResRays, HalfResolve = halfResResolve, Steps = Mathf.Clamp(maxSteps, 8, 192) },
			StochasticReflectionsQuality.Low => new Preset { HalfRays = true, HalfResolve = true, Steps = 48 },
			StochasticReflectionsQuality.High => new Preset { HalfRays = false, HalfResolve = false, Steps = 128 },
			_ => new Preset { HalfRays = true, HalfResolve = false, Steps = 96 },
		};
	}

	/// <summary>
	/// Per-camera state the temporal pass keeps between frames: ping-pong history (colour, depth + instability, smoothed hit
	/// distance), last frame's matrices and position, and (URP) where transparents covered the opaques last frame.
	/// </summary>
	public sealed class StochasticReflectionsHistory
	{
		public readonly RTHandle[] Color = new RTHandle[2], Depth = new RTHandle[2], Dist = new RTHandle[2];
		public int Index, Width, Height;
		/// <summary>
		/// Frames this camera rendered: seeds the ray noise and the half-res ray jitter. Not Time.frameCount, which stands still
		/// outside Play mode: the Scene view's noise was then frozen to the screen while the scene slid under it.
		/// </summary>
		public int Frame;
		public bool Valid;
		public Matrix4x4 PrevVP;
		/// <summary>Last frame's view-projection without the TAA jitter: TAA's history is resolved on the unjittered grid.</summary>
		public Matrix4x4 PrevVPNoJitter;
		public Vector3 PrevPos;
		public StochasticReflectionsQuality PrevQuality;
		/// <summary>Where transparents covered the opaques last frame (full res), and the frame it was drawn in.</summary>
		public RTHandle TransparentMask;
		public int MaskFrame = -1;
		/// <summary>HDRP: the last frame the camera rendered with TAA (its history then holds that frame's image).</summary>
		public int TaaFrame = -1;

		public void EnsureMask(int width, int height)
		{
			if (TransparentMask != null && TransparentMask.rt.width == width && TransparentMask.rt.height == height) return;
			TransparentMask?.Release();
			TransparentMask = Alloc(width, height, GraphicsFormat.R8_UNorm, "SSR_TransparentMask");
			MaskFrame = -1;
		}

		public void Ensure(int width, int height)
		{
			if (Color[0] != null && Width == width && Height == height) return;
			ReleaseHistory();
			Width = width;
			Height = height;
			for (var i = 0; i < 2; i++)
			{
				Color[i] = Alloc(width, height, GraphicsFormat.R16G16B16A16_SFloat, "SSR_History" + i);
				// x: view depth, y: instability (where the extra rays go)
				Depth[i] = Alloc(width, height, GraphicsFormat.R32G32_SFloat, "SSR_HistoryDepth" + i);
				// hit distance averaged over frames: picks the colour mip steadily
				Dist[i] = Alloc(width, height, GraphicsFormat.R16_SFloat, "SSR_HistoryDist" + i);
			}
			Valid = false;
		}

		void ReleaseHistory()
		{
			for (var i = 0; i < 2; i++)
			{
				Color[i]?.Release();
				Depth[i]?.Release();
				Dist[i]?.Release();
				Color[i] = Depth[i] = Dist[i] = null;
			}
			Valid = false;
		}

		public void Release()
		{
			ReleaseHistory();
			TransparentMask?.Release();
			TransparentMask = null;
			MaskFrame = -1;
		}

		static RTHandle Alloc(int w, int h, GraphicsFormat fmt, string name)
		{
			var rt = new RenderTexture(w, h, fmt, GraphicsFormat.None)
			{
				enableRandomWrite = true, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp,
				name = name, hideFlags = HideFlags.HideAndDontSave,
			};
			rt.Create();
			return RTHandles.Alloc(rt, transferOwnership: true);
		}
	}

	/// <summary>Histories of every camera that rendered the effect; destroyed cameras are dropped on the next lookup.</summary>
	public sealed class StochasticReflectionsHistories
	{
		readonly Dictionary<Camera, StochasticReflectionsHistory> m_History = new Dictionary<Camera, StochasticReflectionsHistory>();
		readonly List<Camera> m_Dead = new List<Camera>();

		public StochasticReflectionsHistory Get(Camera cam)
		{
			m_Dead.Clear();
			foreach (var kv in m_History)
				if (kv.Key == null) m_Dead.Add(kv.Key);
			foreach (var c in m_Dead)
			{
				m_History[c].Release();
				m_History.Remove(c);
			}
			if (!m_History.TryGetValue(cam, out var h))
			{
				h = new StochasticReflectionsHistory();
				m_History[cam] = h;
			}
			return h;
		}

		public void Release()
		{
			foreach (var h in m_History.Values) h.Release();
			m_History.Clear();
		}
	}

	/// <summary>
	/// One frame of the effect: sizes, matrices, parameters and the textures the kernels read and write. Filled by
	/// <see cref="StochasticReflectionsCompute.Setup"/>, textures bound by the pipeline's pass, run by
	/// <see cref="StochasticReflectionsCompute.Dispatch"/>.
	/// </summary>
	public sealed class StochasticReflectionsFrame
	{
		// inputs: depth (raw, R32 or the camera's), world normals (xyz), specular F0 (rgb) + smoothness (a), lit colour
		public RenderTargetIdentifier Depth, Normals, Spec, Color;
		// last frame's TAA image and transparent coverage (UsePrevColor only)
		public RenderTargetIdentifier PrevColor, PrevMask;
		// working textures (see StochasticReflectionsCompute.Formats) and the history
		public RenderTargetIdentifier HiZ, Pyramid, LightZ, Rays, RaysExtra, Resolve, ResolveDist, Median, Spatial;
		public RenderTargetIdentifier HistPrev, HistDepthPrev, HistCur, HistDepthCur, HistDistPrev, HistDistCur;

		public bool Temporal, UseMedian, UseSpatial, UsePrevColor;
		public StochasticReflectionsNoise Noise;
		public int W, H, Rw, Rh, Sw, Sh, HiZMips, ColorMips, ExtraRays;
		public Vector4 ZParams, RayJitter;
		public Vector3 CamPos;
		public Matrix4x4 VP, InvVP, PrevVP, PrevColorVP;
		public float Near, Steps, MaxDist, MipDepth, Thickness, Bias, MaxRough, Edge, Ppm, Frame, HistValid,
			RespMin, RespMax, Clip, ReuseRays, ExtraThreshold, DebugExtra, BlurRadius, SoftEdge;
	}

	/// <summary>
	/// Dispatches <c>Resources/Shaders/Common/StochasticReflections.compute</c>: Hi-Z, colour pyramid, rays, resolve, temporal,
	/// median and spatial filter. Pipeline independent: the URP feature and the HDRP pass only make its inputs and composite
	/// its result.
	/// </summary>
	public static class StochasticReflectionsCompute
	{
		/// <summary>Resources path of the 64x64 blue noise (two independent void-and-cluster masks in R and G).</summary>
		public const string BlueNoisePath = "Textures/StochasticBlueNoise";
		static Texture2D s_BlueNoise;
		static Texture2D BlueNoise => s_BlueNoise != null ? s_BlueNoise : s_BlueNoise = Resources.Load<Texture2D>(BlueNoisePath);
		/// <summary>Resources path of the filter-adapted noise: a 64 x (64 * 32) flipbook, slice f at rows [64 f, 64 f + 64).</summary>
		public const string FilterAdaptedNoisePath = "Textures/StochasticFilterAdaptedNoise";
		static Texture2D s_FilterAdapted;
		static Texture2D FilterAdaptedNoise => s_FilterAdapted != null ? s_FilterAdapted : s_FilterAdapted = Resources.Load<Texture2D>(FilterAdaptedNoisePath);

		public const string ComputePath = "Shaders/Common/StochasticReflections";
		public const int MaxHiZMips = 8;
		public const int MaxColorMips = 7;

		public static readonly GraphicsFormat HiZFormat = GraphicsFormat.R32_SFloat;
		public static readonly GraphicsFormat PyramidFormat = GraphicsFormat.R16G16B16A16_SFloat;
		public static readonly GraphicsFormat LightZFormat = GraphicsFormat.R32G32_SFloat;
		public static readonly GraphicsFormat RaysFormat = GraphicsFormat.R32G32B32A32_SFloat;
		public static readonly GraphicsFormat ResolveFormat = GraphicsFormat.R16G16B16A16_SFloat;
		public static readonly GraphicsFormat DistFormat = GraphicsFormat.R16_SFloat;

		/// <summary>
		/// Fills <paramref name="f"/> for this frame (everything but the textures) and moves the camera's history on:
		/// call once per camera per frame. <paramref name="gpuProj"/> is the projection the depth was rendered with (with the
		/// TAA jitter), already through <c>GL.GetGPUProjectionMatrix(.., true)</c>; <paramref name="view"/> the world-to-camera
		/// matrix in absolute world space. <paramref name="screenWidth"/> is the output width the image is upscaled to.
		/// </summary>
		public static void Setup(StochasticReflectionsFrame f, StochasticReflectionsSettings set, StochasticReflectionsHistory hist,
			Camera cam, int w, int h, int screenWidth, Matrix4x4 gpuProj, Matrix4x4 view, Vector3 camPos)
		{
			var pr = set.Resolved;
			// below ~screen resolution the upscaler magnifies the ray grid: trace every pixel then
			var halfRays = pr.HalfRays && w >= 0.9f * screenWidth;
			f.W = w; f.H = h;
			f.Rw = halfRays ? Mathf.Max(1, (w + 1) / 2) : w;
			f.Rh = halfRays ? Mathf.Max(1, (h + 1) / 2) : h;
			f.Sw = pr.HalfResolve ? Mathf.Max(1, (w + 1) / 2) : w;
			f.Sh = pr.HalfResolve ? Mathf.Max(1, (h + 1) / 2) : h;
			f.HiZMips = Mathf.Min(MaxHiZMips, Mathf.FloorToInt(Mathf.Log(Mathf.Max(w, h), 2f)) + 1);
			// one level (no mips) when colorMips is off: the resolve then reads the full-res image only
			f.ColorMips = set.colorMips ? Mathf.Min(MaxColorMips, Mathf.FloorToInt(Mathf.Log(Mathf.Max(w, h), 2f)) + 1) : 1;

			float n = cam.nearClipPlane, fa = cam.farClipPlane;
			if (SystemInfo.usesReversedZBuffer)
			{
				var x = -1f + fa / n;
				f.ZParams = new Vector4(x, 1f, x / fa, 1f / fa);
			}
			else
			{
				float x = 1f - fa / n, y = fa / n;
				f.ZParams = new Vector4(x, y, x / fa, y / fa);
			}
			var vp = gpuProj * view;
			f.Near = n;
			f.VP = vp;
			f.InvVP = vp.inverse;
			f.CamPos = camPos;
			f.Ppm = 0.5f * h * Mathf.Abs(gpuProj.m11);
			f.Steps = pr.Steps;
			f.MaxDist = Mathf.Max(1f, set.maxDistance);
			f.Thickness = set.thickness;
			f.Bias = set.brdfBias;
			f.MaxRough = set.maxRoughness;
			f.Edge = set.screenEdgeFade;
			f.MipDepth = set.mipDepthTolerance;
			// Without the temporal pass nothing averages the frames, so the noise (ray directions, the half-res ray start, the
			// reuse pattern's rotation) stands still: a fixed grain instead of one that changes every frame.
			var frame = set.temporal ? hist.Frame++ : 0;
			f.Frame = frame % 64;
			f.Noise = set.noise;
			f.RayJitter = new Vector4(frame & 1, (frame >> 1) & 1, 0f, 0f);
			f.RespMin = set.temporalResponseMin;
			f.RespMax = set.temporalResponseMax;
			f.Clip = set.temporalClip;
			var rawRays = set.debugView == StochasticReflectionsDebugView.Rays;
			f.ReuseRays = rawRays ? 1f : set.reuseRays >= 6 ? 8f : 4f;   // reuse 1: the pixel's own ray (kOffsets[0] = 0)
			f.Temporal = set.temporal && !rawRays;
			// extra rays read the instability the temporal pass keeps in its history
			f.ExtraRays = f.Temporal ? set.extraRays : 0;
			f.ExtraThreshold = set.extraRayThreshold;
			f.UseMedian = set.median && !rawRays;
			f.UseSpatial = set.spatialFilter && !rawRays;
			f.DebugExtra = set.debugView == StochasticReflectionsDebugView.ExtraRays && set.spatialFilter ? 1f : 0f;   // drawn by the spatial pass
			f.BlurRadius = set.spatialRadius;
			f.SoftEdge = set.transitionSoftness;
			f.UsePrevColor = false;

			if (f.Temporal)
			{
				hist.Ensure(f.Sw, f.Sh);
				var reset = set.historyResetDistance;
				if ((camPos - hist.PrevPos).sqrMagnitude > reset * reset || set.quality != hist.PrevQuality) hist.Valid = false;
				f.PrevVP = hist.PrevVP;
				f.HistValid = hist.Valid ? 1f : 0f;
			}
			else
			{
				hist.Release();
				f.PrevVP = vp;
				f.HistValid = 0f;
			}
		}

		/// <summary>
		/// Binds the history textures (prev = last frame's, cur = this frame's) and swaps them for the next frame. Call after
		/// <see cref="Setup"/> when <see cref="StochasticReflectionsFrame.Temporal"/>, with the history's handles turned into
		/// whatever the pipeline binds (render-graph imports in URP).
		/// </summary>
		public static void AdvanceHistory(StochasticReflectionsHistory hist, Matrix4x4 vp, Matrix4x4 vpNoJitter, Vector3 camPos,
			StochasticReflectionsQuality quality)
		{
			hist.PrevVPNoJitter = vpNoJitter;
			hist.Index ^= 1;
			hist.Valid = true;
			hist.PrevVP = vp;
			hist.PrevPos = camPos;
			hist.PrevQuality = quality;
		}

		/// <summary>The texture the composite reads: the last filter that ran (premultiplied, a = hit share).</summary>
		public static RenderTargetIdentifier Result(StochasticReflectionsFrame f) =>
			f.UseSpatial ? f.Spatial : f.UseMedian ? f.Median : f.Temporal ? f.HistCur : f.Resolve;

		static int G(int n) => (n + 7) / 8;

		static readonly ProfilingSampler s_HiZ = new ProfilingSampler("SSR Hi-Z"), s_Prepare = new ProfilingSampler("SSR Prepare"),
			s_Raycast = new ProfilingSampler("SSR Raycast"), s_Resolve = new ProfilingSampler("SSR Resolve"),
			s_Temporal = new ProfilingSampler("SSR Temporal"), s_Median = new ProfilingSampler("SSR Median"),
			s_Spatial = new ProfilingSampler("SSR Spatial");

		public static void Dispatch(CommandBuffer cmd, ComputeShader cs, StochasticReflectionsFrame d)
		{
			int kHiZCopy = cs.FindKernel("CSHiZCopy"), kHiZDown = cs.FindKernel("CSHiZDown");
			int kPrep = cs.FindKernel("CSPrepare"), kRay = cs.FindKernel("CSRaycast"), kRes = cs.FindKernel("CSResolve");
			int kTmp = cs.FindKernel("CSTemporal"), kMed = cs.FindKernel("CSMedian"), kSpa = cs.FindKernel("CSSpatial");
			int kDown = cs.FindKernel("CSDownsample");

			// 0. Hi-Z (nearest chain)
			using (new ProfilingScope(cmd, s_HiZ))
			{
				cmd.SetComputeIntParams(cs, "_SR_HiZSize", d.W, d.H, d.W, d.H);
				cmd.SetComputeTextureParam(cs, kHiZCopy, "_SR_HiZDepth", d.Depth);
				cmd.SetComputeTextureParam(cs, kHiZCopy, "_SR_HiZDst", d.HiZ, 0);
				cmd.DispatchCompute(cs, kHiZCopy, G(d.W), G(d.H), 1);
				int sw = d.W, sh = d.H;
				for (var m = 1; m < d.HiZMips; m++)
				{
					int dw = Mathf.Max(1, sw >> 1), dh = Mathf.Max(1, sh >> 1);
					cmd.SetComputeIntParams(cs, "_SR_HiZSize", sw, sh, dw, dh);
					cmd.SetComputeTextureParam(cs, kHiZDown, "_SR_HiZSrc", d.HiZ, m - 1);
					cmd.SetComputeTextureParam(cs, kHiZDown, "_SR_HiZDst", d.HiZ, m);
					cmd.DispatchCompute(cs, kHiZDown, G(dw), G(dh), 1);
					sw = dw; sh = dh;
				}
			}

			cmd.SetComputeVectorParam(cs, "_SR_ScreenSize", new Vector4(d.W, d.H, 1f / d.W, 1f / d.H));
			cmd.SetComputeVectorParam(cs, "_SR_RaySize", new Vector4(d.Rw, d.Rh, 1f / d.Rw, 1f / d.Rh));
			cmd.SetComputeVectorParam(cs, "_SR_ResolveSize", new Vector4(d.Sw, d.Sh, 1f / d.Sw, 1f / d.Sh));
			cmd.SetComputeVectorParam(cs, "_SR_ZParams", d.ZParams);
			cmd.SetComputeMatrixParam(cs, "_SR_VP", d.VP);
			cmd.SetComputeMatrixParam(cs, "_SR_InvVP", d.InvVP);
			cmd.SetComputeMatrixParam(cs, "_SR_PrevVP", d.PrevVP);
			cmd.SetComputeVectorParam(cs, "_SR_CamPos", d.CamPos);
			cmd.SetComputeFloatParam(cs, "_SR_Near", d.Near);
			cmd.SetComputeFloatParam(cs, "_SR_MaxSteps", d.Steps);
			cmd.SetComputeFloatParam(cs, "_SR_MaxLevel", d.HiZMips - 1);
			cmd.SetComputeFloatParam(cs, "_SR_MaxDistance", d.MaxDist);
			cmd.SetComputeFloatParam(cs, "_SR_Thickness", d.Thickness);
			cmd.SetComputeFloatParam(cs, "_SR_BrdfBias", d.Bias);
			cmd.SetComputeFloatParam(cs, "_SR_MaxRoughness", d.MaxRough);
			cmd.SetComputeFloatParam(cs, "_SR_EdgeFade", d.Edge);
			cmd.SetComputeFloatParam(cs, "_SR_ColorMips", d.ColorMips);
			cmd.SetComputeFloatParam(cs, "_SR_MipDepth", d.MipDepth);
			cmd.SetComputeFloatParam(cs, "_SR_PixelsPerMeter", d.Ppm);
			cmd.SetComputeFloatParam(cs, "_SR_Frame", d.Frame);
			var blueNoise = BlueNoise;
			var fastNoise = FilterAdaptedNoise;
			var noiseType = d.Noise;
			if (noiseType == StochasticReflectionsNoise.FilterAdapted && fastNoise == null) noiseType = StochasticReflectionsNoise.BlueNoise;
			if (noiseType == StochasticReflectionsNoise.BlueNoise && blueNoise == null) noiseType = StochasticReflectionsNoise.InterleavedGradient;
			cmd.SetComputeFloatParam(cs, "_SR_NoiseType", (float)noiseType);
			cmd.SetComputeVectorParam(cs, "_SR_RayJitter", d.RayJitter);
			cmd.SetComputeFloatParam(cs, "_SR_HistValid", d.HistValid);
			cmd.SetComputeFloatParam(cs, "_SR_ResponseMin", d.RespMin);
			cmd.SetComputeFloatParam(cs, "_SR_ResponseMax", d.RespMax);
			cmd.SetComputeFloatParam(cs, "_SR_ClipSigma", d.Clip);
			cmd.SetComputeFloatParam(cs, "_SR_ReuseRays", d.ReuseRays);
			cmd.SetComputeFloatParam(cs, "_SR_ExtraRays", d.ExtraRays);
			cmd.SetComputeFloatParam(cs, "_SR_ExtraThreshold", d.ExtraThreshold);
			cmd.SetComputeFloatParam(cs, "_SR_DebugExtra", d.DebugExtra);
			var histDepth = d.Temporal ? d.HistDepthPrev : d.Depth;   // _SR_HistValid is 0 without the temporal filter

			// 1. colour pyramid (premultiplied by coverage) and its light depth; from last frame's TAA image where it holds
			cmd.SetComputeTextureParam(cs, kPrep, "_SR_Depth", d.Depth);
			cmd.SetComputeTextureParam(cs, kPrep, "_SR_Color", d.Color);
			cmd.SetComputeFloatParam(cs, "_SR_UsePrevColor", d.UsePrevColor ? 1f : 0f);
			cmd.SetComputeTextureParam(cs, kPrep, "_SR_PrevColor", d.UsePrevColor ? d.PrevColor : d.Color);
			cmd.SetComputeTextureParam(cs, kPrep, "_SR_PrevTransparent", d.UsePrevColor ? d.PrevMask : d.Depth);
			cmd.SetComputeTextureParam(cs, kPrep, "_SR_HistoryDepth", histDepth);
			cmd.SetComputeMatrixParam(cs, "_SR_PrevColorVP", d.PrevColorVP);
			cmd.SetComputeTextureParam(cs, kPrep, "_SR_ColorOut", d.Pyramid, 0);
			cmd.SetComputeTextureParam(cs, kPrep, "_SR_LightZOut", d.LightZ, 0);
			using (new ProfilingScope(cmd, s_Prepare))
			{
				cmd.DispatchCompute(cs, kPrep, G(d.W), G(d.H), 1);
				// each level from the one above, 1-3-3-1 (a 2x2 box made thin lines pulse as they crossed its blocks)
				for (var level = 1; level < d.ColorMips; level++)
				{
					int sw = Mathf.Max(1, d.W >> (level - 1)), sh = Mathf.Max(1, d.H >> (level - 1));
					int dw = Mathf.Max(1, d.W >> level), dh = Mathf.Max(1, d.H >> level);
					cmd.SetComputeVectorParam(cs, "_SR_DownSize", new Vector4(dw, dh, sw, sh));
					cmd.SetComputeTextureParam(cs, kDown, "_SR_DownSrc", d.Pyramid, level - 1);
					cmd.SetComputeTextureParam(cs, kDown, "_SR_DownDst", d.Pyramid, level);
					cmd.SetComputeTextureParam(cs, kDown, "_SR_DownSrcZ", d.LightZ, level - 1);
					cmd.SetComputeTextureParam(cs, kDown, "_SR_DownDstZ", d.LightZ, level);
					cmd.DispatchCompute(cs, kDown, G(dw), G(dh), 1);
				}
			}

			// 2. rays
			cmd.SetComputeTextureParam(cs, kRay, "_SR_Depth", d.Depth);
			cmd.SetComputeTextureParam(cs, kRay, "_SR_Normals", d.Normals);
			cmd.SetComputeTextureParam(cs, kRay, "_SR_Spec", d.Spec);
			cmd.SetComputeTextureParam(cs, kRay, "_SR_HiZ", d.HiZ);
			cmd.SetComputeTextureParam(cs, kRay, "_SR_RaysOut", d.Rays);
			cmd.SetComputeTextureParam(cs, kRay, "_SR_RaysExtraOut", d.RaysExtra);
			cmd.SetComputeTextureParam(cs, kRay, "_SR_HistoryDepth", histDepth);
			cmd.SetComputeTextureParam(cs, kRay, "_SR_BlueNoise", blueNoise != null ? blueNoise : Texture2D.blackTexture);
			cmd.SetComputeTextureParam(cs, kRay, "_SR_FastNoise", fastNoise != null ? fastNoise : Texture2D.blackTexture);
			using (new ProfilingScope(cmd, s_Raycast)) cmd.DispatchCompute(cs, kRay, G(d.Rw), G(d.Rh), 1);

			// 3. resolve
			cmd.SetComputeTextureParam(cs, kRes, "_SR_Depth", d.Depth);
			cmd.SetComputeTextureParam(cs, kRes, "_SR_Normals", d.Normals);
			cmd.SetComputeTextureParam(cs, kRes, "_SR_Spec", d.Spec);
			cmd.SetComputeTextureParam(cs, kRes, "_SR_Rays", d.Rays);
			cmd.SetComputeTextureParam(cs, kRes, "_SR_RaysExtra", d.RaysExtra);
			cmd.SetComputeTextureParam(cs, kRes, "_SR_HistoryDepth", histDepth);
			cmd.SetComputeTextureParam(cs, kRes, "_SR_HistDist", d.Temporal ? d.HistDistPrev : d.Depth);
			cmd.SetComputeTextureParam(cs, kRes, "_SR_ColorPyramid", d.Pyramid);
			cmd.SetComputeTextureParam(cs, kRes, "_SR_LightZ", d.LightZ);
			cmd.SetComputeTextureParam(cs, kRes, "_SR_ResolveOut", d.Resolve);
			cmd.SetComputeTextureParam(cs, kRes, "_SR_ResolveDistOut", d.ResolveDist);
			using (new ProfilingScope(cmd, s_Resolve)) cmd.DispatchCompute(cs, kRes, G(d.Sw), G(d.Sh), 1);

			// 4. temporal
			var src = d.Resolve;
			if (d.Temporal)
			{
				cmd.SetComputeTextureParam(cs, kTmp, "_SR_Depth", d.Depth);
				cmd.SetComputeTextureParam(cs, kTmp, "_SR_Resolve", d.Resolve);
				cmd.SetComputeTextureParam(cs, kTmp, "_SR_ResolveDist", d.ResolveDist);
				cmd.SetComputeTextureParam(cs, kTmp, "_SR_History", d.HistPrev);
				cmd.SetComputeTextureParam(cs, kTmp, "_SR_HistoryDepth", d.HistDepthPrev);
				cmd.SetComputeTextureParam(cs, kTmp, "_SR_TemporalOut", d.HistCur);
				cmd.SetComputeTextureParam(cs, kTmp, "_SR_DepthOut", d.HistDepthCur);
				cmd.SetComputeTextureParam(cs, kTmp, "_SR_HistDist", d.HistDistPrev);
				cmd.SetComputeTextureParam(cs, kTmp, "_SR_HistDistOut", d.HistDistCur);
				using (new ProfilingScope(cmd, s_Temporal)) cmd.DispatchCompute(cs, kTmp, G(d.Sw), G(d.Sh), 1);
				src = d.HistCur;
			}

			// 5. median
			if (d.UseMedian)
			{
				cmd.SetComputeTextureParam(cs, kMed, "_SR_BlurIn", src);
				cmd.SetComputeTextureParam(cs, kMed, "_SR_BlurOut", d.Median);
				using (new ProfilingScope(cmd, s_Median)) cmd.DispatchCompute(cs, kMed, G(d.Sw), G(d.Sh), 1);
				src = d.Median;
			}

			// 6. edge-aware spatial filter, radius by roughness
			if (d.UseSpatial)
			{
				cmd.SetComputeFloatParam(cs, "_SR_BlurRadius", d.BlurRadius);
				cmd.SetComputeFloatParam(cs, "_SR_SoftEdge", d.SoftEdge);
				cmd.SetComputeTextureParam(cs, kSpa, "_SR_Depth", d.Depth);
				cmd.SetComputeTextureParam(cs, kSpa, "_SR_Normals", d.Normals);
				cmd.SetComputeTextureParam(cs, kSpa, "_SR_Spec", d.Spec);
				cmd.SetComputeTextureParam(cs, kSpa, "_SR_HistoryDepth", histDepth);   // the ExtraRays debug view
				cmd.SetComputeTextureParam(cs, kSpa, "_SR_BlurIn", src);
				cmd.SetComputeTextureParam(cs, kSpa, "_SR_BlurOut", d.Spatial);
				using (new ProfilingScope(cmd, s_Spatial)) cmd.DispatchCompute(cs, kSpa, G(d.Sw), G(d.Sh), 1);
			}
		}
	}
}
