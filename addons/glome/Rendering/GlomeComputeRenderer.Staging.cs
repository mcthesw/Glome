#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using RD = Godot.RenderingDevice;

namespace Glome;

public sealed partial class GlomeComputeRenderer
{
    // Keep the live scene drawable until both destination buffers have been filled.
    internal sealed class StagedGeometry(GlomeComputeRenderer owner) : IDisposable
    {
        internal Rid Faces, Tree;
        internal GeometrySource? EquivalentGeometry;
        internal readonly Rid[] Banks = new Rid[4];
        internal readonly Dictionary<int, (byte[] Data, Rid Buffer)> Storage = [];
        internal Rid TakeStorage(int slot, byte[] data)
        {
            if (!Storage.TryGetValue(slot, out var entry) || !ReferenceEquals(data, entry.Data)) return default;
            Storage.Remove(slot);
            return entry.Buffer;
        }
        internal void Take(out Rid faces, out Rid tree)
        {
            (faces, tree) = (Faces, Tree);
            Faces = Tree = default;
        }
        public void Dispose() => RenderingServer.CallOnRenderThread(Callable.From(() =>
        {
            owner.Free(ref Faces);
            owner.Free(ref Tree);
            for (int i = 0; i < Banks.Length; i++) owner.Free(ref Banks[i]);
            foreach (var entry in Storage.Values) owner._rd!.FreeRid(entry.Buffer);
            Storage.Clear();
        }));
    }

    internal async Task<StagedGeometry> StageGeometryAsync(GlomeBuffers scene, Func<ValueTask> yield,
        int batchBytes = 2 * 1024 * 1024, ProgramBuffer[]? bindings = null)
    {
        bool singleLayer = batchBytes <= 1024 * 1024;
        var staged = new StagedGeometry(this);
        const int transferBytes = 256 * 1024;
        var budget = System.Diagnostics.Stopwatch.StartNew();
        ulong frame = Engine.GetProcessFrames();
        try
        {
            var resident = _residentGeometry;
            if (scene.ImmutableGeometry && resident != null && scene.Triangles.Length == resident.Faces.Length &&
                scene.Nodes.Length == resident.Nodes.Length && !HasResidentGeometry(scene, staged))
            {
                // A fresh fixture shell can pack identical pristine bytes into new arrays.
                // Compare off the rendering thread. A patch or rebuild invalidates this
                // particular residency before it can be consumed by the destination.
                if (await Task.Run(() => resident.Faces.AsSpan().SequenceEqual(scene.Triangles) &&
                    resident.Nodes.AsSpan().SequenceEqual(scene.Nodes)))
                    staged.EquivalentGeometry = resident;
            }
            bool uploadGeometry = await OnRenderThread(() =>
            {
                if (HasResidentGeometry(scene, staged)) return false;
                staged.Faces = Valid(_rd!.StorageBufferCreate((uint)scene.Triangles.Length), "faces");
                staged.Tree = Valid(_rd.StorageBufferCreate((uint)scene.Nodes.Length), "tree");
                return true;
            }, "RD.GeometryAllocate");
            var uploadBanks = new bool[scene.Banks.Length];
            for (int i = 0; i < scene.Banks.Length; i++)
            {
                var bank = scene.Banks[i];
                int bankIndex = i;
                await UploadBudget();
                uploadBanks[i] = await OnRenderThread(() =>
                {
                    if (ResidentBank(bankIndex, bank) >= 0) return false;
                    staged.Banks[bankIndex] = CreateBank(bankIndex, bank, staged: true);
                    return true;
                }, "RD.TextureCreate");
            }
            for (int i = 0; i < scene.Banks.Length; i++)
            {
                if (!uploadBanks[i]) continue;
                var bank = scene.Banks[i];
                int bankIndex = i;
                for (int layer = 0; layer < bank.Layers.Length; layer++)
                {
                    int index = layer;
                    await UploadBudget();
                    await OnRenderThread(() =>
                    {
                        var error = _rd!.TextureUpdate(staged.Banks[bankIndex], (uint)index, bank.Layers[index]);
                        if (error != Error.Ok) throw new InvalidOperationException($"Atlas upload failed ({error}).");
                        return true;
                    }, "RD.TextureUpdate");
                }
            }
            if (uploadGeometry)
            {
                await Fill(scene.Triangles, staged.Faces);
                await Fill(scene.Nodes, staged.Tree);
            }
            if (bindings != null)
                for (int i = 0; i < bindings.Length; i++)
                {
                    var binding = bindings[i];
                    if (binding.Type != RD.UniformType.StorageBuffer || binding.Data.Length < 256 * 1024) continue;
                    await yield();
                    int slot = i;
                    Rid buffer = await OnRenderThread(() =>
                    {
                        var rid = Valid(_rd!.StorageBufferCreate((uint)binding.Data.Length), "program storage");
                        staged.Storage.Add(slot, (binding.Data, rid));
                        return rid;
                    }, "RD.StorageBufferCreate");
                    await Fill(binding.Data, buffer);
                }
            return staged;
        }
        catch
        {
            staged.Dispose();
            throw;
        }

        async Task Fill(byte[] bytes, Rid target)
        {
            for (int start = 0; start < bytes.Length; start += transferBytes)
            {
                int offset = start, count = Math.Min(transferBytes, bytes.Length - start);
                await UploadBudget();
                await OnRenderThread(() =>
                {
                    var error = _rd!.BufferUpdate(target, (uint)offset, (uint)count, bytes.AsSpan(offset, count));
                    if (error != Error.Ok) throw new InvalidOperationException($"Geometry upload failed ({error}).");
                    return true;
                }, "RD.BufferUpdate");
            }
        }

        async ValueTask UploadBudget()
        {
            await yield();
            ulong current = Engine.GetProcessFrames();
            if (current == frame && budget.Elapsed.TotalMilliseconds >= (singleLayer ? 1 : 3))
            {
                var tree = (SceneTree)Engine.GetMainLoop();
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                current = Engine.GetProcessFrames();
                await yield();
            }
            if (current != frame)
            {
                frame = current;
                budget.Restart();
            }
        }
    }

    internal async Task PrepareGeometryAsync(GlomeBuffers scene, Func<ValueTask> yield,
        int batchBytes = 4 * 1024 * 1024)
    {
        var bindings = _program.CaptureSet1?.Invoke() ?? [];
        using var staged = await StageGeometryAsync(scene, yield, batchBytes, bindings);
        Rebuild(scene, null, "", staged, bindings);
    }
}
