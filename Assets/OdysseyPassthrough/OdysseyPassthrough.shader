// Fallback used when depth reprojection is off: the camera picture on a fixed surface
// (sphere around the head, plus the floor), anchored where the head was when it was taken.
//
// Both eyes sample the same camera (unless the view mode is Stereo). Each eye looks at the surface
// from its own position, so the picture has the depth of the surface; "flat" removes that.
Shader "Hidden/OdysseyPassthrough"
{
    Properties
    {
        _MainTex ("Camera frame", 2D) = "black" {}
    }
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "Queue" = "Background" "RenderType" = "Background" }
        Pass
        {
            Cull Off
            ZWrite Off
            ZTest Always

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"
            #include "Resources/OdysseyCamera.hlsl"

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);

            float4x4 _WorldToHead;                 // inverse of the picture's anchor
            float4 _Center;                        // proxy sphere centre (head at exposure time)
            float4 _HeadPosition, _HeadRight;      // current head centre and right axis
            float _Radius, _FloorY, _UseFloor, _Gain, _Gamma, _TintByCamera;
            float _ViewMode;                       // 0 mono left camera, 1 mono right camera, 2 stereo
            float _ImageScale, _DepthScale, _Flat;
            float4 _Hand0, _Hand1;                 // hand position (world) and how strongly to use it

            // Moves the picture to the hand's distance around a tracked hand: a flat patch facing the
            // eye, so the hand keeps its shape, blending back to the surface around it.
            float HandDistance(float t, float3 origin, float3 dir, float4 hand)
            {
                if (hand.w <= 0) return t;
                float3 to = hand.xyz - origin;
                float d = max(length(to), 0.15);
                float c = dot(dir, to) / d;
                if (c < 0.3) return t;
                float inner = atan(0.11 / d);
                float w = hand.w * (1 - smoothstep(inner, inner * 2.2, acos(min(c, 1))));
                return 1 / lerp(1 / max(t, 0.05), c / d, w);
            }

            struct Attributes
            {
                float4 positionOS : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            // Taken from the view matrix, which is per eye in every stereo rendering mode.
            float3 EyePosition()
            {
                return float3(UNITY_MATRIX_I_V._m03, UNITY_MATRIX_I_V._m13, UNITY_MATRIX_I_V._m23);
            }

            Varyings Vert(Attributes input)
            {
                Varyings o = (Varyings)0;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                // The cube always surrounds the eye, wherever the object itself is.
                o.positionWS = EyePosition() + input.positionOS.xyz;
                o.positionCS = TransformWorldToHClip(o.positionWS);
                return o;
            }

            // Returns brightness in x and coverage (0..1) in y for one camera.
            float2 SampleCamera(float3 headPoint, int cam)
            {
                float2 pixel;
                float theta;
                if (!ProjectToCamera(headPoint, cam, pixel, theta)) return float2(0, 0);
                float coverage = CameraCoverage(pixel, theta);
                if (coverage <= 0) return float2(0, 0);
                return float2(SAMPLE_TEXTURE2D_LOD(_MainTex, sampler_MainTex, CameraUV(pixel, cam), 0).r, coverage);
            }

            float4 Frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

                float3 eye = EyePosition();
                float3 dir = normalize(input.positionWS - eye);
                float3 origin = _Flat > 0.5 ? _HeadPosition.xyz : eye;

                // Ray / sphere (we are inside it).
                float radius = _Radius * _DepthScale;
                float3 oc = origin - _Center.xyz;
                float b = dot(oc, dir);
                float t = -b + sqrt(max(b * b - dot(oc, oc) + radius * radius, 0));
                if (_UseFloor > 0.5 && dir.y < -0.001)
                {
                    float tf = (_FloorY - origin.y) / dir.y;
                    if (tf > 0) t = min(t, tf);
                }
                t = HandDistance(t, origin, dir, _Hand0);
                t = HandDistance(t, origin, dir, _Hand1);
                float3 headPoint = mul(_WorldToHead, float4(origin + dir * t, 1)).xyz;
                headPoint.xy /= _ImageScale;

                int primary = _ViewMode > 1.5
                    ? (dot(eye - _HeadPosition.xyz, _HeadRight.xyz) > 0.01 ? 1 : 0)
                    : (_ViewMode > 0.5 ? 1 : 0);

                // The other camera only fills in where the primary one has no view.
                float2 a = SampleCamera(headPoint, primary);
                float2 c = SampleCamera(headPoint, 1 - primary);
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
            ENDHLSL
        }
    }
}
