#nullable enable
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Glome.Core;
using Godot;
using Godot.Collections;
using RD = Godot.RenderingDevice;

namespace Glome;

public sealed partial class GlomeComputeRenderer : IDisposable
{
    public const double VerticalFov = 70;
    public Texture2Drd Output { get; } = new();
    public ConcurrentQueue<RenderNotice> Notices { get; } = new();
    public ConcurrentQueue<string> Timings { get; } = new();
    public Vector2I Size => new(_requestedWidth, _requestedHeight);
    public double ActiveVerticalFov { get; internal set; } = VerticalFov;
    private volatile int _requestedWidth, _requestedHeight;

    private readonly S3RenderProgram _program;
    private readonly byte[]? _staticShaderCode;
    // Only the render thread touches device state and the two cached output sizes.
    private RenderingDevice? _rd;
    private Rid _shader, _faces, _tree, _materials, _lights, _environment, _probes, _image, _set;
    internal sealed record GeometrySource(byte[] Faces, byte[] Nodes);
    private volatile GeometrySource? _residentGeometry;
    private readonly Rid[] _samplers = new Rid[4], _banks = new Rid[4];
    // Keep the garden's different atlas sizes resident without retaining unbounded editor rebakes.
    private readonly System.Collections.Generic.List<(TextureBank Bank, Rid Texture)>[] _residentBanks = [[], [], [], []];
    private Texture2Drd? _passTexture;
    private Rid _programSet;
    private Rid[] _programBuffers = [];
    private RD.UniformType[] _programTypes = [];
    private readonly Rid[] _pipelines;
    private readonly bool[] _pipelineReady;
    private readonly int[] _specializations;
    private readonly Vector2I _workgroup;
    private Vector2I _size, _spareSize;
    private Rid _spareImage, _spareSet;
    private bool _failed;
    private bool _disposed;
    private byte[]? _probeRecords;
    private readonly System.Collections.Generic.SortedDictionary<string, double> _viewMs = new();
    private string _timingPrefix = "";
    private double _probeMs, _readbackMs;
    private int _timedViews, _timingPolls;
    private readonly bool _capture;

    private int _probeGeneration;

    public GlomeComputeRenderer(S3BakeSnapshot snapshot, Vector2I size, S3RenderProgram? program = null,
                                byte[]? probes = null, bool capture = false, string timingPrefix = "", bool enableProjection = false)
        : this(GlomeBuffers.Pack(snapshot), size, program, probes, capture, timingPrefix, enableProjection) { }

    public GlomeComputeRenderer(GlomeBuffers buffers, Vector2I size, S3RenderProgram? program = null,
                                byte[]? probes = null, bool capture = false, string timingPrefix = "", bool enableProjection = false)
    {
        _program = program ?? new GlomeStandardProgram();
        _workgroup = _program.WorkgroupSize;
        if (_workgroup.X <= 0 || _workgroup.Y <= 0)
            throw new ArgumentOutOfRangeException(nameof(program), "Compute workgroup dimensions must be positive.");
        _enableProjection = enableProjection;
        var spirv = _program.GetComputeSpirV(enableProjection);
        _usingProjectionShader = enableProjection;
        if (enableProjection && _program.Shader!.GetVersionList().Contains("viewport") &&
            _program.Shader.GetVersionList().Contains("base"))
        {
            _mapCode = spirv.BytecodeCompute;
            _perspectiveCode = _program.GetComputeSpirV().BytecodeCompute;
        }
        if (program is { CaptureSet1: null }) _staticShaderCode = spirv.BytecodeCompute;
        _specializations = (int[])_program.SpecializationValues.Clone();
        var bindings = _program.CaptureSet1?.Invoke() ?? [];
        _pipelines = new Rid[Math.Max(1, _specializations.Length)];
        _pipelineReady = new bool[_pipelines.Length];
        _capture = capture;
        _timingPrefix = timingPrefix;
        _requestedWidth = size.X;
        _requestedHeight = size.Y;
        Schedule(() =>
        {
            _rd = RenderingServer.GetRenderingDevice();
            if (_rd is null)
            {
                Notices.Enqueue(new(RenderNoticeKind.NoDevice, "No Vulkan RenderingDevice."));
                return;
            }
            using (FrameTrace.Time("RD.ShaderCreate")) _shader = Valid(_rd.ShaderCreateFromSpirV(spirv, "Glome"), "shader");
            CreatePipelines(_shader, _pipelines);
            for (int i = 0; i < _samplers.Length; i++)
            {
                var filter = (i & 1) == 0 ? RD.SamplerFilter.Nearest : RD.SamplerFilter.Linear;
                var repeat = i < 2 ? RD.SamplerRepeatMode.Repeat : RD.SamplerRepeatMode.ClampToEdge;
                _samplers[i] = Valid(_rd.SamplerCreate(new RDSamplerState
                {
                    MinFilter = filter, MagFilter = filter, MipFilter = RD.SamplerFilter.Linear,
                    RepeatU = repeat, RepeatV = repeat, MaxLod = 32
                }), "material sampler");
            }
            _probes = Buffer(probes ?? new byte[64]);
            if (_enableProjection) _projectionBuffer = Buffer(new byte[224]);
            Upload(buffers, bindings);
            ResizeImage(size);
        });
    }

