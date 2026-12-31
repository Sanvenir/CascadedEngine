using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Scripting.Generated.Bindings;
using Scripting.Generated.Graph;
using Scripting.Managed;
using Gfx = Scripting.Generated.Bindings.GraphicsBackend;

namespace Cascaded.RuntimeUI;

/// <summary>
/// 图形后端无关的 RuntimeUI GPUGraph 叠层渲染器：
/// 仅通过公开 ViewportFrame.Graph / Color / Device 契约上传增量几何与纹理，
/// 录制预乘 Alpha 混合与逐 DrawCall 显式 Scissor 的叠层 RenderPass（自动兼容 Vulkan 与 D3D12）。
/// </summary>
public sealed class RuntimeUiGpuRenderer : IDisposable
{
    public const string DefaultShaderPath = "Shaders/RuntimeUi";
    public const string ParamBlockName = "uiParams";

    [StructLayout(LayoutKind.Explicit, Size = 96)]
    private struct UiDrawUniform
    {
        public const uint Stride = 96;
        [FieldOffset(0)] public Vector4 ScreenInvAndTranslate; // (invW, invH, translateX, translateY)
        [FieldOffset(16)] public Vector4 Flags;                // (hasTransform, 0, 0, 0)
        [FieldOffset(32)] public Vector4 Col0;
        [FieldOffset(48)] public Vector4 Col1;
        [FieldOffset(64)] public Vector4 Col2;
        [FieldOffset(80)] public Vector4 Col3;
    }

    private sealed class CachedGeometry : IDisposable
    {
        public Gfx.GPUBuffer VertexBuffer;
        public Gfx.GPUBuffer IndexBuffer;
        public uint VertexCount;
        public uint IndexCount;
        public byte[] Vertices;
        public byte[] Indices;
        public void Dispose()
        {
            Vertices = Indices = null;
            VertexBuffer?.Dispose();
            IndexBuffer?.Dispose();
        }
    }

    private readonly record struct BatchKey(CachedGeometry Mesh, Gfx.GPUTexture Texture,
        CachedUniformBuffer Slot, int Width, int Height, int X, int Y, int ClipWidth, int ClipHeight);

    private sealed class CachedUniformBuffer : IDisposable
    {
        public Gfx.GPUBuffer Buffer;
        public byte[] LastBytes;
        public DrawCallBatch Batch;
        public BatchKey Key;
        public void ForgetBatch()
        {
            Batch = null;
            Key = default;
        }
        public void Dispose() => Buffer?.Dispose();
    }

    // At most 16 x (2048 x 32 + 4096 x 4) = 1.25 MiB of spare GPU payload.
    // Remember tiny meshes (e.g. alternating hover/normal backgrounds) by exact
    // contents. Include live meshes in the CPU budget, not just retired ones.
    private const int MaxSpares = 16;
    private const int MaxRememberedMeshBytes = 4096;
    private const int MaxRememberedBytes = 256 * 1024;
    private int rememberedBytes;
    private readonly List<CachedGeometry> spares = new(MaxSpares);
    // A tiny mesh may alternate between slots with different uniforms. Remember
    // a bounded set of (mesh, slot, texture, clip) combinations, not just one
    // batch per mesh. An entry never retains the borrowed frame attachment.
    private readonly List<(BatchKey Key, DrawCallBatch Batch)> retiredBatches = new(MaxSpares);

    private bool TryRestoreBatch(CachedUniformBuffer slot, BatchKey key)
    {
        DrawCallBatch restored = null;
        for (int i = retiredBatches.Count - 1; i >= 0; --i)
        {
            if (retiredBatches[i].Key != key) continue;
            restored = retiredBatches[i].Batch;
            retiredBatches.RemoveAt(i);
            break;
        }
        if (slot.Batch != null && slot.Key.Mesh.Vertices != null)
        {
            if (retiredBatches.Count == MaxSpares) retiredBatches.RemoveAt(0);
            retiredBatches.Add((slot.Key, slot.Batch));
        }
        slot.Key = key;
        slot.Batch = restored;
        return restored != null;
    }

    private void ForgetBatches()
    {
        retiredBatches.Clear();
        foreach (var slot in uniformSlots) slot.ForgetBatch();
    }

