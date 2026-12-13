#nullable enable
using System;
using System.Threading.Tasks;

namespace Glome.Core;

// Only the sorted static partition is reusable. Movable mesh partitions and
// collision proxy replacements belong to the new scene instance.
internal sealed record StaticMeshBake(GeodesicTriangle[] Faces, CapNode[] Nodes);
internal sealed class StaticContactBake
{
    internal readonly CollisionFace[] Faces;
    internal readonly CapNode[] Nodes;
    internal readonly double[] NodeSin, FaceSin, FaceChord;

    internal static StaticContactBake Build(CollisionFace[] faces)
    {
        var nodes = CapBvhBuilder.Build(Array.ConvertAll(faces, f => f.Triangle), faces);
        return new(faces, nodes);
    }

    internal StaticContactBake(CollisionFace[] faces, CapNode[] nodes)
    {
        Faces = faces;
        Nodes = nodes;
        NodeSin = Array.ConvertAll(nodes, n => Math.Sqrt(Math.Max(0, 1 - n.Cap.CosAlpha * n.Cap.CosAlpha)));
        FaceSin = new double[faces.Length];
        FaceChord = new double[faces.Length];
        void Prepare(int first, int end)
        {
            for (int i = first; i < end; i++)
            {
                double cos = faces[i].Triangle.Cap.CosAlpha;
                FaceSin[i] = Math.Sqrt(Math.Max(0, 1 - cos * cos));
                FaceChord[i] = Math.Sqrt(Math.Max(0, 2 - 2 * cos));
            }
        }
        const int batch = 4096;
        if (faces.Length <= batch) Prepare(0, faces.Length);
        else Parallel.For(0, (faces.Length + batch - 1) / batch,
            i => Prepare(i * batch, Math.Min(faces.Length, (i + 1) * batch)));
    }
}
