#if SR_URP
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.RenderGraphModule.Util;
using UnityEngine.Rendering.Universal;

namespace Trive.Rendering
{
	/// <summary>
	/// Stochastic screen-space reflections for URP (Render Graph) as a renderer feature after the opaques. The compute
	/// (<see cref="StochasticReflectionsCompute"/>) marches GGX-sampled rays through a Hi-Z pyramid, resolves them with a
	/// ratio estimator that reuses neighbours' rays, accumulates at the reflection's virtual image and filters. The composite
	/// (<c>Resources/Shaders/URP/StochasticReflectionsURP.shader</c>) swaps the hit share of each surface's reflection-probe
	/// reflection, which URP Lit already applied, for what the rays saw; misses keep the probes. Specular F0 / smoothness come
	/// from an override pass (<c>StochasticScreenSpecURP.shader</c>) that reads each renderer's own URP Lit material, so the
	/// composite must see the same F0 / smoothness / normal the colour pass shaded with.
	/// </summary>
	public class StochasticReflectionsFeature : ScriptableRendererFeature
	{
		[SerializeField] StochasticReflectionsSettings _settings = new StochasticReflectionsSettings();
		[SerializeField] ComputeShader _compute;
		[SerializeField] Shader _compositeShader;
		[SerializeField] Shader _screenSpecShader;
		[SerializeField] Shader _transparentMaskShader;

		public StochasticReflectionsSettings Config => _settings;

		/// <summary>Whether the last Game-camera frame reflected TAA's previous image (<see cref="StochasticReflectionsSettings.previousFrameColor"/>).</summary>
		public bool UsedPreviousFrameColor { get; private set; }

		readonly StochasticReflectionsHistories _history = new StochasticReflectionsHistories();
		Material _material;
		SSRPass _pass;
		TransparentMaskPass _maskPass;

		public override void Create()
		{
			if (_compute == null) _compute = Resources.Load<ComputeShader>(StochasticReflectionsCompute.ComputePath);
			if (_compositeShader == null) _compositeShader = Resources.Load<Shader>("Shaders/URP/StochasticReflectionsURP");
			if (_screenSpecShader == null) _screenSpecShader = Resources.Load<Shader>("Shaders/URP/StochasticScreenSpecURP");
			if (_transparentMaskShader == null) _transparentMaskShader = Resources.Load<Shader>("Shaders/URP/StochasticTransparentMaskURP");
			if (_material != null) CoreUtils.Destroy(_material);
			_material = _compositeShader != null ? CoreUtils.CreateEngineMaterial(_compositeShader) : null;
			// after the opaques and the copy of depth/normals, before the skybox and transparents
			_pass = new SSRPass(this) { renderPassEvent = RenderPassEvent.AfterRenderingOpaques + 1 };
			// after the transparents: where they covered the opaques, for next frame's colour pyramid
			_maskPass = new TransparentMaskPass(this) { renderPassEvent = RenderPassEvent.AfterRenderingTransparents };
		}

		protected override void Dispose(bool disposing)
		{
			_history.Release();
			if (_material != null) CoreUtils.Destroy(_material);
			_material = null;
		}

		bool Supported => _material != null && _compute != null && _screenSpecShader != null && _transparentMaskShader != null
		                  && SystemInfo.supportsComputeShaders;

		bool WantsCamera(Camera cam) =>
			_settings.quality != StochasticReflectionsQuality.Off &&
			(cam.cameraType == CameraType.Game || (_settings.sceneView && cam.cameraType == CameraType.SceneView));

		public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
		{
			if (!Supported || !WantsCamera(renderingData.cameraData.camera)) return;
			_pass.ConfigureInput(ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Normal);
			renderer.EnqueuePass(_pass);
			if (_settings.previousFrameColor) renderer.EnqueuePass(_maskPass);
		}

		// here, not on the feature: a ScriptableObject's static initializer may not call Shader.TagToID
		static class Tags
		{
			internal static readonly ShaderTagId[] Forward =
			{
				new ShaderTagId("UniversalForward"), new ShaderTagId("UniversalForwardOnly"), new ShaderTagId("SRPDefaultUnlit"),
			};
		}

		// The GPU Resident Drawer's batches: Unity ignores override shaders there (and warns per draw), so they are left out.
		// Those objects get no spec (smoothness 0: no rays) and no transparent mask.
		const uint NoResidentDrawer = ~BatchLayer.InstanceCullingMask;