    private void Retire(CachedGeometry mesh)
    {
        if (mesh.VertexCount > 2048 || mesh.IndexCount > 4096)
        {
            mesh.Dispose();
            return;
        }
        if (spares.Count == MaxSpares)
        {
            var oldest = spares[0];
            spares.RemoveAt(0);
            for (int i = retiredBatches.Count - 1; i >= 0; --i)
                if (ReferenceEquals(retiredBatches[i].Key.Mesh, oldest)) retiredBatches.RemoveAt(i);
            if (oldest.Vertices != null) rememberedBytes -= oldest.Vertices.Length + oldest.Indices.Length;
            oldest.Dispose();
        }
        spares.Add(mesh);
    }

    private CachedGeometry Acquire(ViewportFrame frame, uint vertices, uint indices,
        ReadOnlySpan<byte> vertexBytes, ReadOnlySpan<byte> indexBytes, out bool ready)
    {
        ready = false;
        int oldest = -1, variants = 0;
        for (int i = spares.Count - 1; i >= 0; --i)
        {
            var mesh = spares[i];
            if (mesh.VertexCount != vertices || mesh.IndexCount != indices) continue;
            if (mesh.Vertices == null || !vertexBytes.SequenceEqual(mesh.Vertices) || !indexBytes.SequenceEqual(mesh.Indices))
            {
                oldest = i;
                if (mesh.Vertices != null) ++variants;
                continue;
            }
            ready = true;
            spares.RemoveAt(i);
            return mesh;
        }
        // A short history lets normal, hover and pressed states of multiple
        // labels coexist. Start overwriting through a tracked graph upload
        // when one size already occupies half the pool, or the pool is full.
        if (oldest >= 0 && (variants >= MaxSpares / 2 || spares[oldest].Vertices == null || spares.Count == MaxSpares))
        {
            var spare = spares[oldest];
            spares.RemoveAt(oldest);
            return spare;
        }
        var vb = frame.Device.CreateGPUBuffer(EBufferUsage.eVertexBuffer | EBufferUsage.eDataDst, vertices, 32u);
        try
        {
            var ib = frame.Device.CreateGPUBuffer(EBufferUsage.eIndexBuffer | EBufferUsage.eDataDst, indices, sizeof(uint));
            return new CachedGeometry { VertexBuffer = vb, IndexBuffer = ib, VertexCount = vertices, IndexCount = indices };
        }
        catch
        {
            vb.Dispose();
            throw;
        }
    }

    private readonly string shaderPath;
    private readonly Dictionary<uint, CachedGeometry> geometries = new();
    private readonly Dictionary<uint, Gfx.GPUTexture> textures = new();
    private readonly List<CachedUniformBuffer> uniformSlots = new();
    private Gfx.GPUTexture whiteTexture;
    private RuntimeUiContext boundContext;
    private object boundDevice;
    private object resourceSession;
    private long shaderGeneration;
    private string boundParamType;
    private readonly WeakReference<ViewportFrame> previousFrame = new(null);
    private bool disposed;

    private static readonly VertexInputsDescriptor UiVertexLayout = new()
    {
        stride = 32,
        attributes = new[]
        {
            new VertexAttribute { semanticName = "POSITION", format = VertexInputFormat.eR32G32_SFloat, offset = 0 },
            new VertexAttribute { semanticName = "COLOR", format = VertexInputFormat.eR32G32B32A32_SFloat, offset = 8 },
            new VertexAttribute { semanticName = "TEXCOORD", format = VertexInputFormat.eR32G32_SFloat, offset = 24 },
        },
    };

    private static readonly Gfx.TextureSamplerDescriptor UiSampler = new()
    {
        magFilterMode = Gfx.ETextureSamplerFilterMode.eLinear,
        minFilterMode = Gfx.ETextureSamplerFilterMode.eLinear,
        mipmapFilterMode = Gfx.ETextureSamplerFilterMode.eLinear,
        addressModeU = Gfx.ETextureSamplerAddressMode.eClampToEdge,
        addressModeV = Gfx.ETextureSamplerAddressMode.eClampToEdge,
        addressModeW = Gfx.ETextureSamplerAddressMode.eClampToEdge,
        boarderColor = Gfx.ETextureSamplerBorderColor.eTransparentBlack,
        integerFormat = false,
    };

    public RuntimeUiGpuRenderer(string shaderPath = DefaultShaderPath)
    {
        this.shaderPath = string.IsNullOrWhiteSpace(shaderPath) ? DefaultShaderPath : shaderPath;
    }

    public int CachedGeometryCount => geometries.Count;
    public int CachedTextureCount => textures.Count;

