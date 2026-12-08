// Shared camera model of the two headset cameras.
// "Head space" is Unity handedness (x right, y up, z forward) with its origin at the SteamVR head origin.
#ifndef ODYSSEY_CAMERA_INCLUDED
#define ODYSSEY_CAMERA_INCLUDED

float4x4 _HeadToCam0, _HeadToCam1;   // head space -> camera (x right, y up, -z forward)
float4 _Intr0, _Intr1;               // fx, fy, cx, cy in pixels of one camera image
float4 _Dist0, _Dist1;               // k1..k4 (fisheye)
float4 _FrameSize;                   // width (both cameras), height

// Projects a head space point into one camera. Returns false when the camera cannot see it.
bool ProjectToCamera(float3 headPoint, int cam, out float2 pixel, out float theta)
{
    float4x4 m = cam == 0 ? _HeadToCam0 : _HeadToCam1;
    float4 intr = cam == 0 ? _Intr0 : _Intr1;
    float4 k = cam == 0 ? _Dist0 : _Dist1;

    float3 p = mul(m, float4(headPoint, 1)).xyz;
    float r = max(length(p.xy), 1e-6);
    theta = atan2(r, -p.z);
    float t2 = theta * theta;
    float thetaD = theta * (1 + t2 * (k.x + t2 * (k.y + t2 * (k.z + t2 * k.w))));
    pixel = intr.xy * thetaD * float2(p.x, -p.y) / r + intr.zw;
    return theta < 1.25;
}

// Row 0 of the camera image is the top row, and it is also v = 0 of the raw texture.
float2 CameraUV(float2 pixel, int cam)
{
    return (pixel + 0.5 + float2(cam * _FrameSize.x * 0.5, 0)) / _FrameSize.xy;
}

// 0..1: how safely inside the image of this camera a projected pixel is.
float CameraCoverage(float2 pixel, float theta)
{
    float2 size = float2(_FrameSize.x * 0.5, _FrameSize.y);
    float2 edge = min(pixel, size - 1 - pixel);
    return saturate(min(edge.x, edge.y) / 24.0) * saturate((1.25 - theta) / 0.08);
}

#endif
