using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace OTTLabs.Editor.MCP
{
    /// <summary>
    /// A mesh held as plain arrays: every vertex channel (positions, normals, tangents, colours, UV0-7 in their own
    /// dimension), bone weights with any number of influences, bind poses, blendshapes (sparse, all frames, with
    /// normal and tangent deltas) and the submeshes with their topology. Read from a Mesh, reindexed (subset or
    /// duplicated vertices) or appended to, and written back as a new Mesh. The avatar optimizer's mesh passes
    /// (decimate, merge, atlas, bone merge) work on this so none of them drops a channel.
    /// </summary>
    internal sealed class MeshBuffer
    {
        internal sealed class Frame
        {
            public float weight;
            public int[] index;
            public Vector3[] dv;
            public Vector3[] dn;
            public Vector3[] dt;
        }

        internal sealed class Shape
        {
            public string name;
            public List<Frame> frames = new List<Frame>();

            // Adds what the shape at this weight moves each vertex, between its frames as Unity blends them. Vertex i
            // lands on offset[i - start]; vertices outside the array are left out.
            public void AddOffset(float weight, Vector3[] offset, int start = 0)
            {
                if (frames.Count == 0 || weight == 0f) return;
                void Add(Frame f, float share)
                {
                    if (share == 0f) return;
                    for (int k = 0; k < f.index.Length; k++)
                    {
                        int v = f.index[k] - start;
                        if (v >= 0 && v < offset.Length) offset[v] += f.dv[k] * share;
                    }
                }
                int hi = 0;
                while (hi < frames.Count && frames[hi].weight < weight) hi++;
                if (hi == 0 || frames.Count == 1) Add(frames[0], frames[0].weight != 0f ? weight / frames[0].weight : 1f);
                else if (hi == frames.Count) Add(frames[hi - 1], 1f);
                else
                {
                    var lo = frames[hi - 1];
                    float t = (weight - lo.weight) / Mathf.Max(frames[hi].weight - lo.weight, 1e-6f);
                    Add(lo, 1f - t);
                    Add(frames[hi], t);
                }
            }
        }

        internal sealed class Sub
        {
            public MeshTopology topology = MeshTopology.Triangles;
            public int[] indices;
        }

        public string name;
        public int vertexCount;
        public Vector3[] positions;
        public Vector3[] normals;
        public Vector4[] tangents;
        public Color[] colors;
        public bool colors32;
        public Vector4[][] uvs = new Vector4[8][];
        public int[] uvDim = new int[8];
        public int[] boneStart;
        public BoneWeight1[] boneWeights;
        public Matrix4x4[] bindposes;
        public List<Shape> shapes = new List<Shape>();
        public List<Sub> subs = new List<Sub>();
        public Bounds bounds;

        public bool Skinned => boneStart != null;

        public int TriangleCount
        {
            get
            {
                int n = 0;
                foreach (var s in subs) if (s.topology == MeshTopology.Triangles) n += s.indices.Length / 3;
                return n;
            }
        }

        // -- Read ---------------------------------------------------------------------------------------

        public static MeshBuffer Read(Mesh mesh, bool withShapes = true)
        {
            var b = new MeshBuffer { name = mesh.name, vertexCount = mesh.vertexCount, bounds = mesh.bounds };
            int n = b.vertexCount;
            b.positions = mesh.vertices;
            if (mesh.HasVertexAttribute(VertexAttribute.Normal)) b.normals = mesh.normals;
            if (mesh.HasVertexAttribute(VertexAttribute.Tangent)) b.tangents = mesh.tangents;
            if (mesh.HasVertexAttribute(VertexAttribute.Color))
            {
                b.colors = mesh.colors;
                b.colors32 = mesh.GetVertexAttributeFormat(VertexAttribute.Color) == VertexAttributeFormat.UNorm8;
            }
            var list = new List<Vector4>(n);
            for (int ch = 0; ch < 8; ch++)
            {
                var attr = (VertexAttribute)((int)VertexAttribute.TexCoord0 + ch);
                if (!mesh.HasVertexAttribute(attr)) continue;
                b.uvDim[ch] = Mathf.Clamp(mesh.GetVertexAttributeDimension(attr), 2, 4);
                list.Clear();
                mesh.GetUVs(ch, list);
                if (list.Count != n) { b.uvDim[ch] = 0; continue; }
                b.uvs[ch] = list.ToArray();
            }

            var perVertex = mesh.GetBonesPerVertex();
            if (perVertex.Length == n && n > 0)
            {
                var all = mesh.GetAllBoneWeights();
                b.boneWeights = all.ToArray();
                b.boneStart = new int[n + 1];
                int at = 0;
                for (int i = 0; i < n; i++) { b.boneStart[i] = at; at += perVertex[i]; }
                b.boneStart[n] = at;
            }
            b.bindposes = mesh.bindposes;

            int shapeCount = withShapes ? mesh.blendShapeCount : 0;
            if (shapeCount > 0)
            {
                var dv = new Vector3[n];
                var dn = new Vector3[n];
                var dt = new Vector3[n];
                var idx = new List<int>();
                for (int s = 0; s < shapeCount; s++)
                {
                    var shape = new Shape { name = mesh.GetBlendShapeName(s) };
                    int frames = mesh.GetBlendShapeFrameCount(s);
                    for (int f = 0; f < frames; f++)
                    {
                        mesh.GetBlendShapeFrameVertices(s, f, dv, dn, dt);
                        idx.Clear();
                        bool anyN = false, anyT = false;
                        for (int i = 0; i < n; i++)
                        {
                            bool hasV = dv[i].x != 0f || dv[i].y != 0f || dv[i].z != 0f;
                            bool hasN = dn[i].x != 0f || dn[i].y != 0f || dn[i].z != 0f;
                            bool hasT = dt[i].x != 0f || dt[i].y != 0f || dt[i].z != 0f;
                            if (!hasV && !hasN && !hasT) continue;
                            idx.Add(i);
                            anyN |= hasN;
                            anyT |= hasT;
                        }
                        var frame = new Frame { weight = mesh.GetBlendShapeFrameWeight(s, f), index = idx.ToArray() };
                        frame.dv = new Vector3[frame.index.Length];
                        if (anyN) frame.dn = new Vector3[frame.index.Length];
                        if (anyT) frame.dt = new Vector3[frame.index.Length];
                        for (int k = 0; k < frame.index.Length; k++)
                        {
                            int i = frame.index[k];
                            frame.dv[k] = dv[i];
                            if (anyN) frame.dn[k] = dn[i];
                            if (anyT) frame.dt[k] = dt[i];
                        }
                        shape.frames.Add(frame);
                    }
                    b.shapes.Add(shape);
                }
            }

            for (int s = 0; s < mesh.subMeshCount; s++)
                b.subs.Add(new Sub { topology = mesh.GetTopology(s), indices = mesh.GetIndices(s, true) });
            return b;
        }

        // -- Write --------------------------------------------------------------------------------------

        public Mesh Build(bool recalculateBounds = false)
        {
            int n = vertexCount;
            var mesh = new Mesh { name = name };
            mesh.indexFormat = n > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;
            mesh.vertices = positions;
            if (normals != null) mesh.normals = normals;
            if (tangents != null) mesh.tangents = tangents;
            if (colors != null)
            {
                if (colors32)
                {
                    var c32 = new Color32[n];
                    for (int i = 0; i < n; i++) c32[i] = colors[i];
                    mesh.colors32 = c32;
                }
                else mesh.colors = colors;
            }
            for (int ch = 0; ch < 8; ch++)
            {
                if (uvs[ch] == null) continue;
                var src = uvs[ch];
                switch (uvDim[ch])
                {
                    case 2:
                    {
                        var v = new Vector2[n];
                        for (int i = 0; i < n; i++) v[i] = new Vector2(src[i].x, src[i].y);
                        mesh.SetUVs(ch, v);
                        break;
                    }
                    case 3:
                    {
                        var v = new Vector3[n];
                        for (int i = 0; i < n; i++) v[i] = new Vector3(src[i].x, src[i].y, src[i].z);
                        mesh.SetUVs(ch, v);
                        break;
                    }
                    default:
                        mesh.SetUVs(ch, src);
                        break;
                }
            }

            if (boneStart != null)
            {
                var per = new NativeArray<byte>(n, Allocator.Temp);
                var all = new NativeArray<BoneWeight1>(boneWeights.Length, Allocator.Temp);
                for (int i = 0; i < n; i++) per[i] = (byte)(boneStart[i + 1] - boneStart[i]);
                all.CopyFrom(boneWeights);
                mesh.SetBoneWeights(per, all);
                per.Dispose();
                all.Dispose();
            }
            if (bindposes != null && bindposes.Length > 0) mesh.bindposes = bindposes;

            mesh.subMeshCount = subs.Count;
            for (int s = 0; s < subs.Count; s++)
                mesh.SetIndices(subs[s].indices, subs[s].topology, s, false);

            if (shapes.Count > 0)
            {
                var dv = new Vector3[n];
                var dn = new Vector3[n];
                var dt = new Vector3[n];
                foreach (var shape in shapes)
                {
                    foreach (var frame in shape.frames)
                    {
                        for (int k = 0; k < frame.index.Length; k++)
                        {
                            int i = frame.index[k];
                            dv[i] = frame.dv[k];
                            if (frame.dn != null) dn[i] = frame.dn[k];
                            if (frame.dt != null) dt[i] = frame.dt[k];
                        }
                        mesh.AddBlendShapeFrame(shape.name, frame.weight, dv, frame.dn != null ? dn : null, frame.dt != null ? dt : null);
                        for (int k = 0; k < frame.index.Length; k++)
                        {
                            int i = frame.index[k];
                            dv[i] = Vector3.zero;
                            dn[i] = Vector3.zero;
                            dt[i] = Vector3.zero;
                        }
                    }
                }
            }

            if (recalculateBounds) mesh.RecalculateBounds();
            else mesh.bounds = bounds;
            return mesh;
        }

        // -- Reindex ------------------------------------------------------------------------------------

        /// <summary>
        /// The same mesh over another vertex list: vertex i of the result is vertex newToOld[i] of this one (a subset,
        /// a reordering, or with duplicates). Submeshes are taken from <paramref name="newSubs"/>, already in the new
        /// numbering.
        /// </summary>
        public MeshBuffer Reindex(int[] newToOld, List<Sub> newSubs)
        {
            int n = newToOld.Length;
            var b = new MeshBuffer
            {
                name = name, vertexCount = n, bounds = bounds, colors32 = colors32, bindposes = bindposes, subs = newSubs,
            };
            b.positions = Pick(positions, newToOld);
            b.normals = Pick(normals, newToOld);
            b.tangents = Pick(tangents, newToOld);
            b.colors = Pick(colors, newToOld);
            for (int ch = 0; ch < 8; ch++)
            {
                b.uvDim[ch] = uvDim[ch];
                b.uvs[ch] = Pick(uvs[ch], newToOld);
            }
            if (boneStart != null)
            {
                b.boneStart = new int[n + 1];
                int total = 0;
                for (int i = 0; i < n; i++) total += boneStart[newToOld[i] + 1] - boneStart[newToOld[i]];
                b.boneWeights = new BoneWeight1[total];
                int at = 0;
                for (int i = 0; i < n; i++)
                {
                    int o = newToOld[i];
                    b.boneStart[i] = at;
                    for (int k = boneStart[o]; k < boneStart[o + 1]; k++) b.boneWeights[at++] = boneWeights[k];
                }
                b.boneStart[n] = at;
            }

            if (shapes.Count > 0)
            {
                // old vertex -> its new copies
                var firstNew = new int[vertexCount];
                var nextNew = new int[n];
                for (int i = 0; i < vertexCount; i++) firstNew[i] = -1;
                for (int i = n - 1; i >= 0; i--)
                {
                    nextNew[i] = firstNew[newToOld[i]];
                    firstNew[newToOld[i]] = i;
                }
                var idx = new List<int>();
                var src = new List<int>();
                foreach (var shape in shapes)
                {
                    var copy = new Shape { name = shape.name };
                    foreach (var frame in shape.frames)
                    {
                        idx.Clear();
                        src.Clear();
                        for (int k = 0; k < frame.index.Length; k++)
                            for (int i = firstNew[frame.index[k]]; i >= 0; i = nextNew[i]) { idx.Add(i); src.Add(k); }
                        var f = new Frame { weight = frame.weight, index = idx.ToArray(), dv = new Vector3[idx.Count] };
                        if (frame.dn != null) f.dn = new Vector3[idx.Count];
                        if (frame.dt != null) f.dt = new Vector3[idx.Count];
                        for (int k = 0; k < idx.Count; k++)
                        {
                            f.dv[k] = frame.dv[src[k]];
                            if (f.dn != null) f.dn[k] = frame.dn[src[k]];
                            if (f.dt != null) f.dt[k] = frame.dt[src[k]];
                        }
                        copy.frames.Add(f);
                    }
                    b.shapes.Add(copy);
                }
            }
            return b;
        }

        private static T[] Pick<T>(T[] src, int[] newToOld)
        {
            if (src == null) return null;
            var dst = new T[newToOld.Length];
            for (int i = 0; i < dst.Length; i++) dst[i] = src[newToOld[i]];
            return dst;
        }

        /// <summary>Drops the vertices no submesh uses and renumbers the indices; returns how many went.</summary>
        public MeshBuffer Compact(out int removed)
        {
            var used = new bool[vertexCount];
            foreach (var s in subs)
                foreach (int i in s.indices) used[i] = true;
            var oldToNew = new int[vertexCount];
            var newToOld = new List<int>(vertexCount);
            for (int i = 0; i < vertexCount; i++)
            {
                if (used[i]) { oldToNew[i] = newToOld.Count; newToOld.Add(i); }
                else oldToNew[i] = -1;
            }
            removed = vertexCount - newToOld.Count;
            var newSubs = new List<Sub>(subs.Count);
            foreach (var s in subs)
            {
                var ind = new int[s.indices.Length];
                for (int k = 0; k < ind.Length; k++) ind[k] = oldToNew[s.indices[k]];
                newSubs.Add(new Sub { topology = s.topology, indices = ind });
            }
            return Reindex(newToOld.ToArray(), newSubs);
        }

        // -- Shape helpers ------------------------------------------------------------------------------

        public int ShapeIndex(string shapeName)
        {
            for (int i = 0; i < shapes.Count; i++) if (shapes[i].name == shapeName) return i;
            return -1;
        }

        /// <summary>The positions with the given blendshape weights applied (frame interpolation as Unity does it).</summary>
        public Vector3[] PosedPositions(float[] weights)
        {
            var p = (Vector3[])positions.Clone();
            if (weights == null) return p;
            for (int s = 0; s < shapes.Count && s < weights.Length; s++)
            {
                float w = weights[s];
                if (w == 0f) continue;
                var frames = shapes[s].frames;
                if (frames.Count == 0) continue;
                int hi = 0;
                while (hi < frames.Count - 1 && frames[hi].weight < w) hi++;
                if (hi == 0 || frames.Count == 1)
                {
                    float t = frames[0].weight != 0f ? w / frames[0].weight : 0f;
                    AddFrame(p, frames[0], t);
                }
                else
                {
                    var a = frames[hi - 1];
                    var b = frames[hi];
                    float t = Mathf.Approximately(b.weight, a.weight) ? 1f : (w - a.weight) / (b.weight - a.weight);
                    AddFrame(p, a, 1f - t);
                    AddFrame(p, b, t);
                }
            }
            return p;
        }

        private static void AddFrame(Vector3[] p, Frame f, float t)
        {
            if (t == 0f) return;
            for (int k = 0; k < f.index.Length; k++) p[f.index[k]] += f.dv[k] * t;
        }
    }
}
