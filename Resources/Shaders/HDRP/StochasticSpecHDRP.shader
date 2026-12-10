// Override shader of StochasticReflectionsPass (HDRP; DrawingSettings.overrideShader, so each renderer keeps its own HDRP
// Lit material properties and keywords). Writes the specular F0 HDRP Lit shades with (rgb; a = 1 where drawn),
// depth-tested against the camera depth. Smoothness comes from HDRP's normal buffer. Materials without these properties
// come out white and non-metallic: F0 0.04.
Shader "Hidden/StochasticReflections/HDRP/Spec"
{
    SubShader
    {
        PackageRequirements { "com.unity.render-pipelines.high-definition" }
        Tags { "RenderPipeline" = "HDRenderPipeline" }

        Pass
        {
            Name "Spec"
            Cull Back ZWrite Off ZTest LEqual
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma shader_feature_local _ALPHATEST_ON
            #pragma shader_feature_local _MASKMAP
            #pragma shader_feature_local _MATERIAL_FEATURE_SPECULAR_COLOR
            #pragma shader_feature_local _SPECULARCOLORMAP
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Common.hlsl"
            #include "Packages/com.unity.render-pipelines.high-definition/Runtime/ShaderLibrary/ShaderVariables.hlsl"

            TEXTURE2D(_BaseColorMap);     SAMPLER(sampler_BaseColorMap);
            TEXTURE2D(_MaskMap);          SAMPLER(sampler_MaskMap);
            TEXTURE2D(_SpecularColorMap); SAMPLER(sampler_SpecularColorMap);
            float4 _BaseColorMap_ST;
            float4 _BaseColor;
            float4 _SpecularColor;
            float _AlphaCutoff;
            float _Metallic;
            float _MetallicRemapMin;
            float _MetallicRemapMax;

            struct Attributes { float3 positionOS : POSITION; float2 uv : TEXCOORD0; };
            struct V2F { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; };

            V2F Vert(Attributes v)
            {
                V2F o;
                o.positionCS = TransformWorldToHClip(TransformObjectToWorld(v.positionOS));
                o.uv = v.uv * _BaseColorMap_ST.xy + _BaseColorMap_ST.zw;
                return o;
            }

            float4 Frag(V2F i) : SV_Target
            {
                float4 a = SAMPLE_TEXTURE2D(_BaseColorMap, sampler_BaseColorMap, i.uv) * _BaseColor;
                #if defined(_ALPHATEST_ON)
                clip(a.a - _AlphaCutoff);
                #endif
                #if defined(_MATERIAL_FEATURE_SPECULAR_COLOR)
                float3 f0 = _SpecularColor.rgb;
                #if defined(_SPECULARCOLORMAP)
                f0 *= SAMPLE_TEXTURE2D(_SpecularColorMap, sampler_SpecularColorMap, i.uv).rgb;
                #endif
                #else
                float metallic = _Metallic;
                #if defined(_MASKMAP)
                metallic = lerp(_MetallicRemapMin, _MetallicRemapMax, SAMPLE_TEXTURE2D(_MaskMap, sampler_MaskMap, i.uv).r);
                #endif
                float3 f0 = lerp(float3(0.04, 0.04, 0.04), a.rgb, saturate(metallic));
                #endif
                return float4(f0, 1.0);
            }
            ENDHLSL
        }
    }
}
