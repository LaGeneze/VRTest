// Draws the headset camera images as a world-anchored background.
// For every pixel: cast the view ray into a proxy surface (floor + sphere around the head),
// then look that 3D point up in a camera image through the factory fisheye model.
//
// Mono (default): the ray starts at the head centre and both eyes use the same camera, so a given
// view direction has exactly the same colour in both eyes.
// Stereo: the ray starts at each eye and each eye uses the camera on its own side.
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

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);

            float4x4 _WorldToCam0, _WorldToCam1;   // world -> camera (x right, y up, -z forward)
            float4 _Intr0, _Intr1;                 // fx, fy, cx, cy in pixels of one camera image
            float4 _Dist0, _Dist1;                 // k1..k4 (fisheye)
            float4 _Center;                        // proxy sphere centre (head at exposure time)
            float4 _FrameSize;                     // width (both cameras), height
            float4 _HeadPosition, _HeadRight;      // current head centre and right axis
            float _Radius, _FloorY, _UseFloor, _Gain, _Gamma, _TintByCamera;
            float _ViewMode;                       // 0 mono left camera, 1 mono right camera, 2 stereo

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
            float2 SampleCamera(float3 world, int cam)
            {
                float4x4 m = cam == 0 ? _WorldToCam0 : _WorldToCam1;
                float4 intr = cam == 0 ? _Intr0 : _Intr1;
                float4 k = cam == 0 ? _Dist0 : _Dist1;

                float3 p = mul(m, float4(world, 1)).xyz;
                float r = max(length(p.xy), 1e-6);
                float theta = atan2(r, -p.z);
                if (theta > 1.25) return float2(0, 0);

                float t2 = theta * theta;
                float thetaD = theta * (1 + t2 * (k.x + t2 * (k.y + t2 * (k.z + t2 * k.w))));
                float2 pixel = intr.xy * thetaD * float2(p.x, -p.y) / r + intr.zw;

                float2 size = float2(_FrameSize.x * 0.5, _FrameSize.y);
                float2 edge = min(pixel, size - 1 - pixel);
                float coverage = saturate(min(edge.x, edge.y) / 24.0) * saturate((1.25 - theta) / 0.08);
                if (coverage <= 0) return float2(0, 0);

                // Row 0 of the camera image is the top row, and it is also v = 0 of the raw texture.
                float2 uv = (pixel + 0.5 + float2(cam * size.x, 0)) / _FrameSize.xy;
                return float2(SAMPLE_TEXTURE2D_LOD(_MainTex, sampler_MainTex, uv, 0).r, coverage);
            }

            float4 Frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

                float3 eye = EyePosition();
                float3 dir = normalize(input.positionWS - eye);
                bool stereo = _ViewMode > 1.5;
                float3 origin = stereo ? eye : _HeadPosition.xyz;

                // Ray / sphere (we are inside it).
                float3 oc = origin - _Center.xyz;
                float b = dot(oc, dir);
                float t = -b + sqrt(max(b * b - dot(oc, oc) + _Radius * _Radius, 0));
                if (_UseFloor > 0.5 && dir.y < -0.001)
                {
                    float tf = (_FloorY - origin.y) / dir.y;
                    if (tf > 0) t = min(t, tf);
                }
                float3 world = origin + dir * t;

                // In stereo, an eye to the right of the head centre is the right eye.
                int primary = stereo ? (dot(eye - _HeadPosition.xyz, _HeadRight.xyz) > 0.01 ? 1 : 0)
                                     : (_ViewMode > 0.5 ? 1 : 0);

                // The other camera only fills in where the primary one has no view.
                float2 a = SampleCamera(world, primary);
                float2 c = SampleCamera(world, 1 - primary);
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
