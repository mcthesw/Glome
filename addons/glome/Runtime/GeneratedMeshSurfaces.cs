#nullable enable
using System;
using System.Collections.Generic;
using Godot;

namespace Glome;

// Generated triangle lists use Godot's default ArrayMesh format. Round-trip many
// surfaces in one submission so the device still does the exact normal encoding
// and attribute conversion used by SurfaceGetArrays on the authored meshes.
internal sealed class GeneratedMeshSurfaces
{
    private sealed record Draft(Mesh Mesh, int Index, Vector3[] Points, Vector3[] Normals, Vector2[] Uvs);
    private readonly List<Draft> _pending = [];
    internal readonly Dictionary<(Mesh, int), GlomeBaker.SurfaceData> Decoded = [];

    internal static void Add(ArrayMesh mesh, Material material, Vector3[] points, Vector3[] normals,
        Vector2[] uvs, GeneratedMeshSurfaces? capture)
    {
        int index = mesh.GetSurfaceCount();
        AddArrays(mesh, points, normals, uvs);
        mesh.SurfaceSetMaterial(index, material);
        if (capture != null) lock (capture._pending) capture._pending.Add(new(mesh, index, points, normals, uvs));
    }

    private static void AddArrays(ArrayMesh mesh, Vector3[] points, Vector3[] normals, Vector2[] uvs)
    {
        using var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = points;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
    }

    internal void Decode()
    {
        using var trace = FrameTrace.Time("Mesh.Decode");
        // A detached readback can wait for the render server. A packed batch
        // transports vertices once, retaining each surface's own decoded slice.
        const int batchVertices = 96 * 1024;
        for (int first = 0; first < _pending.Count;)
        {
            int end = first, count = 0;
            do { count += _pending[end++].Points.Length; }
            while (end < _pending.Count && count + _pending[end].Points.Length <= batchVertices);
            var points = new Vector3[count];
            var normals = new Vector3[count];
            var uvs = new Vector2[count];
            int at = 0;
            for (int i = first; i < end; i++)
            {
                var draft = _pending[i];
                draft.Points.CopyTo(points, at);
                draft.Normals.CopyTo(normals, at);
                draft.Uvs.CopyTo(uvs, at);
                at += draft.Points.Length;
            }
            using var batch = new ArrayMesh();
            AddArrays(batch, points, normals, uvs);
            using var arrays = batch.SurfaceGetArrays(0);
            var vertices = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
            var directions = arrays[(int)Mesh.ArrayType.Normal].AsVector3Array();
            var texCoords = arrays[(int)Mesh.ArrayType.TexUV].AsVector2Array();
            at = 0;
            for (int i = first; i < end; i++)
            {
                var draft = _pending[i];
                int next = at + draft.Points.Length;
                Decoded.Add((draft.Mesh, draft.Index), new(vertices[at..next], directions[at..next],
                    texCoords[at..next], [], false));
                at = next;
            }
            first = end;
        }
        _pending.Clear();
    }
}
