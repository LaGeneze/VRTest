using UnityEngine;

/// <summary>Runs OdysseyDepth.compute on each new camera frame and owns its textures.</summary>
public sealed class OdysseyDepth
{
    public const int Width = 128, Height = 96, Hypotheses = 64;

    // View directions covered around the head: azimuth -85..85, elevation -75..50 degrees.
    public static readonly Vector4 AngleRange = new Vector4(-85f, 85f, -75f, 50f) * Mathf.Deg2Rad;
    public static readonly Vector4 GridSize = new Vector4(Width, Height, 0, 0);

    readonly ComputeShader compute;
    readonly int prefilter, cost, select, fill, resolve, certain, occlusion;
    readonly RenderTexture sure, occlude;
    Texture matched;
    readonly Vector4[] noJoints = new Vector4[42];
    readonly ComputeBuffer costs;
    readonly RenderTexture matchA, matchB;
    RenderTexture filtered, depth, history;
    Matrix4x4 previousHead;
    bool hasHistory;

    public Texture Depth => depth;
    /// <summary>What may hide virtual objects, as inverse distance. Updated by <see cref="Occlude"/>.</summary>
    public Texture Occlusion => occlude;

    public static OdysseyDepth TryCreate()
    {
        var shader = Resources.Load<ComputeShader>("OdysseyDepth");
        return shader != null && SystemInfo.supportsComputeShaders ? new OdysseyDepth(shader) : null;
    }

    OdysseyDepth(ComputeShader shader)
    {
        compute = shader;
        prefilter = shader.FindKernel("Prefilter");
        cost = shader.FindKernel("Cost");
        select = shader.FindKernel("Select");
        fill = shader.FindKernel("Fill");
        resolve = shader.FindKernel("Resolve");
        certain = shader.FindKernel("Certain");
        occlusion = shader.FindKernel("Occlusion");
        sure = Create(Width, Height, RenderTextureFormat.RFloat);
        occlude = Create(Width * 2, Height * 2, RenderTextureFormat.RFloat);
        costs = new ComputeBuffer(Width * Height * Hypotheses, sizeof(float));
        matchA = Create(Width, Height, RenderTextureFormat.RGFloat);
        matchB = Create(Width, Height, RenderTextureFormat.RGFloat);
        depth = Create(Width, Height, RenderTextureFormat.RFloat);
        history = Create(Width, Height, RenderTextureFormat.RFloat);
    }

    static RenderTexture Create(int width, int height, RenderTextureFormat format)
    {
        var texture = new RenderTexture(width, height, 0, format, RenderTextureReadWrite.Linear)
        {
            enableRandomWrite = true,
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear
        };
        texture.Create();
        return texture;
    }

    /// <param name="head">Head pose (tracking space) at which this frame was exposed.</param>
    public void Process(Texture frame, OdysseyCameraModel model, Matrix4x4 head, float fallbackDistance)
    {
        if (filtered == null) filtered = Create(frame.width, frame.height, RenderTextureFormat.RFloat);

        model.Apply(compute, frame.width, frame.height);
        compute.SetVector("_GridSize", GridSize);
        compute.SetVector("_AngleRange", AngleRange);

        compute.SetTexture(prefilter, "_Frame", frame);
        compute.SetTexture(prefilter, "_FilteredOut", filtered);
        compute.Dispatch(prefilter, (frame.width + 7) / 8, (frame.height + 7) / 8, 1);

        compute.SetTexture(cost, "_Filtered", filtered);
        compute.SetBuffer(cost, "_CostOut", costs);
        Run(cost);

        compute.SetBuffer(select, "_CostIn", costs);
        compute.SetTexture(select, "_MatchOut", matchA);
        Run(select);

        var source = matchA;
        var target = matchB;
        foreach (var step in new[] { 1, 2, 4, 8, 16, 8, 4, 2, 1 })
        {
            compute.SetInt("_Step", step);
            compute.SetTexture(fill, "_Match", source);
            compute.SetTexture(fill, "_MatchOut", target);
            Run(fill);
            (source, target) = (target, source);
        }

        (depth, history) = (history, depth);
        compute.SetTexture(resolve, "_Match", source);
        compute.SetTexture(resolve, "_History", history);
        compute.SetTexture(resolve, "_DepthOut", depth);
        compute.SetMatrix("_CurrentToPrevious", hasHistory ? previousHead.inverse * head : Matrix4x4.identity);
        compute.SetMatrix("_PreviousToCurrent", hasHistory ? head.inverse * previousHead : Matrix4x4.identity);
        compute.SetFloat("_HistoryWeight", hasHistory ? 0.6f : 0f);
        compute.SetFloat("_FallbackInvDepth", 1f / Mathf.Max(fallbackDistance, 0.2f));
        Run(resolve);

        previousHead = head;
        hasHistory = true;
        matched = source;
    }

