// Draws the camera picture on a 3D surface shaped by the estimated depth. Each grid vertex is a view
// direction from the head; the depth texture says how far away the world is in that direction. The
// surface is anchored where the head was when the picture was taken, so head motion afterwards is
// compensated by ordinary 3D rendering.
Shader "Hidden/OdysseySurface"
{
    Properties
    {
        _MainTex ("Camera frame", 2D) = "black" {}
        _DepthTex ("Inverse depth", 2D) = "black" {}
    }
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "Queue" = "Background" "RenderType" = "Background" }
        Pass
        {
            Cull Off
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"
            #include "OdysseyCamera.hlsl"

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);
            TEXTURE2D(_DepthTex);
            SAMPLER(sampler_DepthTex);
            TEXTURE2D(_OccludeTex);
            SAMPLER(sampler_linear_clamp);

            float4x4 _HeadToWorld;                 // anchor of the surface
            float4 _AngleRange, _GridSize;
            float4 _HeadPosition, _HeadRight;      // current head centre and right axis
            float _Gain, _Gamma, _TintByCamera, _ViewMode;
            float _ImageScale, _DepthScale, _Flat, _Occlusion, _OcclusionBias;

            struct Attributes
            {
                float4 positionOS : POSITION;      // xy = grid coordinate 0..1
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 headPoint : TEXCOORD0;      // measured point, used to look up the cameras
                UNITY_VERTEX_OUTPUT_STEREO
            };

            float3 EyePosition()
            {
                return float3(UNITY_MATRIX_I_V._m03, UNITY_MATRIX_I_V._m13, UNITY_MATRIX_I_V._m23);
            }

            Varyings Vert(Attributes input)
            {
                Varyings o = (Varyings)0;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

                float2 grid = input.positionOS.xy;
                float az = lerp(_AngleRange.x, _AngleRange.y, grid.x);
                float el = lerp(_AngleRange.z, _AngleRange.w, grid.y);
                float3 dir = float3(sin(az) * cos(el), sin(el), cos(az) * cos(el));

                float2 uv = (grid * (_GridSize.xy - 1) + 0.5) / _GridSize.xy;
                float invDepth = max(SAMPLE_TEXTURE2D_LOD(_DepthTex, sampler_DepthTex, uv, 0).r, 0.05);
                o.headPoint = dir / invDepth;

                // Calibration: image scale magnifies about the forward axis, depth scale moves the
                // surface nearer or farther without changing its apparent size.
                float3 shown = o.headPoint * float3(_ImageScale, _ImageScale, 1) * _DepthScale;
                float3 world = mul(_HeadToWorld, float4(shown, 1)).xyz;
                if (_Flat > 0.5) world += EyePosition() - _HeadPosition.xyz;   // no stereo depth

                o.positionCS = TransformWorldToHClip(world);
                // Keep the surface behind every virtual object while keeping its own near/far order.
                // With occlusion on, the fragment shader replaces this depth where something real is known.
                float nearness = saturate(0.2 / max(length(shown), 0.2));
                #if UNITY_REVERSED_Z
                o.positionCS.z = o.positionCS.w * (1e-6 + 5e-5 * nearness);
                #else
                o.positionCS.z = o.positionCS.w * (1 - 1e-6 - 5e-5 * nearness);
                #endif
                return o;
            }

            float2 SampleCamera(float3 headPoint, int cam)
            {
                float2 pixel;
                float theta;
                if (!ProjectToCamera(headPoint, cam, pixel, theta)) return float2(0, 0);
                float coverage = CameraCoverage(pixel, theta);
                if (coverage <= 0) return float2(0, 0);
                return float2(SAMPLE_TEXTURE2D_LOD(_MainTex, sampler_MainTex, CameraUV(pixel, cam), 0).r, coverage);
            }

            // Depth written for the picture: that of the occlusion map in this direction, pushed back by
            // the bias, or behind everything where nothing certain is there.
            float OccluderDepth(float3 headPoint, float behind)
            {
                float3 dir = normalize(headPoint);
                float2 uv = float2((atan2(dir.x, dir.z) - _AngleRange.x) / (_AngleRange.y - _AngleRange.x),
                                   (asin(clamp(dir.y, -1, 1)) - _AngleRange.z) / (_AngleRange.w - _AngleRange.z));
                float inverse = SAMPLE_TEXTURE2D_LOD(_OccludeTex, sampler_linear_clamp, uv, 0).r;
                if (inverse < 0.16) return behind;
                float3 shown = dir * max(1.0 / inverse + _OcclusionBias, 0.1) * float3(_ImageScale, _ImageScale, 1) * _DepthScale;
                float3 world = mul(_HeadToWorld, float4(shown, 1)).xyz;
                if (_Flat > 0.5) world += EyePosition() - _HeadPosition.xyz;
                float4 clip = TransformWorldToHClip(world);
                return clip.w > 0 ? clip.z / clip.w : behind;
            }

            float4 Colour(Varyings input)
            {
                int primary = _ViewMode > 1.5
                    ? (dot(EyePosition() - _HeadPosition.xyz, _HeadRight.xyz) > 0.01 ? 1 : 0)
                    : (_ViewMode > 0.5 ? 1 : 0);

                float2 a = SampleCamera(input.headPoint, primary);
                float2 c = SampleCamera(input.headPoint, 1 - primary);
                float g = lerp(c.x * c.y, a.x, a.y);

                g = pow(saturate(g * _Gain), _Gamma);
                #ifndef UNITY_COLORSPACE_GAMMA
                g = SRGBToLinear(g);
                #endif
                if (_TintByCamera > 0.5)
                {
                    float rightShare = primary == 1 ? a.y : 1 - a.y;
                    return float4(g * (1 - rightShare), g * rightShare, 0, 1);
                }
                return float4(g, g, g, 1);
            }

            float4 Frag(Varyings input, out float depth : SV_Depth) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                depth = input.positionCS.z;
                if (_Occlusion > 0.5) depth = OccluderDepth(input.headPoint, depth);
                return Colour(input);
            }
            ENDHLSL
        }
    }
}