    // A provider can retain a fixed, binding-free program across bakes. A reimported
    // shader or a changed specialization still needs a new pipeline.
    internal bool CanReuseStaticProgram(S3RenderProgram program) =>
        _staticShaderCode != null && ReferenceEquals(_program, program) && program.CaptureSet1 == null &&
        _workgroup == program.WorkgroupSize && _specializations.AsSpan().SequenceEqual(program.SpecializationValues) &&
        _staticShaderCode.AsSpan().SequenceEqual(program.GetComputeSpirV(_enableProjection).BytecodeCompute) &&
        (_perspectiveCode == null || _perspectiveCode.AsSpan().SequenceEqual(program.GetComputeSpirV().BytecodeCompute));

    private static Rid Valid(Rid rid, string resource) =>
        rid.IsValid ? rid : throw new InvalidOperationException($"Could not create {resource}.");

    private void CreatePipelines(Rid shader, Rid[] pipelines, bool markReady = true)
    {
        for (int i = 0; i < Math.Min(pipelines.Length,_program.PrewarmPipelineCount); i++)
        {
            pipelines[i] = CreatePipeline(shader,i);
            if (markReady) Volatile.Write(ref _pipelineReady[i], true);
        }
    }

    internal bool HasPipeline(int index) =>
        (uint)index < (uint)_pipelineReady.Length && Volatile.Read(ref _pipelineReady[index]);

    internal async Task EnsurePipelinesAsync(int[] indices)
    {
        foreach (int index in indices)
        {
            if ((uint)index >= (uint)_pipelines.Length || HasPipeline(index)) continue;
            var tree = (SceneTree)Engine.GetMainLoop();
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            await OnRenderThread(() =>
            {
                if (!_pipelines[index].IsValid)
                {
                    _pipelines[index] = CreatePipeline(_shader, index);
                    Volatile.Write(ref _pipelineReady[index], true);
                }
                return true;
            });
        }
    }

    private Rid CreatePipeline(Rid shader,int index)
    {
        using var timing = Glome.FrameTrace.Time("RD.ComputePipelineCreate");
        var constants = new Array<RDPipelineSpecializationConstant>();
        if (_specializations.Length != 0) constants.Add(new() { ConstantId = 0, Value = _specializations[index] });
        return Valid(_rd!.ComputePipelineCreate(shader,constants),$"compute pipeline {index}");
    }

    // The caller receives recoverable errors separately from fatal render notices.
    public Task ReloadShader(RDShaderSpirV spirv, RDShaderSpirV? perspective = null) => OnRenderThread(() =>
    {
        ReplaceShader(!_usingProjectionShader && perspective != null ? perspective : spirv, _usingProjectionShader);
        if (_mapCode != null)
        {
            if (perspective != null) _perspectiveCode = perspective.BytecodeCompute;
            if (perspective != null || _usingProjectionShader) _mapCode = spirv.BytecodeCompute;
            else _perspectiveCode = spirv.BytecodeCompute;
        }
        return true;
    });

