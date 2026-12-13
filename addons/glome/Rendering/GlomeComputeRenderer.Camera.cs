#nullable enable
using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Glome.Core;
using Godot;

namespace Glome;

public sealed partial class GlomeComputeRenderer
{
    private readonly bool _enableProjection;
    private Rid _projectionBuffer;
    private byte[]? _mapCode, _perspectiveCode;
    private bool _usingProjectionShader;

    // Perspective must run the gameplay bytecode as well as its ray formula.
    // Shader changes keep all scene buffers and output textures resident.
    private void SelectCameraShader(bool map)
    {
        if (_mapCode == null || map == _usingProjectionShader) return;
        using var shader = new RDShaderSpirV { BytecodeCompute = map ? _mapCode : _perspectiveCode! };
        ReplaceShader(shader, map);
    }

    private ProjectionBlock? _uploadedCamera;

    public void Draw(S3ViewportCamera view, int nodeCount, float seconds, string? timingLabel = null,
                     int pipeline = 0, Vector2I? dispatchSize = null, int probeCount = 0)
    {
        if (!_enableProjection) throw new InvalidOperationException("Create this renderer with enableProjection.");
        if (view.Size != Size) throw new ArgumentException("Camera dimensions must match the render target.", nameof(view));
        var data = ProjectionBlock.From(view);
        var push = Camera(view.Basis, view.Radius, nodeCount, seconds, probeCount, view.VerticalFov);
        push.Lens.W = (int)view.Mode;
        Schedule(() =>
        {
            if (_failed || _rd == null) return;
            if (_uploadedCamera != data)
            {
                Update(_projectionBuffer, 0, GlomeBuffers.Bytes(data));
                _uploadedCamera = data;
            }
            Dispatch(push, timingLabel, -1, default, pipeline, dispatchSize, 1);
        });
    }

    public void Draw(S3Frame view, double radius, int nodeCount, float elapsedSeconds, int probeCount = 0,
                     string? timingLabel = null, int pipeline = 0, double verticalFov = VerticalFov,
                     Vector2I? dispatchSize = null) =>
        DrawRepeated(view, radius, nodeCount, elapsedSeconds, probeCount, timingLabel, pipeline, verticalFov, 1, dispatchSize);

    internal void DrawRepeated(S3Frame view, double radius, int nodeCount, float elapsedSeconds, int probeCount,
                               string? timingLabel, int pipeline, double verticalFov, int repetitions,
                               Vector2I? dispatchSize = null) =>
        Submit(Camera(view, radius, nodeCount, elapsedSeconds, probeCount, verticalFov),
            timingLabel, -1, default, pipeline, dispatchSize, repetitions);

    internal void DrawPair(S3Frame view, double radius, int nodeCount, float elapsedSeconds,
                           string? timingLabel, int firstPipeline, Vector2I firstDispatch,
                           int secondPipeline, double verticalFov, int repetitions = 1) =>
        Submit(Camera(view, radius, nodeCount, elapsedSeconds, 0, verticalFov),
            timingLabel, firstPipeline, firstDispatch, secondPipeline, null, repetitions);

    private CameraPush Camera(S3Frame view, double radius, int nodeCount, float elapsedSeconds,
                                     int probeCount, double verticalFov) => new()
    {
        Right = GlomeBuffers.Vec(view.Right), Up = GlomeBuffers.Vec(view.Up),
        Back = GlomeBuffers.Vec(view.Back), Pos = GlomeBuffers.Vec(view.P),
        Lens = new((float)radius, (float)Math.Tan(double.DegreesToRadians(verticalFov) * 0.5), elapsedSeconds, _enableProjection ? -1 : 0),
        Dims = new(0, 0, nodeCount, probeCount)
    };