    /// <summary>Builds the occlusion map for the frame last processed.</summary>
    /// <param name="joints">42 entries: the joints of up to two hands in head space at that frame, or null.</param>
    /// <param name="hand">0..1: how much the tracked hands hide.</param>
    /// <param name="forearm">0..1: how much of the measured depth around the forearm is kept.</param>
    /// <param name="room">0..1: how much everything else hides.</param>
    /// <param name="classic">The earlier method, ignoring the three strengths.</param>
    public void Occlude(float trim, Vector4[] joints = null, int handCount = 0,
        float hand = 1f, float forearm = 0.5f, float room = 1f, bool classic = false)
    {
        if (matched == null) return;
        if (classic) room = 1f;
        compute.SetInt("_Classic", classic ? 1 : 0);
        compute.SetFloat("_HandStrength", hand);
        compute.SetFloat("_ForearmStrength", forearm);
        compute.SetFloat("_Confidence", room >= 1f ? 0f : Mathf.Lerp(0.6f, 0.21f, room));
        // Inverse distance below which the room hides nothing: none at full strength, everything at zero.
        compute.SetFloat("_RoomLimit", room >= 1f ? 0f : room <= 0f ? 100f : 1f / Mathf.Lerp(0.35f, 2.5f, room));
        compute.SetFloat("_Trim", trim + (1f - room) * 2f);
        compute.SetInt("_HandCount", joints != null ? handCount : 0);
        compute.SetVectorArray("_Joints", joints ?? noJoints);
        compute.SetTexture(certain, "_Match", matched);
        compute.SetTexture(certain, "_Resolved", depth);
        compute.SetTexture(certain, "_CertainOut", sure);
        Run(certain);
        compute.SetTexture(occlusion, "_Certain", sure);
        compute.SetTexture(occlusion, "_OccludeOut", occlude);
        compute.SetTexture(occlusion, "_Match", matched);
        compute.SetVector("_OccludeSize", new Vector4(occlude.width, occlude.height));
        compute.Dispatch(occlusion, (occlude.width + 7) / 8, (occlude.height + 7) / 8, 1);
    }

    void Run(int kernel) => compute.Dispatch(kernel, (Width + 7) / 8, (Height + 7) / 8, 1);

    public void Dispose()
    {
        costs.Release();
        foreach (var t in new[] { filtered, matchA, matchB, depth, history, sure, occlude })
        {
            if (t == null) continue;
            t.Release();
            if (Application.isPlaying) Object.Destroy(t);
            else Object.DestroyImmediate(t);
        }
    }
}

/// <summary>Calibration of both cameras, read from SteamVR by the bridge.</summary>
public sealed class OdysseyCameraModel
{
    public readonly Vector4[] intrinsics = new Vector4[2];
    public readonly Vector4[] distortion = new Vector4[2];
    /// <summary>Head space (Unity handedness) to camera space (x right, y up, -z forward).</summary>
    public readonly Matrix4x4[] headToCamera = new Matrix4x4[2];

