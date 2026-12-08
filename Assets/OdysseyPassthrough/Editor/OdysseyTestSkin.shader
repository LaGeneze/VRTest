// Only used by OdysseyRenderedHands: grey skin whose shading does not depend on the scene's lighting,
// darker toward the outline so that neighbouring fingers stay separate, as in the camera pictures.
Shader "Hidden/OdysseyTestSkin"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        Pass
        {
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct Attributes { float4 positionOS : POSITION; float3 normalOS : NORMAL; };
            struct Varyings { float4 positionCS : SV_POSITION; float3 normal : TEXCOORD0; float3 world : TEXCOORD1; };

            Varyings Vert(Attributes input)
            {
                Varyings o;
                o.world = TransformObjectToWorld(input.positionOS.xyz);
                o.positionCS = TransformWorldToHClip(o.world);
                o.normal = TransformObjectToWorldNormal(input.normalOS);
                return o;
            }

            float4 Frag(Varyings input) : SV_Target
            {
                float3 n = normalize(input.normal);
                float3 view = normalize(GetCameraPositionWS() - input.world);
                float facing = saturate(dot(n, view));
                float lit = saturate(dot(n, normalize(float3(-0.3, 0.8, -0.5))));
                float skin = (0.25 + 0.75 * facing * facing) * (0.55 + 0.45 * lit);
                // a little mottling, fixed to the surface
                float3 p = floor(input.world * 350);
                skin *= 0.93 + 0.14 * frac(sin(dot(p, float3(12.9898, 78.233, 37.719))) * 43758.5453);
                return float4(skin, 0, skin, 1);
            }
            ENDHLSL
        }
    }
}
