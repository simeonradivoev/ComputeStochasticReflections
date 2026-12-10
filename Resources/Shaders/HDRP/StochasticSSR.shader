// Composite of StochasticReflectionsPass (HDRP). HDRP has no separable reflection buffer, so the traced reflection is added
// on top of what HDRP already lit:  colour += envBRDF * ssr.rgb, where ssr (premultiplied, a = hit share) comes from the
// shared compute. HDRP's own reflection probes and sky stay under it: where rays hit, both show (turn HDRP's SSR off,
// lower the intensity if the probes double up). Reads only the pass's own copies (exact camera size), by pixel.
Shader "Hidden/Stochastic SSR (HDRP)"
{
	HLSLINCLUDE
	#pragma target 4.5
	#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Common.hlsl"

	Texture2D<float>  _SRC_Depth;
	Texture2D<float4> _SRC_Normals;
	Texture2D<float4> _SRC_Spec;
	Texture2D<float4> _SRC_Color;
	Texture2D<float4> _SRC_Result;          // resolve res, premultiplied (a = hit share)
	SamplerState sampler_LinearClamp;

	float4 _SRC_ScreenSize;                 // w, h, 1/w, 1/h
	float4 _SRC_ResultSize;
	float4 _SRC_ZParams;                    // eye depth = 1 / (z * raw + w)
	float4x4 _SRC_InvVP;
	float3 _SRC_CamPos;
	float  _SRC_Intensity;
	float  _SRC_MaxRoughness;
	float  _SRC_Debug;                      // 0 none, 1 reflections, 2 hit share, 3 fallback, 4 extra rays

	struct Attributes { uint vertexID : SV_VertexID; };
	struct Varyings { float4 positionCS : SV_POSITION; };

	Varyings Vert(Attributes input)
	{
		Varyings o;
		o.positionCS = GetFullScreenTriangleVertexPosition(input.vertexID);
		return o;
	}

	float Lin(float raw) { return 1.0 / (_SRC_ZParams.z * raw + _SRC_ZParams.w); }

	bool IsSky(float raw)
	{
	#if UNITY_REVERSED_Z
		return raw <= 1e-7;
	#else
		return raw >= 1.0 - 1e-7;
	#endif
	}

	float3 WorldPos(float2 uv, float raw)
	{
	#if !UNITY_REVERSED_Z
		raw = raw * 2.0 - 1.0;
	#endif
		float4 cs = float4(uv * 2.0 - 1.0, raw, 1.0);
	#if UNITY_UV_STARTS_AT_TOP
		cs.y = -cs.y;
	#endif
		float4 ws = mul(_SRC_InvVP, cs);
		return ws.xyz / ws.w;
	}

	// depth-aware 4-tap upsample of the (possibly half-res) result
	float4 Upsample(float2 uv, float z)
	{
		float2 p = uv * _SRC_ResultSize.xy - 0.5;
		float2 base = floor(p);
		float2 f = p - base;
		float4 acc = 0; float wsum = 0;
		int2 fullMax = (int2)_SRC_ScreenSize.xy - 1;
		[unroll] for (int j = 0; j < 4; j++)
		{
			float2 o = float2(j & 1, j >> 1);
			float2 tuv = (base + o + 0.5) * _SRC_ResultSize.zw;
			float bw = (o.x ? f.x : 1.0 - f.x) * (o.y ? f.y : 1.0 - f.y);
			float zi = Lin(_SRC_Depth[clamp((int2)(tuv * _SRC_ScreenSize.xy), 0, fullMax)]);
			float w = (bw + 1e-3) * exp(-abs(zi - z) / (z * 0.03 + 0.02));
			acc += _SRC_Result.SampleLevel(sampler_LinearClamp, tuv, 0) * w;
			wsum += w;
		}
		return acc / max(wsum, 1e-5);
	}

	// split-sum specular environment BRDF approximation (same as the URP composite)
	float3 EnvBrdf(float4 spec, float3 n, float3 v)
	{
		float smooth = spec.a;
		float pr = 1.0 - smooth;
		float rough = max(pr * pr, 0.002);
		float nv = saturate(dot(n, v));
		float reflectivity = max(spec.r, max(spec.g, spec.b));
		float fresnel = pow(1.0 - nv, 4.0);
		float grazing = saturate(smooth + reflectivity);
		return lerp(spec.rgb, grazing.xxx, fresnel) / (rough * rough + 1.0);
	}

	float4 FragComposite(Varyings input) : SV_Target
	{
		int2 px = (int2)input.positionCS.xy;
		float2 uv = (px + 0.5) * _SRC_ScreenSize.zw;
		float4 src = _SRC_Color[px];
		float raw = _SRC_Depth[px];
		bool debug = _SRC_Debug > 0.5;
		if (IsSky(raw)) return debug && _SRC_Debug < 2.5 ? float4(0, 0, 0, 1) : src;
		float z = Lin(raw);
		float3 n = _SRC_Normals[px].xyz;
		n = dot(n, n) > 1e-4 ? normalize(n) : float3(0, 1, 0);
		float3 v = normalize(_SRC_CamPos - WorldPos(uv, raw));
		float4 spec = _SRC_Spec[px];
		float pr = 1.0 - spec.a;

		// traced surfaces fade out over the last 0.1 of roughness
		float traced = saturate((_SRC_MaxRoughness - pr) / 0.1) * _SRC_Intensity;
		float4 ssr = traced > 0.0 ? Upsample(uv, z) * traced : 0.0;

		if (_SRC_Debug > 3.5) return float4(ssr.rgb, 1);   // extra rays (the spatial pass drew them)
		if (_SRC_Debug > 2.5) return src;
		if (_SRC_Debug > 1.5) return float4(ssr.aaa, 1);
		if (debug) return float4(ssr.rgb, 1);
		float3 o = src.rgb + EnvBrdf(spec, n, v) * ssr.rgb;
		return float4(o.r >= 0.0 ? min(o.r, 6e4) : 0.0, o.g >= 0.0 ? min(o.g, 6e4) : 0.0, o.b >= 0.0 ? min(o.b, 6e4) : 0.0, src.a);
	}
	ENDHLSL

	SubShader
	{
		ZTest Always Cull Off ZWrite Off Blend Off

		Pass
		{
			Name "COMBINE"
			HLSLPROGRAM
			#pragma vertex Vert
			#pragma fragment FragComposite
			ENDHLSL
		}
	}

	Fallback Off
}