    private void ReplaceShader(RDShaderSpirV spirv, bool projectionLayout)
    {
        Rid shader = default, set = default, spareSet = default, programSet = default;
        var pipelines = new Rid[_pipelines.Length];
        try
        {
            shader = Valid(_rd!.ShaderCreateFromSpirV(spirv, "Glome"), "replacement shader");
            CreatePipelines(shader, pipelines, markReady: false);
            set = CreateSceneSet(shader, _image, projectionLayout);
            if (_spareImage.IsValid) spareSet = CreateSceneSet(shader, _spareImage, projectionLayout);
            programSet = CreateProgramSet(shader);
            _usingProjectionShader = projectionLayout;
            (_shader, shader) = (shader, _shader);
            (_set, set) = (set, _set);
            (_spareSet, spareSet) = (spareSet, _spareSet);
            (_programSet, programSet) = (programSet, _programSet);
            for (int i = 0; i < pipelines.Length; i++)
            {
                (_pipelines[i], pipelines[i]) = (pipelines[i], _pipelines[i]);
                Volatile.Write(ref _pipelineReady[i], _pipelines[i].IsValid);
            }
        }
        finally
        {
            Free(ref programSet);
            Free(ref spareSet);
            Free(ref set);
            for (int i = 0; i < pipelines.Length; i++) Free(ref pipelines[i]);
            Free(ref shader);
        }
    }

    private Task<T> OnRenderThread<T>(Func<T> action, [System.Runtime.CompilerServices.CallerMemberName] string callback = "")
    {
        if (_disposed) return Task.FromException<T>(new ObjectDisposedException(nameof(GlomeComputeRenderer)));
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        RenderingServer.CallOnRenderThread(Callable.From(() =>
        {
            try
            {
                if (_failed || _rd is null) throw new InvalidOperationException("The compute renderer is unavailable.");
                using var timing = FrameTrace.Time(callback);
                completion.SetResult(action());
            }
            catch (Exception error) { completion.SetException(error); }
        }));
        return completion.Task;
    }

    private void Schedule(Action action) => RenderingServer.CallOnRenderThread(Callable.From(() =>
    {
        if (_failed) return;
        try { action(); }
        catch (Exception e) { ReportError(e); }
    }));

    private void ReportError(Exception error)
    {
        _failed = true;
        Notices.Enqueue(new(RenderNoticeKind.Error, error.ToString()));
    }

    private Rid Buffer(byte[] data) => Valid(_rd!.StorageBufferCreate((uint)data.Length, data), "storage buffer");
    private void Free(ref Rid rid)
    {
        if (rid.IsValid) _rd!.FreeRid(rid);
        rid = default;
    }

    public void Rebuild(GlomeBuffers scene, byte[]? probes = null, string timingPrefix = "") =>
        Rebuild(scene, probes, timingPrefix, null);

    internal void Rebuild(GlomeBuffers scene, byte[]? probes, string timingPrefix, StagedGeometry? staged,
        ProgramBuffer[]? preparedBindings = null)
    {
        var bindings = preparedBindings ?? _program.CaptureSet1?.Invoke() ?? [];
        Schedule(() =>
        {
            if (_rd is null) return;
            Free(ref _spareSet);
            Free(ref _set);
            if (probes is not null)
            {
                Free(ref _probes);
                _probes = Buffer(probes);
            }
            _probeGeneration++;
            _probeRecords = null;
            _timingPrefix = timingPrefix;
            _viewMs.Clear();
            _probeMs = 0;
            _timedViews = 0;
            _timingPolls = 0;
            Upload(scene, bindings, staged);
            Bind();
        });
    }

    // A dormant destination keeps its shader, pipelines and output. Release the
    // outgoing scene and its atlas cache once its last presented frame is over.
    internal void ReleaseWorldResources() => Schedule(() =>
    {
        Free(ref _set);
        Free(ref _spareSet);
        ReleaseScene();
        foreach (var resident in _residentBanks)
        {
            foreach (var entry in resident) _rd!.FreeRid(entry.Texture);
            resident.Clear();
        }
        System.Array.Clear(_banks);
    });

    private bool HasResidentGeometry(GlomeBuffers scene, StagedGeometry? staged) =>
        scene.ImmutableGeometry && _residentGeometry is { } data &&
        (ReferenceEquals(data, staged?.EquivalentGeometry) ||
         ReferenceEquals(data.Faces, scene.Triangles) && ReferenceEquals(data.Nodes, scene.Nodes));

