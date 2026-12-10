// Composite of StochasticReflectionsFeature (URP). URP Lit has already added each surface's reflection-probe reflection
// (envBRDF * probe). Where the screen-space rays hit, that share of the lobe is swapped for what they saw:
//     colour += envBRDF * (ssr.rgb - ssr.a * probe), fogged.
// ssr (StochasticReflections.compute) is premultiplied: a = the share of the reflection lobe that hit something on
// screen. The probe is sampled the way URP Lit does (GlossyEnvironmentReflection: Forward+ probe atlas, blending
// and box projection), so misses keep exactly the reflection the material already had. With screen-space AO on, URP
// Lit scaled that probe reflection by the AO, so the probe term here is scaled the same way.
Shader "Hidden/StochasticReflections/URP/Composite"
{

    SubShader
    {
        PackageRequirements { "com.unity.render-pipelines.universal" }
        Tags { "RenderPipeline" = "UniversalPipeline" }
        ZWrite Off ZTest Always Cull Off Blend Off

        HLSLINCLUDE
        #pragma multi_compile_fragment _ _REFLECTION_PROBE_BLENDING
        #pragma multi_compile_fragment _ _REFLECTION_PROBE_BOX_PROJECTION
        #pragma multi_compile_fragment _ _REFLECTION_PROBE_ATLAS
        #pragma multi_compile _ _CLUSTER_LIGHT_LOOP
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
        #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"

        TEXTURE2D(_SR_Depth);
        TEXTURE2D(_SR_Normals);
        TEXTURE2D(_SR_Spec);
        TEXTURE2D(_SR_Result);         // resolve res, premultiplied (a = hit share)
        TEXTURE2D(_SR_AO);             // URP screen-space AO visibility (white when off)
        SamplerState sr_point_clamp_sampler;

        float4 _SR_ResultSize;         // w, h, 1/w, 1/h
        float4x4 _SR_InvVP;
        float3 _SR_CamPos;
        float  _SR_Intensity;
        float  _SR_MaxRoughness;
        float  _SR_AOOn;
        float  _SR_Debug;              // 0 none, 1 reflections, 2 hit share, 3 probes, 4 extra rays
        float4 _SR_Fog;                // mode (0 off, 1 linear, 2 exp, 3 exp2), density, start, end

        float RawDepth(float2 uv) { return SAMPLE_TEXTURE2D_LOD(_SR_Depth, sr_point_clamp_sampler, uv, 0).r; }

        bool IsSky(float d)
        {
            #if UNITY_REVERSED_Z
            return d <= 1e-7;
            #else
            return d >= 1.0 - 1e-7;
            #endif
        }

        float3 WorldPos(float2 uv, float d)
        {
            #if !UNITY_REVERSED_Z
            d = d * 2.0 - 1.0;
            #endif
            float4 cs = float4(uv * 2.0 - 1.0, d, 1.0);
            #if UNITY_UV_STARTS_AT_TOP
            cs.y = -cs.y;
            #endif
            float4 ws = mul(_SR_InvVP, cs);
            return ws.xyz / ws.w;
        }

        float3 Normal(float2 uv)
        {
            float3 n = SAMPLE_TEXTURE2D_LOD(_SR_Normals, sr_point_clamp_sampler, uv, 0).xyz;
            return dot(n, n) > 1e-4 ? normalize(n) : float3(0, 1, 0);
        }

        // depth-aware 4-tap upsample of a lower-resolution screen texture
        float4 Upsample(TEXTURE2D_PARAM(tex, smp), float4 size, float2 uv, float z)
        {
            float2 p = uv * size.xy - 0.5;
            float2 base = floor(p);
            float2 f = p - base;
            float4 acc = 0; float wsum = 0;
            [unroll] for (int j = 0; j < 4; j++)
            {
                float2 o = float2(j & 1, j >> 1);
                float2 tuv = (base + o + 0.5) * size.zw;
                float bw = (o.x ? f.x : 1.0 - f.x) * (o.y ? f.y : 1.0 - f.y);
                float zi = LinearEyeDepth(RawDepth(tuv), _ZBufferParams);
                float w = (bw + 1e-3) * exp(-abs(zi - z) / (z * 0.03 + 0.02));
                acc += SAMPLE_TEXTURE2D_LOD(tex, smp, tuv, 0) * w;
                wsum += w;
            }
            return acc / max(wsum, 1e-5);
        }

        // envBRDF as URP Lit computes it (EnvironmentBRDFSpecular)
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

        float FogFactor(float z)
        {
            if (_SR_Fog.x < 0.5) return 1.0;
            if (_SR_Fog.x < 1.5) return saturate((_SR_Fog.w - z) / max(1e-3, _SR_Fog.w - _SR_Fog.z));
            float k = _SR_Fog.y * z;
            return _SR_Fog.x < 2.5 ? exp(-k) : exp(-k * k);
        }

        float4 FragComposite(Varyings input) : SV_Target
        {
            float2 uv = input.texcoord;
            float4 src = SAMPLE_TEXTURE2D_LOD(_BlitTexture, sampler_PointClamp, uv, 0);
            float d = RawDepth(uv);
            bool debug = _SR_Debug > 0.5;
            if (IsSky(d)) return debug ? float4(0, 0, 0, 1) : src;
            float z = LinearEyeDepth(d, _ZBufferParams);

            float3 n = Normal(uv);
            float3 pos = WorldPos(uv, d);
            float3 v = normalize(_SR_CamPos - pos);
            float4 spec = SAMPLE_TEXTURE2D_LOD(_SR_Spec, sr_point_clamp_sampler, uv, 0);
            float pr = 1.0 - spec.a;

            float3 probe = GlossyEnvironmentReflection(reflect(-v, n), pos, pr, 1.0, uv);
            if (_SR_AOOn > 0.5) probe *= SAMPLE_TEXTURE2D_LOD(_SR_AO, sr_point_clamp_sampler, uv, 0).r;   // as URP Lit did

            // traced surfaces fade into probe-only over the last 0.1 of roughness
            float traced = saturate((_SR_MaxRoughness - pr) / 0.1) * _SR_Intensity;
            float4 ssr = traced > 0.0 ? Upsample(TEXTURE2D_ARGS(_SR_Result, sr_point_clamp_sampler), _SR_ResultSize, uv, z) * traced : 0.0;

            if (_SR_Debug > 3.5) return float4(ssr.rgb, 1);  // extra rays (the spatial pass drew them)
            if (_SR_Debug > 2.5) return float4(probe, 1);
            if (_SR_Debug > 1.5) return float4(ssr.aaa, 1);
            if (debug) return float4(ssr.rgb + (1.0 - saturate(ssr.a)) * probe, 1);
            float3 add = EnvBrdf(spec, n, v) * (ssr.rgb - saturate(ssr.a) * probe) * FogFactor(z);
            float3 o = src.rgb + add;   // NaN / infinity / over-subtraction -> 0
            return float4(o.r >= 0.0 ? min(o.r, 6e4) : 0.0, o.g >= 0.0 ? min(o.g, 6e4) : 0.0, o.b >= 0.0 ? min(o.b, 6e4) : 0.0, src.a);
        }
        ENDHLSL

        Pass
        {
            Name "StochasticReflections Composite"
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragComposite
            ENDHLSL
        }
    }
}