    private void Submit(CameraPush camera, string? timingLabel, int firstPipeline, Vector2I firstDispatch,
                        int pipeline, Vector2I? dispatchSize, int repetitions)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(repetitions, 1);
        if (RenderingServer.IsOnRenderThread())
            Dispatch(camera, timingLabel, firstPipeline, firstDispatch, pipeline, dispatchSize, repetitions);
        else
            QueueDraw(camera, timingLabel, firstPipeline, firstDispatch, pipeline, dispatchSize, repetitions);
    }

    // Keep the deferred callable (and its captured push constants) off the immediate path.
    private void QueueDraw(CameraPush camera, string? timingLabel, int firstPipeline, Vector2I firstDispatch,
                           int pipeline, Vector2I? dispatchSize, int repetitions) =>
        RenderingServer.CallOnRenderThread(Callable.From(() =>
            Dispatch(camera, timingLabel, firstPipeline, firstDispatch, pipeline, dispatchSize, repetitions)));

    private void Dispatch(CameraPush camera, string? timingLabel, int firstPipeline, Vector2I firstDispatch,
                          int pipeline, Vector2I? dispatchSize, int repetitions)
    {
        using var timing = Glome.FrameTrace.Time("RD.Dispatch");
        if (_failed || _rd is null) return;
        try
        {
            // Resize and draw remain ordered on the owning render thread.
            SelectCameraShader(camera.Lens.W > 0);
            if (!_usingProjectionShader) camera.Lens.W = 0;
            camera.Dims.X = _size.X;
            camera.Dims.Y = _size.Y;
            int probeCount = camera.Dims.W;
            var push = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref camera, 1));
            if (firstPipeline >= 0 && !_pipelines[firstPipeline].IsValid)
            {
                _pipelines[firstPipeline] = CreatePipeline(_shader, firstPipeline);
                Volatile.Write(ref _pipelineReady[firstPipeline], true);
            }
            if (!_pipelines[pipeline].IsValid)
            {
                _pipelines[pipeline] = CreatePipeline(_shader, pipeline);
                Volatile.Write(ref _pipelineReady[pipeline], true);
            }
            string? marker = timingLabel is null ? null : _timingPrefix + timingLabel;
            long start = probeCount == 0 ? 0 : Stopwatch.GetTimestamp();
            if (marker is not null)
            {
                if (probeCount == 0) _timedViews++;
                _rd.CaptureTimestamp(marker + "_begin");
            }
            long list = _rd.ComputeListBegin();
            uint groupX = (uint)_workgroup.X, groupY = (uint)_workgroup.Y;
            uint w = (uint)(probeCount != 0 ? probeCount : dispatchSize?.X ?? _size.X);
            uint h = (uint)(probeCount != 0 ? 1 : dispatchSize?.Y ?? _size.Y);
            uint blocksX = (w + groupX - 1) / groupX, blocksY = (h + groupY - 1) / groupY;
            void Bind(int pass, ReadOnlySpan<byte> pushBytes)
            {
                _rd.ComputeListBindComputePipeline(list, _pipelines[pass]);
                if (_programSet.IsValid) _rd.ComputeListBindUniformSet(list, _programSet, 1);
                _rd.ComputeListBindUniformSet(list, _set, 0);
                _rd.ComputeListSetPushConstant(list, pushBytes, (uint)pushBytes.Length);
            }
            if (firstPipeline < 0)
            {
                Bind(pipeline, push);
                for (int i = 0; i < repetitions; i++)
                {
                    // Profiling repetitions are independent frames writing the same targets.
                    if (i > 0) _rd.ComputeListAddBarrier(list);
                    _rd.ComputeListDispatch(list, blocksX, blocksY, 1);
                }
            }
            else
            {
                uint firstBlocksX = ((uint)Math.Max(1, firstDispatch.X) + groupX - 1) / groupX;
                uint firstBlocksY = ((uint)Math.Max(1, firstDispatch.Y) + groupY - 1) / groupY;
                for (int i = 0; i < repetitions; i++)
                {
                    if (i > 0) _rd.ComputeListAddBarrier(list);
                    Bind(firstPipeline, push);
                    _rd.ComputeListDispatch(list, firstBlocksX, firstBlocksY, 1);
                    _rd.ComputeListAddBarrier(list);
                    Bind(pipeline, push);
                    _rd.ComputeListDispatch(list, blocksX, blocksY, 1);
                }
            }
            _rd.ComputeListEnd();
            if (marker is not null) _rd.CaptureTimestamp(marker + "_end");
            if (probeCount == 0) return;

            ReadProbe(start);
        }
        catch (Exception e) { ReportError(e); }
    }

    private void ReadProbe(long start)
    {
        // The sole device readback is opt-in. The global RD submits via the frame loop.
        int generation = _probeGeneration;
        var err = _rd!.BufferGetDataAsync(_probes, Callable.From<byte[]>(data =>
        {
            if (generation != _probeGeneration) return;
            _readbackMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            _probeRecords = data;
        }));
        if (err != Error.Ok) throw new InvalidOperationException($"Probe readback failed ({err}).");
    }

    public void PollProbe() => Schedule(() =>
    {
        if (_rd is null) return;
        ulong start = 0;
        string? startLabel = null;
        for (uint i = 0; i < _rd.GetCapturedTimestampsCount(); i++)
        {
            ulong ns = _rd.GetCapturedTimestampGpuTime(i);
            string name = _rd.GetCapturedTimestampName(i);
            if (!name.StartsWith(_timingPrefix, StringComparison.Ordinal)) continue;
            if (name.EndsWith("_begin", StringComparison.Ordinal))
            {
                start = ns;
                startLabel = name[_timingPrefix.Length..^6];
                continue;
            }
            if (startLabel is null || !name.EndsWith("_end", StringComparison.Ordinal)) continue;
            string label = name[_timingPrefix.Length..^4];
            if (label != startLabel || ns < start) { startLabel = null; continue; }
            double ms = (ns - start) * 1e-6;
            if (label == "probe") _probeMs = ms;
            else
            {
                if (_capture && !_viewMs.ContainsKey(label)) Timings.Enqueue($"{label} {ms:F3} ms");
                _viewMs[label] = ms;
            }
            startLabel = null;
        }
        if (_probeRecords is null) return;
        bool complete = _timedViews > 0 && _viewMs.Count == _timedViews && _probeMs > 0;
        if (!complete && ++_timingPolls < 12) return;
        string gpu = complete
            ? $"GPU frame dispatch {_viewMs.Values.Max():F3} ms peak ({string.Join(", ", _viewMs.Select(v => $"{v.Key}={v.Value:F3}"))}), probe dispatch {_probeMs:F3} ms"
            : "GPU timestamps unavailable";
        Notices.Enqueue(new(RenderNoticeKind.Probe, $"{gpu}, dispatch to readback {_readbackMs:F2} ms", _probeRecords));
        _probeRecords = null;
    });

}