    private void ReleaseScene(bool keepGeometry = false)
    {
        Free(ref _programSet);
        if (_passTexture != null) _passTexture.TextureRdRid = default;
        for (int i = 0; i < _programBuffers.Length; i++) Free(ref _programBuffers[i]);
        _programBuffers = [];
        _programTypes = [];
        if (!keepGeometry)
        {
            _residentGeometry = null;
            Free(ref _faces);
            Free(ref _tree);
        }
        Free(ref _materials); Free(ref _environment); Free(ref _lights);
    }

    private void Upload(GlomeBuffers scene, ProgramBuffer[] bindings, StagedGeometry? staged = null)
    {
        long start = Stopwatch.GetTimestamp();
        bool reuse = HasResidentGeometry(scene, staged);
        ReleaseScene(keepGeometry: reuse);
        if (!reuse)
        {
            if (staged != null && staged.Faces.IsValid) staged.Take(out _faces, out _tree);
            else
            {
                _faces = Buffer(scene.Triangles);
                _tree = Buffer(scene.Nodes);
            }
        }
        if (scene.ImmutableGeometry) _residentGeometry = new(scene.Triangles, scene.Nodes);
        _materials = Buffer(scene.Materials);
        _lights = Buffer(scene.Lights);
        _environment = Valid(_rd!.UniformBufferCreate(80, GlomeBuffers.Bytes(scene.Environment)), "environment");
        for (int i = 0; i < _banks.Length; i++)
        {
            var bank = i < scene.Banks.Length ? scene.Banks[i] : TextureBank.Empty;
            _banks[i] = AcquireBank(i, bank, staged);
        }
        _programBuffers = new Rid[bindings.Length];
        _programTypes = new RD.UniformType[bindings.Length];
        for (int i = 0; i < bindings.Length; i++)
        {
            var binding = bindings[i];
            _programBuffers[i] = binding.Type switch
            {
                RD.UniformType.UniformBuffer => Valid(_rd.UniformBufferCreate((uint)binding.Data.Length, binding.Data), "program UBO"),
                RD.UniformType.StorageBuffer => staged?.TakeStorage(i, binding.Data) is { IsValid: true } ready
                    ? ready : Buffer(binding.Data),
                RD.UniformType.Image => CreateImage(Vector2I.One),
                _ => throw new ArgumentException($"Unsupported program buffer type {binding.Type}.")
            };
            _programTypes[i] = binding.Type;
        }
        _programSet = CreateProgramSet(_shader);
        scene.Timings?.Uploaded(start);
    }

    private int ResidentBank(int i, TextureBank bank) =>
        bank.Reusable ? _residentBanks[i].FindIndex(entry =>
            entry.Bank.Reusable && entry.Bank.Width == bank.Width && entry.Bank.Height == bank.Height &&
            entry.Bank.MipCount == bank.MipCount && entry.Bank.Srgb == bank.Srgb &&
            (ReferenceEquals(entry.Bank.Layers, bank.Layers) ||
                  (bank.ContentDigest != null && entry.Bank.ContentDigest != null
                      ? bank.ContentDigest.AsSpan().SequenceEqual(entry.Bank.ContentDigest)
                      : SamePixels(entry.Bank.Layers, bank.Layers)))) : -1;

    private Rid AcquireBank(int i, TextureBank bank, StagedGeometry? staged)
    {
        var resident = _residentBanks[i];
        int hit = ResidentBank(i, bank);
        if (hit >= 0)
        {
            var entry = resident[hit];
            resident.RemoveAt(hit);
            resident.Add(entry);
            return entry.Texture;
        }

        var texture = staged?.Banks[i] ?? default;
        if (!texture.IsValid) texture = CreateBank(i, bank);
        else staged!.Banks[i] = default;
        resident.Add((bank, texture));
        while (resident.Count > (bank.Reusable ? 4 : 1))
        {
            _rd!.FreeRid(resident[0].Texture);
            resident.RemoveAt(0);
        }
        return texture;
    }

    private static bool SamePixels(byte[][] a, byte[][] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (a[i] != b[i] && !a[i].AsSpan().SequenceEqual(b[i])) return false;
        return true;
    }