		static DrawingSettings OverrideDrawing(Camera cam, SortingCriteria sort, Shader shader)
		{
			var ds = new DrawingSettings(Tags.Forward[0], new SortingSettings(cam) { criteria = sort })
			{
				overrideShader = shader,
				overrideShaderPassIndex = 0,
				perObjectData = PerObjectData.None,
				enableInstancing = false,
			};
			for (var i = 1; i < Tags.Forward.Length; i++) ds.SetShaderPassName(i, Tags.Forward[i]);
			return ds;
		}

		// ------------------------------------------------------------------------------------------ passes
		sealed class DrawData { public RendererListHandle List; }

		/// <summary>
		/// Draws every transparent's coverage in front of the opaque depth into this camera's
		/// <see cref="StochasticReflectionsHistory.TransparentMask"/>. Next frame the colour pyramid uses that frame's own
		/// opaque colour there instead of TAA's image, which has the transparents baked onto the surfaces behind them.
		/// </summary>
		sealed class TransparentMaskPass : ScriptableRenderPass
		{
			readonly StochasticReflectionsFeature _f;

			public TransparentMaskPass(StochasticReflectionsFeature f)
			{
				_f = f;
				profilingSampler = new ProfilingSampler("Stochastic SSR Transparent Mask");
			}

			public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
			{
				var cameraData = frameData.Get<UniversalCameraData>();
				var resources = frameData.Get<UniversalResourceData>();
				var renderingData = frameData.Get<UniversalRenderingData>();
				var cam = cameraData.camera;
				if (resources.isActiveTargetBackBuffer) return;
				var colorDesc = renderGraph.GetTextureDesc(resources.activeColorTexture);
				int w = colorDesc.width, h = colorDesc.height;
				if (w < 16 || h < 16) return;

				// drawn at the depth attachment's MSAA sample count, then resolved into the history by the copy
				var mask = renderGraph.CreateTexture(new TextureDesc(w, h)
				{
					format = GraphicsFormat.R8_UNorm, name = "_SSR_TransparentMaskDraw",
					clearBuffer = true, clearColor = Color.clear, filterMode = FilterMode.Point,
					msaaSamples = renderGraph.GetTextureDesc(resources.activeDepthTexture).msaaSamples,
				});
				using (var builder = renderGraph.AddRasterRenderPass<DrawData>("Stochastic SSR Transparent Mask", out var d))
				{
					d.List = renderGraph.CreateRendererList(new RendererListParams(renderingData.cullResults,
						OverrideDrawing(cam, SortingCriteria.CommonTransparent, _f._transparentMaskShader),
						new FilteringSettings(RenderQueueRange.transparent, cam.cullingMask) { batchLayerMask = NoResidentDrawer }));
					builder.UseRendererList(d.List);
					builder.SetRenderAttachment(mask, 0);
					builder.SetRenderAttachmentDepth(resources.activeDepthTexture, AccessFlags.Read);
					builder.SetRenderFunc(static (DrawData data, RasterGraphContext ctx) => ctx.cmd.DrawRendererList(data.List));
				}

				var hist = _f._history.Get(cam);
				hist.EnsureMask(w, h);
				renderGraph.AddBlitPass(mask, renderGraph.ImportTexture(hist.TransparentMask), Vector2.one, Vector2.zero,
					filterMode: RenderGraphUtils.BlitFilterMode.ClampNearest, passName: "Stochastic SSR Transparent Mask Copy");
				hist.MaskFrame = Time.frameCount;
			}
		}

		sealed class TraceData
		{
			public ComputeShader Cs;
			public readonly StochasticReflectionsFrame Frame = new StochasticReflectionsFrame();
			public TextureHandle Depth, Normals, Spec, Color, HiZ, Pyramid, LightZ, Rays, RaysExtra, Resolve, ResolveDist, Median, Spatial,
				HistPrev, HistDepthPrev, HistCur, HistDepthCur, HistDistPrev, HistDistCur, PrevColor, PrevMask;
		}

		sealed class CompositeData
		{
			public Material Mat;
			public TextureHandle Src, Depth, Normals, Spec, Result, Ao;
			public bool HasAo;
			public Vector4 ResultSize, CamPos, Fog;
			public Matrix4x4 InvVP;
			public float Intensity, MaxRough, Debug;
		}

		sealed class SSRPass : ScriptableRenderPass
		{
			readonly StochasticReflectionsFeature _f;

