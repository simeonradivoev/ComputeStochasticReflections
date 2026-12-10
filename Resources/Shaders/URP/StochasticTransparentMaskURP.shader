// Override shader for StochasticReflectionsFeature's transparent mask (URP): every transparent writes 1 where it is drawn
// in front of the opaque depth. The reflections build their colour from last frame's TAA image, which holds the
// transparents on top of the surfaces; the depth buffer doesn't, so without the mask a wall behind a glowing trail took
// on its glow and reflected it.
Shader "Hidden/StochasticReflections/URP/TransparentMask"
{
    SubShader
    {
        PackageRequirements { "com.unity.render-pipelines.universal" }
        Tags { "RenderPipeline" = "UniversalPipeline" }

        Pass
        {
            Name "TransparentMask"
            Cull Off ZWrite Off ZTest LEqual Blend Off ColorMask R
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            float4 Vert(float4 positionOS : POSITION) : SV_POSITION { return TransformObjectToHClip(positionOS.xyz); }
            half4 Frag() : SV_Target { return 1.0; }
            ENDHLSL
        }
    }
}
