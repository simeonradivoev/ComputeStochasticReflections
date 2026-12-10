// Override shader for StochasticReflectionsFeature (URP; DrawingSettings.overrideShader, so each renderer keeps its own
// URP Lit material properties and keywords). Writes specular F0 (rgb) and smoothness (a) as URP Lit computes them,
// depth-tested against the camera depth. Materials without these properties come out rough and get no rays.
// A shader that changes its F0 / smoothness / normal in its forward pass (wetness, for example) must make the same change
// here and in its DepthNormals pass, or the composite subtracts the probe reflection of a different surface.
Shader "Hidden/StochasticReflections/URP/ScreenSpec"
{
    SubShader
    {
        PackageRequirements { "com.unity.render-pipelines.universal" }
        Tags { "RenderPipeline" = "UniversalPipeline" }

        Pass
        {
            Name "ScreenSpec"
            Cull Back ZWrite Off ZTest LEqual
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma shader_feature_local _ALPHATEST_ON
            #pragma shader_feature_local _METALLICSPECGLOSSMAP
            #pragma shader_feature_local _SPECGLOSSMAP
            #pragma shader_feature_local _SPECULAR_SETUP
            #pragma shader_feature_local _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_BaseMap);          SAMPLER(sampler_BaseMap);
            TEXTURE2D(_MetallicGlossMap); SAMPLER(sampler_MetallicGlossMap);
            TEXTURE2D(_SpecGlossMap);     SAMPLER(sampler_SpecGlossMap);
            float4 _BaseMap_ST;
            half4 _BaseColor;
            half4 _SpecColor;
            half _Cutoff;
            half _Metallic;
            half _Smoothness;

            struct Attributes { float4 positionOS : POSITION; float2 uv : TEXCOORD0; };
            struct V2F { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; };

            V2F Vert(Attributes v)
            {
                V2F o;
                o.positionCS = TransformObjectToHClip(v.positionOS.xyz);
                o.uv = TRANSFORM_TEX(v.uv, _BaseMap);
                return o;
            }

            half4 Frag(V2F i) : SV_Target
            {
                half4 a = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv) * _BaseColor;
                #if defined(_ALPHATEST_ON)
                clip(a.a - _Cutoff);
                #endif
                half smooth = _Smoothness;
                #if defined(_SPECULAR_SETUP)
                half4 sg = _SpecColor;
                #if defined(_SPECGLOSSMAP)
                sg = SAMPLE_TEXTURE2D(_SpecGlossMap, sampler_SpecGlossMap, i.uv);
                smooth = sg.a * _Smoothness;
                #endif
                half3 f0 = sg.rgb;
                #else
                half metallic = saturate(_Metallic);
                #if defined(_METALLICSPECGLOSSMAP)
                half4 mg = SAMPLE_TEXTURE2D(_MetallicGlossMap, sampler_MetallicGlossMap, i.uv);
                metallic = mg.r;
                smooth = mg.a * _Smoothness;
                #endif
                half3 f0 = lerp(half3(0.04, 0.04, 0.04), a.rgb, metallic);
                #endif
                #if defined(_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A)
                smooth = a.a * _Smoothness;
                #endif
                return half4(f0, saturate(smooth));
            }
            ENDHLSL
        }
    }
}