			public SSRPass(StochasticReflectionsFeature f)
			{
				_f = f;
				requiresIntermediateTexture = true;
				profilingSampler = new ProfilingSampler("Stochastic SSR");
			}

			static TextureHandle Uav(RenderGraph rg, int w, int h, GraphicsFormat fmt, string name, bool mips = false, int slices = 0)
			{
				return rg.CreateTexture(new TextureDesc(w, h)
				{
					format = fmt, enableRandomWrite = true, useMipMap = mips, autoGenerateMips = false,
					filterMode = mips ? FilterMode.Trilinear : FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
					name = name, clearBuffer = false,
					dimension = slices > 0 ? TextureDimension.Tex2DArray : TextureDimension.Tex2D, slices = Mathf.Max(1, slices),
				});
			}

			public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
			{
				var cameraData = frameData.Get<UniversalCameraData>();
				var resources = frameData.Get<UniversalResourceData>();
				var renderingData = frameData.Get<UniversalRenderingData>();
				var cam = cameraData.camera;
				var set = _f._settings;
				if (resources.isActiveTargetBackBuffer) return;
				TextureHandle depth = resources.cameraDepthTexture, normals = resources.cameraNormalsTexture;
				if (!depth.IsValid() || !normals.IsValid()) return;
				var colorDesc = renderGraph.GetTextureDesc(resources.activeColorTexture);
				int w = colorDesc.width, h = colorDesc.height;
				if (w < 16 || h < 16) return;

				// ---- specular F0 + smoothness of every opaque, from its own material. Depth-tested against the camera's
				// own depth attachment, so it takes that attachment's MSAA sample count (resolved when the compute reads it).
				TextureHandle spec = renderGraph.CreateTexture(new TextureDesc(w, h)
				{
					format = GraphicsFormat.R8G8B8A8_UNorm, name = "_SSR_ScreenSpec",
					clearBuffer = true, clearColor = Color.clear, filterMode = FilterMode.Point,
					msaaSamples = renderGraph.GetTextureDesc(resources.activeDepthTexture).msaaSamples,
				});
				using (var builder = renderGraph.AddRasterRenderPass<DrawData>("Stochastic SSR Spec", out var d))
				{
					d.List = renderGraph.CreateRendererList(new RendererListParams(renderingData.cullResults,
						OverrideDrawing(cam, cameraData.defaultOpaqueSortFlags, _f._screenSpecShader),
						new FilteringSettings(RenderQueueRange.opaque, cam.cullingMask) { batchLayerMask = NoResidentDrawer }));
					builder.UseRendererList(d.List);
					builder.SetRenderAttachment(spec, 0);
					builder.SetRenderAttachmentDepth(resources.activeDepthTexture, AccessFlags.Read);
					builder.SetRenderFunc(static (DrawData data, RasterGraphContext ctx) => ctx.cmd.DrawRendererList(data.List));
				}

				// ---- Hi-Z, colour pyramid, trace, resolve, temporal, median, spatial
				var proj = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), true);
				var view = cameraData.GetViewMatrix();
				var vp = proj * view;
				var camPos = cameraData.worldSpaceCameraPos;
				var hist = _f._history.Get(cam);
				var screenW = cam.cameraType == CameraType.Game ? Screen.width : cam.pixelWidth;
				TextureHandle final;
				int sw, sh;
				using (var builder = renderGraph.AddUnsafePass<TraceData>("Stochastic SSR Trace", out var d, profilingSampler))
				{
					var f = d.Frame;
					StochasticReflectionsCompute.Setup(f, set, hist, cam, w, h, screenW, proj, view, camPos);
					sw = f.Sw; sh = f.Sh;
					d.Cs = _f._compute;
					d.Depth = depth;
					d.Normals = normals;
					d.Spec = spec;
					d.Color = resources.activeColorTexture;
					d.HiZ = Uav(renderGraph, w, h, StochasticReflectionsCompute.HiZFormat, "_SSR_HiZ", true);
					d.Pyramid = Uav(renderGraph, w, h, StochasticReflectionsCompute.PyramidFormat, "_SSR_ColorPyramid", set.colorMips);
					d.LightZ = Uav(renderGraph, w, h, StochasticReflectionsCompute.LightZFormat, "_SSR_LightZ", set.colorMips);
					d.Rays = Uav(renderGraph, f.Rw, f.Rh, StochasticReflectionsCompute.RaysFormat, "_SSR_Rays");
					d.RaysExtra = Uav(renderGraph, f.Rw, f.Rh, StochasticReflectionsCompute.RaysFormat, "_SSR_RaysExtra", slices: Mathf.Max(1, f.ExtraRays));
					d.Resolve = Uav(renderGraph, sw, sh, StochasticReflectionsCompute.ResolveFormat, "_SSR_Resolve");
					d.ResolveDist = Uav(renderGraph, sw, sh, StochasticReflectionsCompute.DistFormat, "_SSR_ResolveDist");
					d.Median = f.UseMedian ? Uav(renderGraph, sw, sh, StochasticReflectionsCompute.ResolveFormat, "_SSR_Median") : TextureHandle.nullHandle;
					d.Spatial = f.UseSpatial ? Uav(renderGraph, sw, sh, StochasticReflectionsCompute.ResolveFormat, "_SSR_Spatial") : TextureHandle.nullHandle;

					builder.UseTexture(depth);
					builder.UseTexture(normals);
					builder.UseTexture(spec);
					builder.UseTexture(d.Color);
					builder.UseTexture(d.HiZ, AccessFlags.ReadWrite);
					builder.UseTexture(d.Pyramid, AccessFlags.ReadWrite);
					builder.UseTexture(d.LightZ, AccessFlags.ReadWrite);
					builder.UseTexture(d.Rays, AccessFlags.ReadWrite);
					builder.UseTexture(d.RaysExtra, AccessFlags.ReadWrite);
					builder.UseTexture(d.Resolve, AccessFlags.ReadWrite);
					builder.UseTexture(d.ResolveDist, AccessFlags.ReadWrite);
					if (f.UseMedian) builder.UseTexture(d.Median, AccessFlags.ReadWrite);
					if (f.UseSpatial) builder.UseTexture(d.Spatial, AccessFlags.ReadWrite);
					final = d.Resolve;

					if (f.Temporal)
					{
						int prev = hist.Index, cur = hist.Index ^ 1;
						d.HistPrev = renderGraph.ImportTexture(hist.Color[prev]);
						d.HistDepthPrev = renderGraph.ImportTexture(hist.Depth[prev]);
						d.HistCur = renderGraph.ImportTexture(hist.Color[cur]);
						d.HistDepthCur = renderGraph.ImportTexture(hist.Depth[cur]);
						d.HistDistPrev = renderGraph.ImportTexture(hist.Dist[prev]);
						d.HistDistCur = renderGraph.ImportTexture(hist.Dist[cur]);
						builder.UseTexture(d.HistDistPrev);
						builder.UseTexture(d.HistDistCur, AccessFlags.Write);
						builder.UseTexture(d.HistPrev);
						builder.UseTexture(d.HistDepthPrev);
						builder.UseTexture(d.HistCur, AccessFlags.ReadWrite);
						builder.UseTexture(d.HistDepthCur, AccessFlags.Write);
						// TAA's history holds last frame's resolved image only if TAA wrote it last frame (not in a paused or
						// edit-mode repaint, where Time.frameCount stands still); its disocclusion check needs our history depth.
						var taa = set.previousFrameColor ? cameraData.historyManager?.GetHistoryForRead<TaaHistory>() : null;
						var accum = taa?.GetAccumulationTexture();
						// ... and only with last frame's transparent mask: TAA's image has the transparents on top of the surfaces
						f.UsePrevColor = hist.Valid && accum != null && accum.rt != null && taa.GetAccumulationVersion() == Time.frameCount - 1
						                 && hist.TransparentMask != null && hist.MaskFrame == Time.frameCount - 1;
						if (f.UsePrevColor)
						{
							d.PrevColor = renderGraph.ImportTexture(accum);
							d.PrevMask = renderGraph.ImportTexture(hist.TransparentMask);
							builder.UseTexture(d.PrevMask);
							builder.UseTexture(d.PrevColor);
							f.PrevColorVP = hist.PrevVPNoJitter;
						}
						if (cam.cameraType == CameraType.Game) _f.UsedPreviousFrameColor = f.UsePrevColor;

						var vpNoJitter = GL.GetGPUProjectionMatrix(cam.projectionMatrix, true) * view;
						StochasticReflectionsCompute.AdvanceHistory(hist, vp, vpNoJitter, camPos, set.quality);
						final = d.HistCur;
					}
					if (f.UseMedian) final = d.Median;
					if (f.UseSpatial) final = d.Spatial;

					builder.AllowPassCulling(false);
					builder.SetRenderFunc(static (TraceData data, UnsafeGraphContext ctx) =>
					{
						var fr = data.Frame;
						fr.Depth = data.Depth; fr.Normals = data.Normals; fr.Spec = data.Spec; fr.Color = data.Color;
						fr.HiZ = data.HiZ; fr.Pyramid = data.Pyramid; fr.LightZ = data.LightZ; fr.Rays = data.Rays; fr.RaysExtra = data.RaysExtra;
						fr.Resolve = data.Resolve; fr.ResolveDist = data.ResolveDist;
						if (fr.UseMedian) fr.Median = data.Median;
						if (fr.UseSpatial) fr.Spatial = data.Spatial;
						if (fr.Temporal)
						{
							fr.HistPrev = data.HistPrev; fr.HistDepthPrev = data.HistDepthPrev; fr.HistCur = data.HistCur;
							fr.HistDepthCur = data.HistDepthCur; fr.HistDistPrev = data.HistDistPrev; fr.HistDistCur = data.HistDistCur;
						}
						if (fr.UsePrevColor) { fr.PrevColor = data.PrevColor; fr.PrevMask = data.PrevMask; }
						StochasticReflectionsCompute.Dispatch(CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd), data.Cs, fr);
					});
				}