    private Rid CreateBank(int i, TextureBank bank, bool staged = false)
    {
        ulong limit = _rd!.LimitGet(RD.Limit.MaxTextureSize2D);
        if ((ulong)bank.Width > limit || (ulong)bank.Height > limit ||
            (ulong)bank.Layers.Length > _rd!.LimitGet(RD.Limit.MaxTextureArrayLayers))
            throw new InvalidOperationException($"Texture bank {i} exceeds device limits ({bank.Width}x{bank.Height}, {bank.Layers.Length} layers).");
        var format = new RDTextureFormat
        {
            Format = bank.Srgb ? RD.DataFormat.R8G8B8A8Srgb : RD.DataFormat.R8G8B8A8Unorm,
            TextureType = RD.TextureType.Type2DArray,
            Width = (uint)bank.Width, Height = (uint)bank.Height, Depth = 1,
            ArrayLayers = (uint)bank.Layers.Length, Mipmaps = (uint)bank.MipCount,
            UsageBits = RD.TextureUsageBits.SamplingBit | (staged ? RD.TextureUsageBits.CanUpdateBit : 0)
        };
        return Valid(_rd.TextureCreate(format, new RDTextureView(), staged ? null : new Array<byte[]>(bank.Layers)), $"texture bank {i}");
    }

    private Rid CreateProgramSet(Rid shader)
    {
        if (_programBuffers.Length == 0) return default;
        var uniforms = new Array<RDUniform>();
        for (int i = 0; i < _programBuffers.Length; i++)
            Add(uniforms, _programTypes[i], _programBuffers[i]);
        return Valid(_rd!.UniformSetCreate(uniforms, shader, 1), "program uniform set");
    }

    private void Update(Rid buffer, uint offset, byte[] data)
    {
        if (_rd is null) return;
        var err = _rd.BufferUpdate(buffer, offset, (uint)data.Length, data);
        if (err != Error.Ok) throw new InvalidOperationException($"Buffer update failed ({err}).");
    }

    internal void UpdateMesh(MeshBufferUpdate patch) => Schedule(() =>
    {
        if (patch.Faces.Length != 0 || patch.Nodes.Length != 0) _residentGeometry = null;
        if (patch.Faces.Length > 0) Update(_faces, patch.FaceOffset, patch.Faces);
        if (patch.Nodes.Length > 0) Update(_tree, patch.NodeOffset, patch.Nodes);
    });

    // Resize a program's presentation and readback images together.
    internal Texture2Drd AllocateProgramImage(int binding, Vector2I size, int readbackBinding, int profileBinding)
    {
        var view = _passTexture ??= new Texture2Drd();
        Schedule(() =>
        {
            if (_rd == null) return;
            Free(ref _programSet);
            view.TextureRdRid = default;
            Free(ref _programBuffers[binding]);
            _programBuffers[binding] = CreateImage(size);
            Free(ref _programBuffers[readbackBinding]);
            _programBuffers[readbackBinding] = CreateImage(size);
            if (_capture)
            {
                Free(ref _programBuffers[profileBinding]);
                _programBuffers[profileBinding] = Valid(_rd.StorageBufferCreate(checked((uint)(size.X * size.Y * sizeof(int)))), "profile surface IDs");
            }
            view.TextureRdRid = _programBuffers[binding];
            _programSet = CreateProgramSet(_shader);
        });
        return view;
    }

    internal Task<byte[]> ReadProgramBuffer(int binding) => OnRenderThread(() => _rd!.BufferGetData(_programBuffers[binding]));

    public void UpdateProgramBuffer(int binding, byte[] snapshot) => Schedule(() =>
    {
        if (_rd != null) Update(_programBuffers[binding], 0, snapshot);
    });

    public void UpdateLight(int index, LightRecord record) =>
        Schedule(() => Update(_lights, checked((uint)(16 + 32 * index)), GlomeBuffers.Bytes(record)));

    public void UpdateEnvironment(EnvironmentBlock environment) =>
        Schedule(() => Update(_environment, 0, GlomeBuffers.Bytes(environment)));

    public void Resize(Vector2I size)
    {
        _requestedWidth = size.X;
        _requestedHeight = size.Y;
        Schedule(() => { if (_rd is not null) ResizeImage(size); });
    }

    private void ResizeImage(Vector2I size)
    {
        if (_image.IsValid && _size == size) return;
        if (_spareImage.IsValid && _spareSize == size)
        {
            (_image, _spareImage) = (_spareImage, _image);
            (_set, _spareSet) = (_spareSet, _set);
            (_size, _spareSize) = (_spareSize, _size);
            Output.TextureRdRid = _image;
            if (!_set.IsValid) Bind();
            return;
        }
        Free(ref _spareSet);
        Free(ref _spareImage);
        (_spareImage, _spareSet, _spareSize) = (_image, _set, _size);
        _set = default;
        _image = CreateImage(size);
        Output.TextureRdRid = _image;
        _size = size;
        Bind();
    }

