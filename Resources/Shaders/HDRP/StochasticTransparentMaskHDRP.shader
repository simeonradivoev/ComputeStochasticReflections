// Override shader for StochasticReflectionsPass's transparent mask (HDRP): every transparent writes 1 where it is drawn in
// front of the opaque depth. With previousFrameColor the reflections build their colour from last frame's TAA image, which
// holds the transparents on top of the surfaces; the depth buffer doesn't, so without the mask a wall behind a glowing
// effect took on its glow and reflected it.
Shader "Hidden/StochasticReflections/HDRP/TransparentMask"
{
    SubShader
    {
        PackageRequirements { "com.unity.render-pipelines.high-definition" }
        Tags { "RenderPipeline" = "HDRenderPipeline" }

        Pass
        {
            Name "TransparentMask"
            Cull Off ZWrite Off ZTest LEqual Blend Off ColorMask R
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Common.hlsl"
            #include "Packages/com.unity.render-pipelines.high-definition/Runtime/ShaderLibrary/ShaderVariables.hlsl"

            float4 Vert(float3 positionOS : POSITION) : SV_POSITION { return TransformWorldToHClip(TransformObjectToWorld(positionOS)); }
            float4 Frag() : SV_Target { return 1.0; }
            ENDHLSL
        }
    }
}
