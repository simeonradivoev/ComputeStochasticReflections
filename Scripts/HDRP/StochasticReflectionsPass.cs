#if SR_HDRP
using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace Trive.Rendering
{
	/// <summary>
	/// HDRP custom pass that renders the stochastic screen space reflections. Inject it at
	/// <see cref="CustomPassInjectionPoint.BeforeTransparent"/> on cameras that render the deferred lit shader mode (it reads
	/// HDRP's normal buffer) without MSAA.
	///
	/// <c>StochasticReflectionsHDRP.compute</c> turns HDRP's buffers into the plain inputs of the shared compute
	/// (<see cref="StochasticReflectionsCompute"/>, the same kernels as the URP feature): raw depth, world normals, specular
	/// F0 (from each material with <c>StochasticSpecHDRP.shader</c>, or 0.04) + smoothness, and a colour copy. The composite
	/// (<c>StochasticSSR.shader</c>) adds the reflection on top of HDRP's lighting: HDRP has no separable reflection buffer,
	/// so its probes are not swapped out where the rays hit (the URP version does that).
	/// </summary>
	[Serializable]
	public sealed class StochasticReflectionsPass : CustomPass
	{
		ComputeShader m_Compute;
		ComputeShader m_Decode;
		Shader m_SpecShader;
		Shader m_MaskShader;
		Material m_Material;
		int m_DecodeKernel;
		int m_CopyKernel;
		LocalKeyword m_ArrayKeyword;
		bool m_Initialized;

		RTHandle m_Depth, m_Normals, m_Spec, m_Color, m_SpecDraw, m_PrevColor, m_MaskDraw;
		RTHandle m_HiZ, m_Pyramid, m_LightZ, m_Rays, m_RaysExtra, m_Resolve, m_ResolveDist, m_Median, m_Spatial;

		readonly StochasticReflectionsHistories m_History = new StochasticReflectionsHistories();
		readonly StochasticReflectionsSettings m_Settings = new StochasticReflectionsSettings();
		readonly StochasticReflectionsFrame m_Frame = new StochasticReflectionsFrame();

		/// <summary>Whether the last Game-camera frame reflected TAA's previous image (<see cref="StochasticReflectionsSettings.previousFrameColor"/>).</summary>
		public bool UsedPreviousFrameColor { get; private set; }

		static readonly ProfilingSampler s_Sampler = new ProfilingSampler("Stochastic Reflections");
		static readonly ProfilingSampler s_Inputs = new ProfilingSampler("SSR Inputs");

		static class IDs
		{
			public static readonly int InDepth = Shader.PropertyToID("_SR_InDepth");
			public static readonly int InNormal = Shader.PropertyToID("_SR_InNormal");
			public static readonly int InColor = Shader.PropertyToID("_SR_InColor");
			public static readonly int InSpec = Shader.PropertyToID("_SR_InSpec");
			public static readonly int DepthOut = Shader.PropertyToID("_SR_DepthOut");
			public static readonly int NormalsOut = Shader.PropertyToID("_SR_NormalsOut");
			public static readonly int SpecOut = Shader.PropertyToID("_SR_SpecOut");
			public static readonly int ColorCopyOut = Shader.PropertyToID("_SR_ColorCopyOut");
			public static readonly int DecodeSize = Shader.PropertyToID("_SR_DecodeSize");
			public static readonly int UseSpecDraw = Shader.PropertyToID("_SR_UseSpecDraw");
			public static readonly int CopyIn = Shader.PropertyToID("_SR_CopyIn");
			public static readonly int CopyOut = Shader.PropertyToID("_SR_CopyOut");

			public static readonly int CDepth = Shader.PropertyToID("_SRC_Depth");
			public static readonly int CNormals = Shader.PropertyToID("_SRC_Normals");
			public static readonly int CSpec = Shader.PropertyToID("_SRC_Spec");
			public static readonly int CColor = Shader.PropertyToID("_SRC_Color");
			public static readonly int CResult = Shader.PropertyToID("_SRC_Result");
			public static readonly int CScreenSize = Shader.PropertyToID("_SRC_ScreenSize");
			public static readonly int CResultSize = Shader.PropertyToID("_SRC_ResultSize");
			public static readonly int CZParams = Shader.PropertyToID("_SRC_ZParams");
			public static readonly int CInvVP = Shader.PropertyToID("_SRC_InvVP");
			public static readonly int CCamPos = Shader.PropertyToID("_SRC_CamPos");
			public static readonly int CIntensity = Shader.PropertyToID("_SRC_Intensity");
			public static readonly int CMaxRoughness = Shader.PropertyToID("_SRC_MaxRoughness");
			public static readonly int CDebug = Shader.PropertyToID("_SRC_Debug");
		}

		// HDRP's opaque passes: GBuffer (deferred Lit), ForwardOnly (forward-only materials), unlit
		static ShaderTagId[] s_Tags;
		// HDRP's transparent passes: Forward (Lit), ForwardOnly (Unlit), unlit
		static ShaderTagId[] s_TransparentTags;

		public StochasticReflectionsPass()
		{
			name = "Stochastic Reflections";
			targetColorBuffer = TargetBuffer.None;
			targetDepthBuffer = TargetBuffer.None;
			clearFlags = ClearFlag.None;
		}

		protected override bool executeInSceneView => true;

		bool Initialize()
		{
			if (m_Initialized) return true;
			m_Compute = Resources.Load<ComputeShader>(StochasticReflectionsCompute.ComputePath);
			m_Decode = Resources.Load<ComputeShader>("Shaders/HDRP/StochasticReflectionsHDRP");
			m_SpecShader = Resources.Load<Shader>("Shaders/HDRP/StochasticSpecHDRP");
			m_MaskShader = Resources.Load<Shader>("Shaders/HDRP/StochasticTransparentMaskHDRP");
			var composite = Resources.Load<Shader>("Shaders/HDRP/StochasticSSR");
			if (m_Compute == null || m_Decode == null || m_SpecShader == null || m_MaskShader == null || composite == null)
			{
				Debug.LogError("Stochastic Reflections: missing resources. Make sure the package was imported completely.");
				return false;
			}
			m_Material = CoreUtils.CreateEngineMaterial(composite);
			m_DecodeKernel = m_Decode.FindKernel("CSDecode");
			m_CopyKernel = m_Decode.FindKernel("CSCopy");
			m_ArrayKeyword = new LocalKeyword(m_Decode, "SR_INPUT_ARRAY");
			s_Tags ??= new[] { new ShaderTagId("GBuffer"), new ShaderTagId("ForwardOnly"), new ShaderTagId("SRPDefaultUnlit") };
			s_TransparentTags ??= new[] { new ShaderTagId("Forward"), new ShaderTagId("ForwardOnly"), new ShaderTagId("SRPDefaultUnlit") };
			m_Initialized = true;
			return true;
		}

		protected override void Execute(CustomPassContext ctx)
		{
			if (!Initialize()) return;
			var hdCamera = ctx.hdCamera;
			var settings = hdCamera.volumeStack?.GetComponent<StochasticReflectionsVolume>();
			if (settings == null || !settings.IsActive()) return;
			if (!SystemInfo.supportsComputeShaders) return;
			// the deferred normal buffer and a single-sample colour buffer
			if (ctx.cameraNormalBuffer == null || hdCamera.msaaEnabled) return;

			var camera = hdCamera.camera;
			settings.CopyTo(m_Settings);
			if (camera.cameraType == CameraType.Preview || camera.cameraType == CameraType.Reflection) return;
			if (camera.cameraType == CameraType.SceneView && !m_Settings.sceneView) return;
			int w = hdCamera.actualWidth, h = hdCamera.actualHeight;
			if (w < 16 || h < 16) return;

			var cmd = ctx.cmd;
			using (new ProfilingScope(cmd, s_Sampler))
			{
				var hist = m_History.Get(camera);
				var proj = hdCamera.mainViewConstants.projMatrix;   // GPU projection with the TAA jitter
				var view = camera.worldToCameraMatrix;              // absolute world space (not HDRP's camera-relative)
				var camPos = camera.transform.position;
				var outputWidth = Mathf.Max(w, camera.pixelWidth);   // the output width dynamic resolution upscales to
				var f = m_Frame;
				StochasticReflectionsCompute.Setup(f, m_Settings, hist, camera, w, h, outputWidth, proj, view, camPos);

				Allocate(f, ctx);
				RenderInputs(ctx, w, h, settings.specularFromMaterials.value);

				f.Depth = m_Depth; f.Normals = m_Normals; f.Spec = m_Spec; f.Color = m_Color;
				f.HiZ = m_HiZ; f.Pyramid = m_Pyramid; f.LightZ = m_LightZ; f.Rays = m_Rays; f.RaysExtra = m_RaysExtra;
				f.Resolve = m_Resolve; f.ResolveDist = m_ResolveDist; f.Median = m_Median; f.Spatial = m_Spatial;
				// Last frame's TAA image: only from a Game camera that rendered with TAA last frame (its history then holds that
				// frame), at the same size, and with last frame's transparent mask (TAA's image has the transparents on top
				// of the surfaces). Sampled through our own history depth for disocclusion, so the temporal pass must run.
				var taa = m_Settings.previousFrameColor && camera.cameraType == CameraType.Game
				          && camera.TryGetComponent<HDAdditionalCameraData>(out var camData)
				          && camData.antialiasing == HDAdditionalCameraData.AntialiasingMode.TemporalAntialiasing;
				var taaHistory = taa ? hdCamera.GetPreviousFrameRT((int)HDCameraFrameHistoryType.TemporalAntialiasing) : null;
				var array = ctx.cameraDepthBuffer.rt.dimension == TextureDimension.Tex2DArray;
				if (f.Temporal)
				{
					int prev = hist.Index, cur = hist.Index ^ 1;
					f.HistPrev = hist.Color[prev]; f.HistDepthPrev = hist.Depth[prev]; f.HistDistPrev = hist.Dist[prev];
					f.HistCur = hist.Color[cur]; f.HistDepthCur = hist.Depth[cur]; f.HistDistCur = hist.Dist[cur];
					var frame = Time.frameCount;
					f.UsePrevColor = hist.Valid && taaHistory != null && hist.TaaFrame == frame - 1
					                 && (taaHistory.rt.dimension == TextureDimension.Tex2DArray) == array
					                 && taaHistory.rt.width >= w && taaHistory.rt.height >= h
					                 && hist.TransparentMask != null && hist.MaskFrame == frame - 1;
					if (f.UsePrevColor)
					{
						Copy(cmd, taaHistory, m_PrevColor, w, h);
						f.PrevColor = m_PrevColor;
						f.PrevMask = hist.TransparentMask;
						f.PrevColorVP = hist.PrevVPNoJitter;
					}
				}
				if (camera.cameraType == CameraType.Game) UsedPreviousFrameColor = f.UsePrevColor;
				StochasticReflectionsCompute.Dispatch(cmd, m_Compute, f);
				var result = StochasticReflectionsCompute.Result(f);
				if (f.Temporal)
				{
					var vpNoJitter = hdCamera.mainViewConstants.nonJitteredProjMatrix * view;
					StochasticReflectionsCompute.AdvanceHistory(hist, f.VP, vpNoJitter, camPos, m_Settings.quality);
					// this frame's transparent coverage, for next frame's TAA image (drawn after the dispatch read last frame's)
					hist.TaaFrame = taa ? Time.frameCount : -1;
					if (taa) DrawTransparentMask(ctx, hist, w, h);
				}

				// composite parameters as globals, recorded in the command buffer (a material's own properties would be
				// overwritten by the next camera before this one executes)
				cmd.SetGlobalTexture(IDs.CDepth, m_Depth);
				cmd.SetGlobalTexture(IDs.CNormals, m_Normals);
				cmd.SetGlobalTexture(IDs.CSpec, m_Spec);
				cmd.SetGlobalTexture(IDs.CColor, m_Color);
				cmd.SetGlobalTexture(IDs.CResult, result);
				cmd.SetGlobalVector(IDs.CScreenSize, new Vector4(w, h, 1f / w, 1f / h));
				cmd.SetGlobalVector(IDs.CResultSize, new Vector4(f.Sw, f.Sh, 1f / f.Sw, 1f / f.Sh));
				cmd.SetGlobalVector(IDs.CZParams, f.ZParams);
				cmd.SetGlobalMatrix(IDs.CInvVP, f.InvVP);
				cmd.SetGlobalVector(IDs.CCamPos, camPos);
				cmd.SetGlobalFloat(IDs.CIntensity, m_Settings.intensity);
				cmd.SetGlobalFloat(IDs.CMaxRoughness, m_Settings.maxRoughness);
				cmd.SetGlobalFloat(IDs.CDebug, StochasticReflectionsDebug.Composite(m_Settings.debugView));
				CoreUtils.DrawFullScreen(cmd, m_Material, ctx.cameraColorBuffer, null, 0);
			}
		}

		/// <summary>Texel-for-texel copy of an HDRP buffer (texture array or 2D, at least w x h) into a plain 2D texture.</summary>
		void Copy(CommandBuffer cmd, RTHandle src, RTHandle dst, int w, int h)
		{
			var k = m_CopyKernel;
			cmd.SetKeyword(m_Decode, m_ArrayKeyword, src.rt.dimension == TextureDimension.Tex2DArray);
			cmd.SetComputeTextureParam(m_Decode, k, IDs.CopyIn, src);
			cmd.SetComputeTextureParam(m_Decode, k, IDs.CopyOut, dst);
			cmd.SetComputeIntParams(m_Decode, IDs.DecodeSize, w, h);
			cmd.DispatchCompute(m_Decode, k, (w + 7) / 8, (h + 7) / 8, 1);
		}

		/// <summary>
		/// Every transparent's coverage in front of the opaque depth, into this camera's
		/// <see cref="StochasticReflectionsHistory.TransparentMask"/>: next frame the colour pyramid uses that frame's own opaque
		/// colour there instead of TAA's image, which has the transparents baked onto the surfaces behind them.
		/// </summary>
		void DrawTransparentMask(CustomPassContext ctx, StochasticReflectionsHistory hist, int w, int h)
		{
			var cmd = ctx.cmd;
			var camera = ctx.hdCamera.camera;
			CoreUtils.SetRenderTarget(cmd, m_MaskDraw, ctx.cameraDepthBuffer, ClearFlag.Color, Color.clear);
			cmd.SetViewport(new Rect(0, 0, w, h));
			var ds = new DrawingSettings(s_TransparentTags[0], new SortingSettings(camera) { criteria = SortingCriteria.CommonTransparent })
			{
				overrideShader = m_MaskShader,
				overrideShaderPassIndex = 0,
				perObjectData = PerObjectData.None,
				enableInstancing = false,
			};
			for (var i = 1; i < s_TransparentTags.Length; i++) ds.SetShaderPassName(i, s_TransparentTags[i]);
			var filter = new FilteringSettings(RenderQueueRange.transparent, camera.cullingMask) { batchLayerMask = ~BatchLayer.InstanceCullingMask };
			var p = new RendererListParams(ctx.cullingResults, ds, filter);
			cmd.DrawRendererList(ctx.renderContext.CreateRendererList(ref p));
			hist.EnsureMask(w, h);
			Copy(cmd, m_MaskDraw, hist.TransparentMask, w, h);
			hist.MaskFrame = Time.frameCount;
		}

		/// <summary>Material F0 (override draw), then depth, normals, F0 + smoothness and colour as plain 2D textures.</summary>
		void RenderInputs(CustomPassContext ctx, int w, int h, bool specFromMaterials)
		{
			var cmd = ctx.cmd;
			using (new ProfilingScope(cmd, s_Inputs))
			{
				if (specFromMaterials)
				{
					CoreUtils.SetRenderTarget(cmd, m_SpecDraw, ctx.cameraDepthBuffer, ClearFlag.Color, Color.clear);
					cmd.SetViewport(new Rect(0, 0, w, h));
					var camera = ctx.hdCamera.camera;
					var ds = new DrawingSettings(s_Tags[0], new SortingSettings(camera) { criteria = SortingCriteria.CommonOpaque })
					{
						overrideShader = m_SpecShader,
						overrideShaderPassIndex = 0,
						perObjectData = PerObjectData.None,
						enableInstancing = false,
					};
					for (var i = 1; i < s_Tags.Length; i++) ds.SetShaderPassName(i, s_Tags[i]);
					// Without the GPU Resident Drawer's batches: Unity ignores override shaders there and would draw them with their
					// own shader into this target. They keep the dielectric F0 0.04 (alpha 0 = not drawn).
					var filter = new FilteringSettings(RenderQueueRange.opaque, camera.cullingMask) { batchLayerMask = ~BatchLayer.InstanceCullingMask };
					var p = new RendererListParams(ctx.cullingResults, ds, filter);
					cmd.DrawRendererList(ctx.renderContext.CreateRendererList(ref p));
				}

				var array = ctx.cameraDepthBuffer.rt.dimension == TextureDimension.Tex2DArray;
				cmd.SetKeyword(m_Decode, m_ArrayKeyword, array);
				var k = m_DecodeKernel;
				cmd.SetComputeTextureParam(m_Decode, k, IDs.InDepth, ctx.cameraDepthBuffer);
				cmd.SetComputeTextureParam(m_Decode, k, IDs.InNormal, ctx.cameraNormalBuffer);
				cmd.SetComputeTextureParam(m_Decode, k, IDs.InColor, ctx.cameraColorBuffer);
				cmd.SetComputeTextureParam(m_Decode, k, IDs.InSpec, specFromMaterials ? m_SpecDraw : ctx.cameraNormalBuffer);
				cmd.SetComputeFloatParam(m_Decode, IDs.UseSpecDraw, specFromMaterials ? 1f : 0f);
				cmd.SetComputeIntParams(m_Decode, IDs.DecodeSize, w, h);
				cmd.SetComputeTextureParam(m_Decode, k, IDs.DepthOut, m_Depth);
				cmd.SetComputeTextureParam(m_Decode, k, IDs.NormalsOut, m_Normals);
				cmd.SetComputeTextureParam(m_Decode, k, IDs.SpecOut, m_Spec);
				cmd.SetComputeTextureParam(m_Decode, k, IDs.ColorCopyOut, m_Color);
				cmd.DispatchCompute(m_Decode, k, (w + 7) / 8, (h + 7) / 8, 1);
			}
		}

		void Allocate(StochasticReflectionsFrame f, CustomPassContext ctx)
		{
			int w = f.W, h = f.H;
			Realloc(ref m_Depth, w, h, GraphicsFormat.R32_SFloat, "SSR_Depth");
			Realloc(ref m_Normals, w, h, GraphicsFormat.R16G16B16A16_SFloat, "SSR_Normals");
			Realloc(ref m_Spec, w, h, GraphicsFormat.R8G8B8A8_UNorm, "SSR_Spec");
			Realloc(ref m_Color, w, h, GraphicsFormat.R16G16B16A16_SFloat, "SSR_Color");
			// drawn with HDRP's depth buffer attached: its size and dimension
			var depthRT = ctx.cameraDepthBuffer.rt;
			Realloc(ref m_SpecDraw, depthRT.width, depthRT.height, GraphicsFormat.R8G8B8A8_UNorm, "SSR_SpecDraw",
				randomWrite: false, dimension: depthRT.dimension, slices: depthRT.volumeDepth);
			if (f.Temporal && m_Settings.previousFrameColor)
			{
				Realloc(ref m_PrevColor, w, h, GraphicsFormat.R16G16B16A16_SFloat, "SSR_PrevColor");
				Realloc(ref m_MaskDraw, depthRT.width, depthRT.height, GraphicsFormat.R8_UNorm, "SSR_TransparentMaskDraw",
					randomWrite: false, dimension: depthRT.dimension, slices: depthRT.volumeDepth);
			}
			Realloc(ref m_HiZ, w, h, StochasticReflectionsCompute.HiZFormat, "SSR_HiZ", mips: true);
			Realloc(ref m_Pyramid, w, h, StochasticReflectionsCompute.PyramidFormat, "SSR_ColorPyramid", mips: f.ColorMips > 1);
			Realloc(ref m_LightZ, w, h, StochasticReflectionsCompute.LightZFormat, "SSR_LightZ", mips: f.ColorMips > 1);
			Realloc(ref m_Rays, f.Rw, f.Rh, StochasticReflectionsCompute.RaysFormat, "SSR_Rays");
			Realloc(ref m_RaysExtra, f.Rw, f.Rh, StochasticReflectionsCompute.RaysFormat, "SSR_RaysExtra",
				dimension: TextureDimension.Tex2DArray, slices: Mathf.Max(1, f.ExtraRays));
			Realloc(ref m_Resolve, f.Sw, f.Sh, StochasticReflectionsCompute.ResolveFormat, "SSR_Resolve", bilinear: true);
			Realloc(ref m_ResolveDist, f.Sw, f.Sh, StochasticReflectionsCompute.DistFormat, "SSR_ResolveDist");
			Realloc(ref m_Median, f.Sw, f.Sh, StochasticReflectionsCompute.ResolveFormat, "SSR_Median", bilinear: true);
			Realloc(ref m_Spatial, f.Sw, f.Sh, StochasticReflectionsCompute.ResolveFormat, "SSR_Spatial", bilinear: true);
		}

		static void Realloc(ref RTHandle handle, int width, int height, GraphicsFormat format, string name, bool mips = false,
			bool randomWrite = true, bool bilinear = false, TextureDimension dimension = TextureDimension.Tex2D, int slices = 1)
		{
			var rt = handle?.rt;
			if (rt != null && rt.width == width && rt.height == height && rt.graphicsFormat == format && rt.useMipMap == mips
			    && rt.dimension == dimension && rt.volumeDepth == slices)
				return;
			handle?.Release();
			handle = RTHandles.Alloc(width, height, slices: slices, dimension: dimension, colorFormat: format,
				filterMode: mips ? FilterMode.Trilinear : bilinear ? FilterMode.Bilinear : FilterMode.Point,
				wrapMode: TextureWrapMode.Clamp, enableRandomWrite: randomWrite, useMipMap: mips, autoGenerateMips: false, name: name);
		}

		protected override void Cleanup()
		{
			foreach (var h in new[] { m_Depth, m_Normals, m_Spec, m_Color, m_SpecDraw, m_PrevColor, m_MaskDraw, m_HiZ, m_Pyramid, m_LightZ, m_Rays, m_RaysExtra,
				         m_Resolve, m_ResolveDist, m_Median, m_Spatial })
				h?.Release();
			m_Depth = m_Normals = m_Spec = m_Color = m_SpecDraw = m_PrevColor = m_MaskDraw = m_HiZ = m_Pyramid = m_LightZ = m_Rays = m_RaysExtra = null;
			m_Resolve = m_ResolveDist = m_Median = m_Spatial = null;
			m_History.Release();
			CoreUtils.Destroy(m_Material);
			m_Material = null;
			m_Initialized = false;
		}
	}
}
#endif