    private Rid CreateImage(Vector2I size) =>
        Valid(_rd!.TextureCreate(new RDTextureFormat
        {
            Format = RD.DataFormat.R8G8B8A8Unorm,
            TextureType = RD.TextureType.Type2D,
            Width = (uint)size.X,
            Height = (uint)size.Y,
            Depth = 1,
            ArrayLayers = 1,
            Mipmaps = 1,
            UsageBits = RD.TextureUsageBits.StorageBit | RD.TextureUsageBits.SamplingBit |
                        RD.TextureUsageBits.CanCopyFromBit
        }, new RDTextureView()), "render image");

    private static void Add(Array<RDUniform> uniforms, RD.UniformType type, Rid resource)
    {
        var uniform = new RDUniform { UniformType = type, Binding = uniforms.Count };
        uniform.AddId(resource);
        uniforms.Add(uniform);
    }

    private void Bind() => _set = CreateSceneSet(_shader, _image, _usingProjectionShader);

    private Rid CreateSceneSet(Rid shader, Rid image, bool projectionLayout)
    {
        var uniforms = new Array<RDUniform>();
        Add(uniforms, RD.UniformType.Image, image);
        foreach (var buffer in new[] { _faces, _tree, _materials, _probes, _lights })
            Add(uniforms, RD.UniformType.StorageBuffer, buffer);
        Add(uniforms, RD.UniformType.UniformBuffer, _environment);
        foreach (var bank in _banks) Add(uniforms, RD.UniformType.Texture, bank);
        foreach (var sampler in _samplers) Add(uniforms, RD.UniformType.Sampler, sampler);
        if (projectionLayout) Add(uniforms, RD.UniformType.StorageBuffer, _projectionBuffer);
        return Valid(_rd!.UniformSetCreate(uniforms, shader, 0), "scene uniform set");
    }

    public Task<Image> Snapshot() => Snapshot(-1);
    internal Task<Image> Snapshot(int imageBinding) => OnRenderThread(() => ReadFrame(imageBinding));

    private Image ReadFrame(int imageBinding)
    {
        var pixels = _rd!.TextureGetData(imageBinding < 0 ? _image : _programBuffers[imageBinding], 0);
        return Image.CreateFromData(_size.X, _size.Y, false, Image.Format.Rgba8, pixels);
    }

    private void WriteFrame(string path, int imageBinding = -1)
    {
        using var image = ReadFrame(imageBinding);
        var error = image.SavePng(path);
        if (error != Error.Ok) throw new InvalidOperationException($"Cannot save {path} ({error}).");
    }

    public Task<bool> CaptureFrame(string path) => OnRenderThread(() =>
    {
        if (!_capture) throw new InvalidOperationException("Frame readback was not enabled.");
        WriteFrame(path);
        return true;
    });

    public void SaveFrame(string path) => SaveFrame(path, -1);
    internal void SaveFrame(string path, int imageBinding) => Schedule(() =>
    {
        WriteFrame(path, imageBinding);
        Notices.Enqueue(new(RenderNoticeKind.FrameSaved, path));
    });

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RenderingServer.CallOnRenderThread(Callable.From(() =>
        {
            Free(ref _spareSet);
            Free(ref _set);
            if (_image.IsValid) Output.TextureRdRid = default;
            Free(ref _spareImage);
            Free(ref _image);
            ReleaseScene();
            foreach (var resident in _residentBanks)
            {
                foreach (var entry in resident) _rd!.FreeRid(entry.Texture);
                resident.Clear();
            }
            Free(ref _probes);
            Free(ref _projectionBuffer);
            for (int i = 0; i < _samplers.Length; i++) Free(ref _samplers[i]);
            for (int i = 0; i < _pipelines.Length; i++) Free(ref _pipelines[i]);
            Free(ref _shader);
            _passTexture?.Dispose();
            Output.Dispose();
        }));
    }
}

public enum RenderNoticeKind { Error, NoDevice, Probe, FrameSaved }
public readonly record struct RenderNotice(RenderNoticeKind Kind, string Message, byte[]? Data = null);