    /// <summary>
    /// Replaces the factory values with refitted ones (see StreamingAssets/OdysseyPassthrough/calibration.txt).
    /// Returns false, changing nothing, when the file was made for a different headset.
    /// </summary>
    public bool Refine(string[] lines)
    {
        var values = new System.Collections.Generic.Dictionary<string, float[]>();
        foreach (var line in lines)
        {
            var parts = line.Split(new[] { ' ' }, System.StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || parts[0].StartsWith("#")) continue;
            var numbers = new float[parts.Length - 1];
            for (var i = 0; i < numbers.Length; i++)
                if (!float.TryParse(parts[i + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out numbers[i]))
                    return false;
            values[parts[0]] = numbers;
        }
        if (!values.TryGetValue("factory", out var factory) || factory.Length != 4 ||
            !values.TryGetValue("camera0", out var left) || left.Length != 15 ||
            !values.TryGetValue("camera1", out var right) || right.Length != 15) return false;
        if (Mathf.Abs(factory[0] - intrinsics[0].x) > 0.5f || Mathf.Abs(factory[1] - intrinsics[0].z) > 0.5f ||
            Mathf.Abs(factory[2] - intrinsics[1].x) > 0.5f || Mathf.Abs(factory[3] - intrinsics[1].z) > 0.5f) return false;

        for (var cam = 0; cam < 2; cam++)
        {
            var v = cam == 0 ? left : right;
            intrinsics[cam] = new Vector4(v[0], v[1], v[2], v[3]);
            distortion[cam] = new Vector4(v[4], v[5], v[6], v[7]);
            var cameraToHead = Matrix4x4.TRS(new Vector3(v[12], v[13], v[14]),
                new Quaternion(v[9], v[10], v[11], v[8]).normalized, Vector3.one);
            headToCamera[cam] = cameraToHead.inverse * Matrix4x4.Scale(new Vector3(1, 1, -1));
        }
        return true;
    }

    public void Apply(Material material, int width, int height)
    {
        material.SetVector("_FrameSize", new Vector4(width, height, 0, 0));
        for (var cam = 0; cam < 2; cam++)
        {
            material.SetVector("_Intr" + cam, intrinsics[cam]);
            material.SetVector("_Dist" + cam, distortion[cam]);
            material.SetMatrix("_HeadToCam" + cam, headToCamera[cam]);
        }
    }

    public void Apply(ComputeShader compute, int width, int height)
    {
        compute.SetVector("_FrameSize", new Vector4(width, height, 0, 0));
        for (var cam = 0; cam < 2; cam++)
        {
            compute.SetVector("_Intr" + cam, intrinsics[cam]);
            compute.SetVector("_Dist" + cam, distortion[cam]);
            compute.SetMatrix("_HeadToCam" + cam, headToCamera[cam]);
        }
    }

    /// <summary>Projects a head space point into a camera image (pixels, origin top left).</summary>
    public bool Project(Vector3 headPoint, int cam, out Vector2 pixel)
    {
        var p = headToCamera[cam].MultiplyPoint3x4(headPoint);
        var r = Mathf.Max(Mathf.Sqrt(p.x * p.x + p.y * p.y), 1e-6f);
        var theta = Mathf.Atan2(r, -p.z);
        var k = distortion[cam];
        var t2 = theta * theta;
        var thetaD = theta * (1 + t2 * (k.x + t2 * (k.y + t2 * (k.z + t2 * k.w))));
        var i = intrinsics[cam];
        pixel = new Vector2(i.x * thetaD * p.x / r + i.z, -i.y * thetaD * p.y / r + i.w);
        return theta < 1.25f;
    }

    /// <summary>The ray in head space that lands on a camera pixel.</summary>
    public Ray Unproject(Vector2 pixel, int cam)
    {
        var i = intrinsics[cam];
        var k = distortion[cam];
        var x = (pixel.x - i.z) / i.x;
        var y = (pixel.y - i.w) / i.y;
        var thetaD = Mathf.Max(Mathf.Sqrt(x * x + y * y), 1e-6f);
        var theta = Mathf.Min(thetaD, 1.2f);
        for (var n = 0; n < 12; n++)
        {
            var t2 = theta * theta;
            var f = theta * (1 + t2 * (k.x + t2 * (k.y + t2 * (k.z + t2 * k.w)))) - thetaD;
            var df = 1 + t2 * (3 * k.x + t2 * (5 * k.y + t2 * (7 * k.z + t2 * 9 * k.w)));
            theta = Mathf.Clamp(theta - f / Mathf.Max(df, 0.1f), 0f, 1.4f);
        }
        var sin = Mathf.Sin(theta);
        var direction = new Vector3(sin * x / thetaD, -sin * y / thetaD, -Mathf.Cos(theta));
        var cameraToHead = headToCamera[cam].inverse;
        return new Ray(cameraToHead.MultiplyPoint3x4(Vector3.zero), cameraToHead.MultiplyVector(direction).normalized);
    }
}