				// ---- composite into a new colour target
				var dstDesc = colorDesc;
				dstDesc.clearBuffer = false;
				dstDesc.name = "_SSR_Color";
				TextureHandle dst = renderGraph.CreateTexture(dstDesc);
				using (var builder = renderGraph.AddRasterRenderPass<CompositeData>("Stochastic SSR Composite", out var d, profilingSampler))
				{
					d.Mat = _f._material;
					d.Src = resources.activeColorTexture;
					d.Depth = depth;
					d.Normals = normals;
					d.Spec = spec;
					d.Result = final;
					d.ResultSize = new Vector4(sw, sh, 1f / sw, 1f / sh);
					d.InvVP = vp.inverse;
					d.CamPos = camPos;
					d.Intensity = set.intensity;
					d.MaxRough = set.maxRoughness;
					d.Debug = StochasticReflectionsDebug.Composite(set.debugView);
					d.Fog = Vector4.zero;
					if (RenderSettings.fog)
					{
						d.Fog = new Vector4(RenderSettings.fogMode == FogMode.Linear ? 1 : RenderSettings.fogMode == FogMode.Exponential ? 2 : 3,
							RenderSettings.fogDensity, RenderSettings.fogStartDistance, RenderSettings.fogEndDistance);
					}
					builder.UseTexture(d.Src);
					builder.UseTexture(depth);
					builder.UseTexture(normals);
					builder.UseTexture(spec);
					builder.UseTexture(final);
					// URP's screen-space AO: URP Lit scaled its probe reflection by it, so the composite scales its probe term to match
					d.HasAo = resources.ssaoTexture.IsValid();
					if (d.HasAo)
					{
						d.Ao = resources.ssaoTexture;
						builder.UseTexture(d.Ao);
					}
					builder.SetRenderAttachment(dst, 0);
					builder.SetRenderFunc(static (CompositeData data, RasterGraphContext ctx) => Composite(data, ctx.cmd));
				}
				resources.cameraColor = dst;
			}

			static void Composite(CompositeData d, RasterCommandBuffer cmd)
			{
				var m = d.Mat;
				m.SetTexture("_SR_Depth", d.Depth);
				m.SetTexture("_SR_Normals", d.Normals);
				m.SetTexture("_SR_Spec", d.Spec);
				m.SetTexture("_SR_Result", d.Result);
				if (d.HasAo) m.SetTexture("_SR_AO", d.Ao);
				else m.SetTexture("_SR_AO", Texture2D.whiteTexture);
				m.SetFloat("_SR_AOOn", d.HasAo ? 1f : 0f);
				m.SetVector("_SR_ResultSize", d.ResultSize);
				m.SetMatrix("_SR_InvVP", d.InvVP);
				m.SetVector("_SR_CamPos", d.CamPos);
				m.SetFloat("_SR_Intensity", d.Intensity);
				m.SetFloat("_SR_MaxRoughness", d.MaxRough);
				m.SetFloat("_SR_Debug", d.Debug);
				m.SetVector("_SR_Fog", d.Fog);
				Blitter.BlitTexture(cmd, d.Src, new Vector4(1, 1, 0, 0), m, 0);
			}
		}
	}
}
#endif