    /// <summary>
    /// 在 frame.Graph 末尾追加一层预乘 Alpha UI 叠层 Pass（保留既有 frame.Color 场景内容）。
    /// 返回是否成功录制（若无可见绘制命令也返回 true）。
    /// </summary>
    public unsafe bool RenderOverlay(ViewportFrame frame, RuntimeUiContext context)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return RenderToTarget(frame, context, frame.Color, frame.Width, frame.Height, clearTransparent: false);
    }

    /// <summary>
    /// 将 UI 渲染至指定的颜色目标 <paramref name="targetColor"/>（支持项目离屏纹理后处理/投影合成）。
    /// 当 <paramref name="clearTransparent"/> 为 true 时，先将目标清为透明黑 (0,0,0,0)（即使本帧无绘制命令也会清屏，避免残留旧帧像素）。
    /// </summary>
    public unsafe bool RenderToTarget(
        ViewportFrame frame,
        RuntimeUiContext context,
        Gfx.ImageHandle targetColor,
        uint targetWidth,
        uint targetHeight,
        bool clearTransparent = true)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(targetColor);
        if (disposed || context.IsDisposed || targetWidth == 0 || targetHeight == 0)
            return true;

        // A previous pass in the same graph has not been submitted yet. Give
        // subsequent overlays fresh storage rather than overwriting its inputs.
        if (!ReferenceEquals(boundContext, context) || !ReferenceEquals(boundDevice, frame.DeviceIdentity) ||
            (previousFrame.TryGetTarget(out var previous) && ReferenceEquals(previous, frame)))
        {
            ResetSessionCache();
            boundContext = context;
            boundDevice = frame.DeviceIdentity;
            resourceSession = new object();
        }
        previousFrame.SetTarget(frame);
        long generation = frame.ShaderGeneration;
        if (shaderGeneration != generation)
        {
            ForgetBatches();
            shaderGeneration = generation;
            boundParamType = null;
        }

        if (boundParamType == null)
        {
            var root = frame.Device.FindShaderRootStructData(shaderPath);
            if (root == null)
            {
                frame.Diagnostic = $"RuntimeUI shader '{shaderPath}' is not mounted.";
                return false;
            }
            var blockRef = root.m_SubStructReferences?.FirstOrDefault(r => r.m_Name == ParamBlockName) ?? default;
            if (string.IsNullOrEmpty(blockRef.m_StructTypeName))
            {
                frame.Diagnostic = $"RuntimeUI shader '{shaderPath}' missing parameter block '{ParamBlockName}'.";
                return false;
            }
            boundParamType = blockRef.m_StructTypeName;
        }

        bool recorded = false;
        try
        {
            recorded = context.TryRenderNative(resourceSession, Record);
            return recorded;
        }
        finally
        {
            // Extraction consumes the native deltas even on failed/unknown
            // submissions. Discard the entire cache and request a fresh stream.
            if (!recorded) ResetSessionCache();
        }

        bool Record(NativeUiFrameData nativeFrame, bool replay)
        {
            if (replay) ReleaseResources();
            // Batch snapshots only reference persistent GPU resources, never the borrowed frame target.
            // A texture release can also affect inactive slots and retired batches.
            if (nativeFrame.TexReleaseCount != 0 || nativeFrame.TexUploadCount != 0) ForgetBatches();
            for (int i = (int)nativeFrame.DrawCmdCount; i < uniformSlots.Count; ++i)
                uniformSlots[i].ForgetBatch();
            // 1. Release retired native geometries & textures first.
            for (uint i = 0; i < nativeFrame.GeomReleaseCount; ++i)
            {
                uint gid = nativeFrame.GeomReleases[i];
                if (geometries.Remove(gid, out var oldG)) Retire(oldG);
            }
            for (uint i = 0; i < nativeFrame.TexReleaseCount; ++i)
            {
                uint tid = nativeFrame.TexReleases[i];
                if (textures.Remove(tid, out var oldT)) oldT.Dispose();
            }

            // 2. Stage all new/dirty geometry, texture, white-fallback, and per-draw uniform uploads in one graph.
            var newGeoms = new List<(uint Id, CachedGeometry Geom)>();
            var newTexs = new List<(uint Id, Gfx.GPUTexture Tex)>();
            Gfx.GPUTexture pendingWhite = null;
            Gfx.GPUGraph upload = null;
            Gfx.GPUGraph Upload() => upload ??= Gfx.GPUGraph.Create();
            try
            {
                if (whiteTexture == null)
                {
                    pendingWhite = frame.Device.CreateGPUTexture(new Gfx.GPUTextureDescriptor
                    {
                        format = ETextureFormat.E_R8G8B8A8_UNORM,
                        textureType = ETextureType.e2D,
                        width = 1,
                        height = 1,
                        layers = 1,
                        mipLevels = 1,
                        samples = EMultiSampleCount.e1,
                    }, ETextureAccessType.eTransferDst | ETextureAccessType.eSampled);
                    var whiteHandle = Gfx.ImageHandle.FromGPUTexture(pendingWhite);
                    Upload().ScheduleData(whiteHandle, new byte[] { 255, 255, 255, 255 }, 0, true);
                    upload.Finalize(whiteHandle, ETextureAccessType.eSampled);
                }

                for (uint i = 0; i < nativeFrame.GeomUploadCount; ++i)
                {
                    var g = nativeFrame.GeomUploads[i];
                    if (g.VertexCount == 0 || g.IndexCount == 0 || g.Vertices == null || g.Indices == null)
                        continue;

                    int vBytesLen = checked((int)(g.VertexCount * 32u));
                    int iBytesLen = checked((int)(g.IndexCount * sizeof(uint)));
                    var vertices = new ReadOnlySpan<byte>(g.Vertices, vBytesLen);
                    var indices = new ReadOnlySpan<byte>(g.Indices, iBytesLen);
                    var mesh = Acquire(frame, g.VertexCount, g.IndexCount, vertices, indices, out bool ready);
                    newGeoms.Add((g.GeometryId, mesh));
                    if (ready) continue;

                    byte[] vBytes = vertices.ToArray();
                    byte[] iBytes = indices.ToArray();
                    long size = (long)vBytesLen + iBytesLen;
                    if (mesh.Vertices != null || (size <= MaxRememberedMeshBytes && size <= MaxRememberedBytes - rememberedBytes))
                    {
                        if (mesh.Vertices == null) rememberedBytes += (int)size;
                        mesh.Vertices = vBytes;
                        mesh.Indices = iBytes;
                    }
                    Upload().ScheduleData(Gfx.BufferHandle.FromGPUBuffer(mesh.VertexBuffer), vBytes, 0, true);
                    upload.ScheduleData(Gfx.BufferHandle.FromGPUBuffer(mesh.IndexBuffer), iBytes, 0, true);
                }

                for (uint i = 0; i < nativeFrame.TexUploadCount; ++i)
                {
                    var t = nativeFrame.TexUploads[i];
                    if (t.Width == 0 || t.Height == 0 || t.Rgba8Premul == null) continue;
                    int byteLen = checked((int)(t.Width * t.Height * 4u));
                    byte[] pixels = new byte[byteLen];
                    new ReadOnlySpan<byte>(t.Rgba8Premul, byteLen).CopyTo(pixels);

                    var tex = frame.Device.CreateGPUTexture(new Gfx.GPUTextureDescriptor
                    {
                        format = ETextureFormat.E_R8G8B8A8_UNORM,
                        textureType = ETextureType.e2D,
                        width = t.Width,
                        height = t.Height,
                        layers = 1,
                        mipLevels = 1,
                        samples = EMultiSampleCount.e1,
                    }, ETextureAccessType.eTransferDst | ETextureAccessType.eSampled);
                    newTexs.Add((t.TextureId, tex));
                    var imgHandle = Gfx.ImageHandle.FromGPUTexture(tex);
                    Upload().ScheduleData(imgHandle, pixels, 0, true);
                    upload.Finalize(imgHandle, ETextureAccessType.eSampled);
                }

                // Stage per-draw uniforms (reusing buffers across frames, only uploading changed slots).
                uint drawCount = nativeFrame.DrawCmdCount;
                float invW = 1.0f / targetWidth;
                float invH = 1.0f / targetHeight;
                var uniformWrites = new List<(CachedUniformBuffer Slot, byte[] Bytes)>();

                for (uint i = 0; i < drawCount; ++i)
                {
                    var cmd = nativeFrame.DrawCmds[i];
                    UiDrawUniform u = default;
                    u.ScreenInvAndTranslate = new Vector4(invW, invH, cmd.TranslateX, cmd.TranslateY);
                    u.Flags = new Vector4(cmd.HasTransform != 0 ? 1.0f : 0.0f, 0f, 0f, 0f);
                    if (cmd.HasTransform != 0)
                    {
                        u.Col0 = new Vector4(cmd.Transform[0], cmd.Transform[1], cmd.Transform[2], cmd.Transform[3]);
                        u.Col1 = new Vector4(cmd.Transform[4], cmd.Transform[5], cmd.Transform[6], cmd.Transform[7]);
                        u.Col2 = new Vector4(cmd.Transform[8], cmd.Transform[9], cmd.Transform[10], cmd.Transform[11]);
                        u.Col3 = new Vector4(cmd.Transform[12], cmd.Transform[13], cmd.Transform[14], cmd.Transform[15]);
                    }
                    else
                    {
                        u.Col0 = new Vector4(1, 0, 0, 0);
                        u.Col1 = new Vector4(0, 1, 0, 0);
                        u.Col2 = new Vector4(0, 0, 1, 0);
                        u.Col3 = new Vector4(0, 0, 0, 1);
                    }

                    var contents = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref u, 1));
                    while (uniformSlots.Count <= (int)i)
                    {
                        var buf = frame.Device.CreateGPUBuffer(EBufferUsage.eStructuredBuffer | EBufferUsage.eDataDst, 1, UiDrawUniform.Stride);
                        uniformSlots.Add(new CachedUniformBuffer { Buffer = buf });
                    }
                    var slot = uniformSlots[(int)i];
                    if (slot.LastBytes == null || !contents.SequenceEqual(slot.LastBytes))
                    {
                        var bytes = contents.ToArray();
                        Upload().ScheduleData(Gfx.BufferHandle.FromGPUBuffer(slot.Buffer), bytes, 0, true);
                        uniformWrites.Add((slot, bytes));
                    }
                }

                if (upload != null)
                {
                    var outcome = frame.Device.ExecuteGraphWithResult(upload);
                    if (outcome.status != Gfx.GraphStatus.Success || outcome.error != Gfx.GraphError.None || outcome.submissions == 0)
                    {
                        frame.Diagnostic = $"RuntimeUI upload failed: {outcome.status}/{outcome.error}";
                        return false;
                    }
                    if (pendingWhite != null)
                    {
                        whiteTexture = pendingWhite;
                        pendingWhite = null;
                    }
                    foreach (var (id, tex) in newTexs)
                    {
                        if (textures.TryGetValue(id, out var prev)) prev.Dispose();
                        textures[id] = tex;
                    }
                    newTexs.Clear();
                    foreach (var (slot, bytes) in uniformWrites)
                        slot.LastBytes = bytes;
                }
                // Even an all-hit frame remaps the native geometry IDs.
                foreach (var (id, geom) in newGeoms)
                {
                    if (geometries.TryGetValue(id, out var prev)) Retire(prev);
                    geometries[id] = geom;
                }
                newGeoms.Clear();
            }
            finally
            {
                upload?.Dispose();
                pendingWhite?.Dispose();
                foreach (var (_, g) in newGeoms) g.Dispose();
                foreach (var (_, t) in newTexs) t.Dispose();
            }

            if (nativeFrame.DrawCmdCount == 0)
            {
                if (clearTransparent)
                {
                    var clearPass = RenderPass.New(
                        targetColor,
                        AttachmentConfig.Clear(GraphicsClearValue.ClearColor(0.0f, 0.0f, 0.0f, 0.0f)));
                    frame.Graph.Rast(clearPass);
                }
                return true;
            }

            // 3. Record premultiplied-alpha UI RenderPass targeting targetColor.
            var uiStates = ScriptRenderGraph.CreatePipelineStates();
            uiStates.depthStencilStates.depthTestEnable = false;
            uiStates.depthStencilStates.depthWriteEnable = false;
            uiStates.rasterizationStates.cullMode = ECullMode.eNone;
            var blend = uiStates.colorAttachments.attachmentBlendStates[0];
            blend.blendEnable = true;
            blend.channelMask = EColorChannelMask.eRGBA;
            blend.sourceColorBlendFactor = EBlendFactor.eOne;
            blend.destColorBlendFactor = EBlendFactor.eOneMinusSrcAlpha;
            blend.sourceAlphaBlendFactor = EBlendFactor.eOne;
            blend.destAlphaBlendFactor = EBlendFactor.eOneMinusSrcAlpha;
            blend.colorBlendOp = EBlendOp.eAdd;
            blend.alphaBlendOp = EBlendOp.eAdd;

            var colorConfig = clearTransparent
                ? AttachmentConfig.Clear(GraphicsClearValue.ClearColor(0.0f, 0.0f, 0.0f, 0.0f))
                : AttachmentConfig.Create(EAttachmentLoadOp.eLoad, EAttachmentStoreOp.eStore);
            var pass = RenderPass.New(targetColor, colorConfig)
                .SetPipelineState(uiStates)
                .SetShaderInfo(new ShaderInfo { path = shaderPath });

            var structs = new List<Gfx.ShaderStruct>((int)nativeFrame.DrawCmdCount);
            int vpW = (int)targetWidth;
            int vpH = (int)targetHeight;
            try
            {
                for (uint i = 0; i < nativeFrame.DrawCmdCount; ++i)
                {
                    var cmd = nativeFrame.DrawCmds[i];
                    if (!geometries.TryGetValue(cmd.GeometryId, out var geom) || geom.IndexCount == 0)
                    {
                        uniformSlots[(int)i].ForgetBatch();
                        continue;
                    }

                    var tex = (cmd.TextureId != 0 && textures.TryGetValue(cmd.TextureId, out var foundTex))
                        ? foundTex
                        : whiteTexture;

                    // ALWAYS set explicit scissor on EVERY DrawCall to prevent Vulkan sticky scissor state.
                    int sx = cmd.ScissorEnabled != 0 ? Math.Clamp(cmd.ScissorX, 0, vpW) : 0;
                    int sy = cmd.ScissorEnabled != 0 ? Math.Clamp(cmd.ScissorY, 0, vpH) : 0;
                    int sw = cmd.ScissorEnabled != 0 ? Math.Clamp(cmd.ScissorW, 0, vpW - sx) : vpW;
                    int sh = cmd.ScissorEnabled != 0 ? Math.Clamp(cmd.ScissorH, 0, vpH - sy) : vpH;
                    var slot = uniformSlots[(int)i];
                    if (sw <= 0 || sh <= 0)
                    {
                        slot.ForgetBatch();
                        continue;
                    }
                    // Translation and transforms live in the slot's mutable uniform buffer.
                    // Use object identity: released numerical IDs may be reused.
                    var key = new BatchKey(geom, tex, slot, vpW, vpH, sx, sy, sw, sh);
                    if ((slot.Batch != null && slot.Key == key) || TryRestoreBatch(slot, key))
                    {
                        pass.Batch(slot.Batch);
                        continue;
                    }

                    var param = frame.Device.CreateShaderStruct(boundParamType);
                    structs.Add(param);
                    param.SetBuffer("drawData", Gfx.BufferHandle.FromGPUBuffer(uniformSlots[(int)i].Buffer), 0);
                    param.SetImage("uiTex", tex, 0u);
                    param.SetSampler("uiSamp", UiSampler, 0u);

                    var call = DrawCall.New()
                        .SetVertexBuffer("vertices", Gfx.BufferHandle.FromGPUBuffer(geom.VertexBuffer))
                        .SetIndexBuffer(EIndexBufferType.e32, Gfx.BufferHandle.FromGPUBuffer(geom.IndexBuffer))
                        .ViewPort(0, 0, vpW, vpH)
                        .Scissor(sx, sy, sw, sh)
                        .DrawIndexed(geom.IndexCount);

                    slot.Batch = DrawCallBatch.New()
                        .SetParam(ParamBlockName, param)
                        .VertexStream("vertices", UiVertexLayout)
                        .DrawCall(call);
                    pass.Batch(slot.Batch);
                }

                frame.Graph.Rast(pass);
            }
            finally
            {
                foreach (var s in structs) s.Dispose();
            }
            return true;
        }
    }

    public void ResetSessionCache()
    {
        boundContext = null;
        boundDevice = null;
        boundParamType = null;
        resourceSession = null;
        ReleaseResources();
    }

    private void ReleaseResources()
    {
        retiredBatches.Clear();
        foreach (var g in geometries.Values) g.Dispose();
        geometries.Clear();
        foreach (var spare in spares) spare.Dispose();
        spares.Clear();
        rememberedBytes = 0;
        foreach (var t in textures.Values) t.Dispose();
        textures.Clear();
        foreach (var u in uniformSlots) u.Dispose();
        uniformSlots.Clear();
        whiteTexture?.Dispose();
        whiteTexture = null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ResetSessionCache();
    }
}
