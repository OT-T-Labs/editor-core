using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using static OTTLabs.Editor.MCP.OTTLabsMCPSchema;

namespace OTTLabs.Editor.MCP
{
    /// <summary>
    /// Feeds a MeshBuffer to the MeshDecimator and builds the simplified buffer: which vertices are one point of the
    /// surface (same position, same motion), which of them differ in what the surface shows (UVs, colours, hard
    /// normals), the bone weight and blendshape data the cost reads, and the checks on the result.
    /// </summary>
    internal static class MeshDecimateTools
    {
        internal const string HidePrefix = "_OTTHide_";

        internal sealed class Settings
        {
            public float ratio = -1f;
            public int triangles = -1;
            public float maxError;
            public float skinWeight = 1f;
            public float shapeWeight = 0.25f;
            public bool lockBorders;
            public bool hardEdges = true;
            public float hardAngle = 30f;
            public HashSet<string> protectShapes;
            public bool[] lockedVertices;
            public Vector3[] shown;
            // Per submesh of the buffer (null for one that is not triangles), the region of each triangle; each
            // region keeps at most its regionTargets entry, and triangles and ratio are not used.
            public int[][] regions;
            public int[] regionTargets;
        }

        internal sealed class Outcome
        {
            public MeshBuffer mesh;
            public MeshDecimator.Result result;
            public bool hardEdges;
            public int target;
            public int verticesBefore;
            public JObject check;
            public double seconds;
            public bool cancelled;
        }

        public static bool IsHideShape(string name) =>
            name != null && (name.StartsWith(HidePrefix, StringComparison.Ordinal) || name.StartsWith("_VFHide_", StringComparison.Ordinal));

        public static int TargetFor(MeshBuffer src, Settings s)
        {
            int total = src.TriangleCount;
            if (s.regions != null && s.regionTargets != null)
            {
                var count = new int[s.regionTargets.Length];
                for (int i = 0; i < src.subs.Count && i < s.regions.Length; i++)
                    if (src.subs[i].topology == MeshTopology.Triangles && s.regions[i] != null)
                        foreach (int r in s.regions[i]) if (r >= 0 && r < count.Length) count[r]++;
                int sum = 0;
                for (int r = 0; r < count.Length; r++) sum += Math.Min(count[r], Math.Max(0, s.regionTargets[r]));
                return sum;
            }
            if (s.triangles >= 0) return Math.Min(total, s.triangles);
            if (s.ratio >= 0f) return Math.Min(total, Mathf.RoundToInt(total * Mathf.Clamp01(s.ratio)));
            return total;
        }

        // Where a renderer shows each vertex, in world space: the bones in their current pose and the blendshapes at
        // the renderer's weights. Simplification judges its damage there, not in the mesh's own coordinates: a part
        // can be modelled at another scale than it is shown (an eyeball as a unit sphere that its bind pose shrinks),
        // and a morph that is always on (a smaller head, other ears) reshapes what is seen. Hide shapes count at 0,
        // so a hidden piece is judged in the form it has when shown. The kept vertices keep their own data.
        internal static Vector3[] Shown(MeshBuffer src, Renderer r)
        {
            var local = (Vector3[])src.positions.Clone();
            var smr = r as SkinnedMeshRenderer;
            int count = smr != null && smr.sharedMesh != null ? smr.sharedMesh.blendShapeCount : 0;
            if (src.shapes != null)
                for (int s = 0; s < src.shapes.Count && s < count; s++)
                {
                    float w = smr.GetBlendShapeWeight(s);
                    if (w != 0f && !IsHideShape(src.shapes[s].name)) src.shapes[s].AddOffset(w, local);
                }
            var toWorld = r.transform.localToWorldMatrix;
            var bones = smr != null ? smr.bones : null;
            var shown = new Vector3[local.Length];
            if (bones == null || bones.Length == 0 || src.boneStart == null || src.bindposes == null)
            {
                for (int v = 0; v < local.Length; v++) shown[v] = toWorld.MultiplyPoint3x4(local[v]);
                return shown;
            }
            var skin = new Matrix4x4[src.bindposes.Length];
            for (int i = 0; i < skin.Length; i++)
                skin[i] = i < bones.Length && bones[i] != null ? bones[i].localToWorldMatrix * src.bindposes[i] : toWorld;
            for (int v = 0; v < local.Length; v++)
            {
                int from = src.boneStart[v], to = v + 1 < src.boneStart.Length ? src.boneStart[v + 1] : src.boneWeights.Length;
                Vector3 sum = Vector3.zero;
                float total = 0f;
                for (int k = from; k < to; k++)
                {
                    var w = src.boneWeights[k];
                    if (w.boneIndex < 0 || w.boneIndex >= skin.Length) continue;
                    sum += skin[w.boneIndex].MultiplyPoint3x4(local[v]) * w.weight;
                    total += w.weight;
                }
                shown[v] = total > 0f ? sum / total : toWorld.MultiplyPoint3x4(local[v]);
            }
            return shown;
        }

        public static Outcome Run(MeshBuffer src, Settings s, Func<bool> cancelled = null, Action<float> progress = null)
        {
            var watch = Stopwatch.StartNew();
            int n = src.vertexCount;
            var triSubs = new List<int>();
            for (int i = 0; i < src.subs.Count; i++)
                if (src.subs[i].topology == MeshTopology.Triangles) triSubs.Add(i);

            var input = new MeshDecimator.Input
            {
                positions = s.shown != null && s.shown.Length == n ? s.shown : src.positions,
                normals = src.normals,
                triangles = triSubs.Select(i => src.subs[i].indices).ToArray(),
            };
            if (src.uvs[0] != null)
            {
                input.uv = new Vector2[n];
                for (int i = 0; i < n; i++) input.uv[i] = new Vector2(src.uvs[0][i].x, src.uvs[0][i].y);
            }
            float diag = Diagonal(src.positions);
            BuildSkin(src, input);
            BuildShapes(src, input);
            input.weld = BuildWeld(src, input, diag);
            input.locked = BuildLocks(src, s, diag);

            int target = TargetFor(src, s);
            var options = new MeshDecimator.Options
            {
                targetTriangles = target, maxError = s.maxError, skinWeight = s.skinWeight, shapeWeight = s.shapeWeight,
                lockBorders = s.lockBorders, cancelled = cancelled, progress = progress,
            };
            if (s.regions != null && s.regionTargets != null)
            {
                if (s.regions.Length != src.subs.Count) throw new ArgumentException("regions needs one entry per submesh");
                input.region = triSubs.Select(i => s.regions[i] ?? new int[src.subs[i].indices.Length / 3]).ToArray();
                options.regionTargets = s.regionTargets;
            }

            bool hard = s.hardEdges && src.normals != null;
            input.attr = BuildAttr(src, input.weld, hard, s.hardAngle);
            var result = MeshDecimator.Run(input, options);
            // A mesh shaded flat is all hard edges: nothing may move. Give the normals up as a seam then.
            if (hard && result.stopped == "exhausted" && result.trianglesAfter > target)
            {
                input.attr = BuildAttr(src, input.weld, false, s.hardAngle);
                var soft = MeshDecimator.Run(input, options);
                if (soft.trianglesAfter < result.trianglesAfter) { result = soft; hard = false; }
            }

            var newSubs = new List<MeshBuffer.Sub>(src.subs.Count);
            int k = 0;
            for (int i = 0; i < src.subs.Count; i++)
            {
                if (src.subs[i].topology == MeshTopology.Triangles)
                    newSubs.Add(new MeshBuffer.Sub { topology = MeshTopology.Triangles, indices = result.triangles[k++] });
                else newSubs.Add(src.subs[i]);
            }
            var loose = new MeshBuffer
            {
                name = src.name, vertexCount = n, positions = src.positions, normals = src.normals, tangents = src.tangents,
                colors = src.colors, colors32 = src.colors32, uvs = src.uvs, uvDim = src.uvDim, boneStart = src.boneStart,
                boneWeights = src.boneWeights, bindposes = src.bindposes, shapes = src.shapes, subs = newSubs, bounds = src.bounds,
            };
            var packed = loose.Compact(out _);

            var before = Topology(input.triangles, input.weld);
            var after = Topology(result.triangles, input.weld);
            var check = new JObject
            {
                ["borderLoopsBefore"] = before.loops, ["borderLoopsAfter"] = after.loops,
                ["nonManifoldEdgesBefore"] = before.nonManifold, ["nonManifoldEdgesAfter"] = after.nonManifold,
                ["ok"] = after.loops <= before.loops && after.nonManifold <= before.nonManifold,
            };
            return new Outcome
            {
                mesh = packed, result = result, hardEdges = hard, target = target, verticesBefore = n, check = check,
                seconds = watch.Elapsed.TotalSeconds, cancelled = result.stopped == "cancelled",
            };
        }

        public static JObject Report(Outcome o)
        {
            var r = o.result;
            var j = new JObject
            {
                ["trianglesBefore"] = r.trianglesBefore, ["trianglesAfter"] = r.trianglesAfter, ["target"] = o.target,
                ["verticesBefore"] = o.verticesBefore, ["verticesAfter"] = o.mesh.vertexCount,
                ["ratio"] = r.trianglesBefore > 0 ? Math.Round((double)r.trianglesAfter / r.trianglesBefore, 4) : 1.0,
                ["stopped"] = r.stopped, ["collapses"] = r.collapses, ["maxError"] = Math.Round(r.maxError, 6),
                ["hardEdges"] = o.hardEdges,
                ["points"] = new JObject
                {
                    ["total"] = r.points, ["locked"] = r.lockedPoints, ["corners"] = r.cornerPoints, ["onLines"] = r.linePoints,
                },
                ["check"] = o.check,
                ["seconds"] = Math.Round(o.seconds, 2),
            };
            if (r.droppedDegenerate > 0) j["droppedDegenerate"] = r.droppedDegenerate;
            if (r.regionAfter != null && r.regionAfter.Length > 1)
                j["regions"] = new JArray(r.regionAfter.Select((after, i) => (JToken)new JObject
                {
                    ["before"] = r.regionBefore[i], ["after"] = after,
                }).ToArray());
            if (r.stopped == "exhausted" && r.trianglesAfter > o.target)
                j["note"] = "Stopped above the target: every remaining collapse would move a border, seam or corner, fold a face, " +
                            "or exceed maxError. points shows how many points are fixed.";
            return j;
        }

        // -- Inputs -------------------------------------------------------------------------------------

        private static float Diagonal(Vector3[] positions)
        {
            if (positions.Length == 0) return 0f;
            var min = positions[0];
            var max = positions[0];
            for (int i = 1; i < positions.Length; i++) { min = Vector3.Min(min, positions[i]); max = Vector3.Max(max, positions[i]); }
            return (max - min).magnitude;
        }

        private static void BuildSkin(MeshBuffer src, MeshDecimator.Input input)
        {
            if (src.boneStart == null) return;
            int n = src.vertexCount;
            var start = new int[n + 1];
            var bone = new List<int>(src.boneWeights.Length);
            var weight = new List<float>(src.boneWeights.Length);
            var tmp = new List<BoneWeight1>(8);
            for (int v = 0; v < n; v++)
            {
                start[v] = bone.Count;
                tmp.Clear();
                for (int k = src.boneStart[v]; k < src.boneStart[v + 1]; k++)
                    if (src.boneWeights[k].weight > 0f) tmp.Add(src.boneWeights[k]);
                tmp.Sort((a, b) => a.boneIndex.CompareTo(b.boneIndex));
                for (int k = 0; k < tmp.Count; k++)
                {
                    if (k > 0 && tmp[k].boneIndex == tmp[k - 1].boneIndex) { weight[weight.Count - 1] += tmp[k].weight; continue; }
                    bone.Add(tmp[k].boneIndex);
                    weight.Add(tmp[k].weight);
                }
            }
            start[n] = bone.Count;
            input.skinStart = start;
            input.skinBone = bone.ToArray();
            input.skinWeight = weight.ToArray();
        }

        // Per vertex the delta of every blendshape at full weight, in shape order. Hide shapes collapse a whole
        // piece onto a point and say nothing about how it deforms, so they stay out.
        private static void BuildShapes(MeshBuffer src, MeshDecimator.Input input)
        {
            if (src.shapes.Count == 0) return;
            int n = src.vertexCount;
            var counts = new int[n + 1];
            var used = new List<MeshBuffer.Frame>();
            foreach (var shape in src.shapes)
            {
                if (shape.frames.Count == 0 || IsHideShape(shape.name)) { used.Add(null); continue; }
                var frame = shape.frames[shape.frames.Count - 1];
                used.Add(frame);
                foreach (int i in frame.index) counts[i]++;
            }
            var start = new int[n + 1];
            int total = 0;
            for (int v = 0; v < n; v++) { start[v] = total; total += counts[v]; }
            start[n] = total;
            if (total == 0) return;
            var id = new int[total];
            var delta = new Vector3[total];
            var at = (int[])start.Clone();
            for (int s = 0; s < used.Count; s++)
            {
                var frame = used[s];
                if (frame == null) continue;
                for (int k = 0; k < frame.index.Length; k++)
                {
                    int slot = at[frame.index[k]]++;
                    id[slot] = s;
                    delta[slot] = frame.dv[k];
                }
            }
            input.shapeStart = start;
            input.shapeId = id;
            input.shapeDelta = delta;
        }

        // Vertices are one point when they sit at the same place, face the same side and move alike (bone weights,
        // blendshape deltas). The back of a two-sided sheet and coincident vertices that part under a blendshape
        // (closed lips) stay apart.
        private static int[] BuildWeld(MeshBuffer src, MeshDecimator.Input input, float diag)
        {
            int n = src.vertexCount;
            double q = Math.Max(diag * 1e-6, 1e-9);
            double shapeTol = Math.Max((double)diag * diag * 1e-10, 1e-18);
            var buckets = new Dictionary<(long, long, long), int>(n);
            var weld = new int[n];
            var nextRep = new int[n];
            for (int v = 0; v < n; v++)
            {
                var p = src.positions[v];
                var key = ((long)Math.Round(p.x / q), (long)Math.Round(p.y / q), (long)Math.Round(p.z / q));
                if (!buckets.TryGetValue(key, out int head))
                {
                    buckets[key] = v;
                    weld[v] = v;
                    nextRep[v] = -1;
                    continue;
                }
                int found = -1;
                for (int r = head; r >= 0; r = nextRep[r])
                {
                    if (src.normals != null && Vector3.Dot(src.normals[v], src.normals[r]) < -0.7f) continue;
                    if (input.skinStart != null && SkinDiff(input, v, r) > 1e-4) continue;
                    if (input.shapeStart != null && ShapeDiff(input, v, r) > shapeTol) continue;
                    found = r;
                    break;
                }
                if (found >= 0) weld[v] = found;
                else { weld[v] = v; nextRep[v] = head; buckets[key] = v; }
            }
            return weld;
        }

        // Within a point, the vertices that show the same thing get one id: equal UVs (every channel), equal colour,
        // and with hard edges a normal within the angle.
        private static int[] BuildAttr(MeshBuffer src, int[] weld, bool hardEdges, float hardAngle)
        {
            int n = src.vertexCount;
            var attr = new int[n];
            var head = new int[n];
            var next = new int[n];
            for (int i = 0; i < n; i++) head[i] = -1;
            float cos = Mathf.Cos(Mathf.Clamp(hardAngle, 0f, 180f) * Mathf.Deg2Rad);
            for (int v = 0; v < n; v++)
            {
                int point = weld[v];
                int found = -1;
                for (int r = head[point]; r >= 0; r = next[r])
                    if (SameAttr(src, v, r, hardEdges, cos)) { found = r; break; }
                if (found >= 0) { attr[v] = found; continue; }
                attr[v] = v;
                next[v] = head[point];
                head[point] = v;
            }
            return attr;
        }

        private static bool SameAttr(MeshBuffer src, int a, int b, bool hardEdges, float cos)
        {
            for (int ch = 0; ch < 8; ch++)
            {
                var uv = src.uvs[ch];
                if (uv == null) continue;
                var d = uv[a] - uv[b];
                if (Mathf.Abs(d.x) > 1e-5f || Mathf.Abs(d.y) > 1e-5f || Mathf.Abs(d.z) > 1e-5f || Mathf.Abs(d.w) > 1e-5f) return false;
            }
            if (src.colors != null)
            {
                var d = src.colors[a] - src.colors[b];
                const float tol = 1f / 512f;
                if (Mathf.Abs(d.r) > tol || Mathf.Abs(d.g) > tol || Mathf.Abs(d.b) > tol || Mathf.Abs(d.a) > tol) return false;
            }
            if (hardEdges && src.normals != null && Vector3.Dot(src.normals[a], src.normals[b]) < cos) return false;
            return true;
        }

        private static bool[] BuildLocks(MeshBuffer src, Settings s, float diag)
        {
            bool[] locked = s.lockedVertices != null && s.lockedVertices.Length == src.vertexCount ? (bool[])s.lockedVertices.Clone() : null;
            if (s.protectShapes == null || s.protectShapes.Count == 0) return locked;
            float eps = Mathf.Max(diag * 1e-5f, 1e-7f);
            foreach (var shape in src.shapes)
            {
                if (!s.protectShapes.Contains(shape.name)) continue;
                if (locked == null) locked = new bool[src.vertexCount];
                foreach (var frame in shape.frames)
                    for (int k = 0; k < frame.index.Length; k++)
                        if (frame.dv[k].sqrMagnitude > eps * eps) locked[frame.index[k]] = true;
            }
            return locked;
        }

        private static double SkinDiff(MeshDecimator.Input input, int u, int v)
        {
            int i = input.skinStart[u], ie = input.skinStart[u + 1];
            int j = input.skinStart[v], je = input.skinStart[v + 1];
            double sum = 0;
            while (i < ie || j < je)
            {
                int bi = i < ie ? input.skinBone[i] : int.MaxValue;
                int bj = j < je ? input.skinBone[j] : int.MaxValue;
                double d;
                if (bi == bj) { d = input.skinWeight[i] - input.skinWeight[j]; i++; j++; }
                else if (bi < bj) { d = input.skinWeight[i]; i++; }
                else { d = input.skinWeight[j]; j++; }
                sum += d * d;
            }
            return sum;
        }

        private static double ShapeDiff(MeshDecimator.Input input, int u, int v)
        {
            int i = input.shapeStart[u], ie = input.shapeStart[u + 1];
            int j = input.shapeStart[v], je = input.shapeStart[v + 1];
            double sum = 0;
            while (i < ie || j < je)
            {
                int si = i < ie ? input.shapeId[i] : int.MaxValue;
                int sj = j < je ? input.shapeId[j] : int.MaxValue;
                Vector3 d;
                if (si == sj) { d = input.shapeDelta[i] - input.shapeDelta[j]; i++; j++; }
                else if (si < sj) { d = input.shapeDelta[i]; i++; }
                else { d = input.shapeDelta[j]; j++; }
                sum += (double)d.x * d.x + (double)d.y * d.y + (double)d.z * d.z;
            }
            return sum;
        }

        // -- Checks -------------------------------------------------------------------------------------

        // Border loops (connected runs of edges with one face) and edges with more than two faces, over points.
        internal static (int loops, int nonManifold, int borderEdges) Topology(int[][] triangles, int[] weld)
        {
            var edges = new Dictionary<long, int>();
            foreach (var tris in triangles)
            {
                for (int i = 0; i + 2 < tris.Length; i += 3)
                {
                    int a = weld[tris[i]], b = weld[tris[i + 1]], c = weld[tris[i + 2]];
                    if (a == b || b == c || a == c) continue;
                    Count(edges, a, b);
                    Count(edges, b, c);
                    Count(edges, c, a);
                }
            }
            var parent = new Dictionary<int, int>();
            int nonManifold = 0, border = 0;
            foreach (var kv in edges)
            {
                if (kv.Value > 2) { nonManifold++; continue; }
                if (kv.Value != 1) continue;
                border++;
                int a = (int)(kv.Key >> 32), b = (int)(kv.Key & 0xffffffffL);
                Union(parent, a, b);
            }
            int loops = 0;
            foreach (int key in parent.Keys.ToList()) if (Find(parent, key) == key) loops++;
            return (loops, nonManifold, border);
        }

        private static void Count(Dictionary<long, int> edges, int a, int b)
        {
            long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
            edges.TryGetValue(key, out int c);
            edges[key] = c + 1;
        }

        private static int Find(Dictionary<int, int> parent, int x)
        {
            if (!parent.TryGetValue(x, out int p)) { parent[x] = x; return x; }
            while (p != x)
            {
                int gp = parent[p];
                parent[x] = gp;
                x = p;
                p = gp;
            }
            return x;
        }

        private static void Union(Dictionary<int, int> parent, int a, int b)
        {
            int ra = Find(parent, a), rb = Find(parent, b);
            if (ra != rb) parent[ra] = rb;
        }
    }

    /// <summary>mesh/decimate: simplify one mesh into a new mesh asset on a worker thread.</summary>
    internal sealed class OTTLabsMCPMeshDecimateModule : IMcpModule, IMcpModuleRules
    {
        private static readonly Dictionary<string, JObject> _annotations = new Dictionary<string, JObject>
        {
            ["mesh/decimate"] = OTTLabsMCPSchema.Annotations("Decimate Mesh", readOnly: false, destructive: true, idempotent: false, openWorld: false),
        };

        public IReadOnlyDictionary<string, JObject> Annotations => _annotations;

        private static readonly Dictionary<string, (string when, Func<JObject, bool> defers)> _deferring =
            new Dictionary<string, (string when, Func<JObject, bool> defers)>(StringComparer.OrdinalIgnoreCase)
        {
            ["mesh/decimate"] = ("always", p => true),
        };

        public IReadOnlyDictionary<string, (string when, Func<JObject, bool> defers)> Deferring => _deferring;

        public IEnumerable<string> SceneWriters => Array.Empty<string>();

        // The settings of the simplifier itself, shared with avatar/decimate.
        internal static JObject DecimateProps(JObject extra)
        {
            var props = new JObject
            {
                ["ratio"]         = Num("Share of triangles to keep (0..1)"),
                ["triangles"]     = Int("Or the triangle count to reach"),
                ["maxError"]      = Num("Largest deviation per collapse, relative to the bounding box diagonal (default none)"),
                ["skinWeight"]    = Num("Cost of differing bone weights (default 1)"),
                ["shapeWeight"]   = Num("Cost of differing blendshape deltas (default 0.25)"),
                ["lockBorders"]   = Bool("Keep open border vertices (default false)"),
                ["hardEdges"]     = Bool("Hard normal edges are seams (default true)"),
                ["hardAngle"]     = Num("Degrees from which normals count as a hard edge (default 30)"),
                ["protectShapes"] = StrArr("Blendshapes whose moving vertices are all kept"),
            };
            foreach (var prop in extra.Properties()) props[prop.Name] = prop.Value;
            return props;
        }

        private static JObject Returns(JObject tool, string returns) { tool["returns"] = returns; return tool; }

        public IEnumerable<JObject> Tools()
        {
            yield return Returns(T("mesh_decimate", "mesh/decimate",
                "Simplify a mesh to a ratio or triangle count into a NEW mesh asset. Edges collapse onto existing vertices: UVs, " +
                "normals, colours, bone weights and blendshapes are kept; seams, hard edges, borders and material borders only " +
                "simplify along themselves; vertices that bones or blendshapes move differently cost more to merge. Given a " +
                "path, the damage is judged where the renderer shows the mesh: bones in their pose, blendshapes at their weights.",
                Schema(null, DecimateProps(new JObject
                {
                    ["path"]      = Str("Scene object with the mesh"),
                    ["assetPath"] = Str("Or the mesh asset (meshName for one mesh of a model)"),
                    ["meshName"]  = Str("Mesh name inside assetPath"),
                    ["folder"]    = Str("Folder for the new asset (default Assets/Decimated)"),
                    ["name"]      = Str("Name of the new asset"),
                    ["assign"]    = Bool("Put the new mesh on the object at path (default true)"),
                    ["timeoutMs"] = Int("Longest wait (default 300000)"),
                }))),
                "{mesh, assetPath, source, trianglesBefore, trianglesAfter, target, verticesBefore, verticesAfter, stopped (target | exhausted), " +
                "maxError, hardEdges, points{total, locked, corners, onLines}, check{borderLoopsBefore, borderLoopsAfter, ok}, assignedTo?, note?}");
        }

        public bool TryHandle(string path, JObject p, out string result)
        {
            if (path == "mesh/decimate") { result = Decimate(p); return true; }
            result = null;
            return false;
        }

        internal static string ParseSettings(JObject p, out MeshDecimateTools.Settings s)
        {
            s = new MeshDecimateTools.Settings();
            if (p["ratio"] != null) s.ratio = p["ratio"].Value<float>();
            if (p["triangles"] != null) s.triangles = p["triangles"].Value<int>();
            if (p["maxError"] != null) s.maxError = Mathf.Max(0f, p["maxError"].Value<float>());
            if (p["skinWeight"] != null) s.skinWeight = Mathf.Max(0f, p["skinWeight"].Value<float>());
            if (p["shapeWeight"] != null) s.shapeWeight = Mathf.Max(0f, p["shapeWeight"].Value<float>());
            if (p["lockBorders"] != null) s.lockBorders = p["lockBorders"].Value<bool>();
            if (p["hardEdges"] != null) s.hardEdges = p["hardEdges"].Value<bool>();
            if (p["hardAngle"] != null) s.hardAngle = p["hardAngle"].Value<float>();
            if (p["protectShapes"] is JArray shapes) s.protectShapes = new HashSet<string>(shapes.Select(x => x.ToString()));
            if (s.ratio >= 0f && s.triangles >= 0) return "Give ratio or triangles, not both";
            if (s.ratio > 1f) return "ratio is a fraction between 0 and 1";
            return null;
        }

        private static string Decimate(JObject p)
        {
            string err = ParseSettings(p, out var settings);
            if (err != null) return MCPEnvelope.Error(err, McpReason.InvalidParams, false);
            if (settings.ratio < 0f && settings.triangles < 0 && settings.maxError <= 0f)
                return MCPEnvelope.Error("Give ratio, triangles or maxError", McpReason.InvalidParams, false);

            GameObject go = null;
            Mesh mesh;
            var assetPath = p["assetPath"]?.ToString();
            if (!string.IsNullOrEmpty(assetPath))
            {
                var meshName = p["meshName"]?.ToString();
                mesh = string.IsNullOrEmpty(meshName)
                    ? AssetDatabase.LoadAssetAtPath<Mesh>(assetPath) ?? AssetDatabase.LoadAllAssetsAtPath(assetPath).OfType<Mesh>().FirstOrDefault()
                    : AssetDatabase.LoadAllAssetsAtPath(assetPath).OfType<Mesh>().FirstOrDefault(x => x.name == meshName);
                if (mesh == null) return MCPEnvelope.Error("No mesh in " + assetPath, McpReason.NotFound, false);
            }
            else
            {
                var scenePath = p["path"]?.ToString();
                if (string.IsNullOrEmpty(scenePath)) return MCPEnvelope.Error("path or assetPath is required", McpReason.InvalidParams, false);
                go = MCPValueConverter.FindSceneObject(scenePath);
                if (go == null) return MCPEnvelope.Error("Object not found: " + scenePath, McpReason.NotFound, false);
                mesh = OTTLabsMCPAvatarMeshes.MeshOf(go);
                if (mesh == null) return MCPEnvelope.Error("No mesh on " + scenePath + " (MeshFilter or SkinnedMeshRenderer)", McpReason.NotFound, false);
            }

            MeshBuffer buffer;
            try { buffer = OTTLabsMCPAvatarMeshes.Read(mesh); }
            catch (Exception ex) { return MCPEnvelope.Error("Could not read mesh '" + mesh.name + "': " + ex.Message, McpReason.Internal, false); }
            if (settings.ratio < 0f && settings.triangles < 0) settings.triangles = 0;
            var renderer = go != null ? go.GetComponent<Renderer>() : null;
            if (renderer != null && OTTLabsMCPAvatarMeshes.MeshOf(go) == mesh) settings.shown = MeshDecimateTools.Shown(buffer, renderer);

            bool cancel = false;
            float progress = 0f;
            var task = Task.Run(() => MeshDecimateTools.Run(buffer, settings, () => cancel, f => progress = f));
            float timeout = Mathf.Clamp((p["timeoutMs"]?.Value<int>() ?? 300000) / 1000f, 1f, 3600f);
            bool assign = go != null && (p["assign"]?.Value<bool>() ?? true);
            string folder = p["folder"]?.ToString();
            string name = p["name"]?.ToString();
            var source = mesh;
            OTTLabsMCPDeferrals.Defer(
                isDone: () => task.IsCompleted,
                buildResult: () =>
                {
                    if (task.IsFaulted)
                        return MCPEnvelope.Error("Decimation failed: " + (task.Exception?.GetBaseException().Message ?? "unknown"), McpReason.Internal, false);
                    var outcome = task.Result;
                    if (outcome.cancelled) return MCPEnvelope.Error("Decimation cancelled", McpReason.WaitElapsed, true);
                    var report = MeshDecimateTools.Report(outcome);
                    outcome.mesh.name = string.IsNullOrEmpty(name) ? source.name + " " + outcome.result.trianglesAfter : name;
                    var built = outcome.mesh.Build();
                    string saved = OTTLabsMCPAvatarMeshes.SaveAsset(built, string.IsNullOrEmpty(folder) ? "Assets/Decimated" : folder, built.name, ".asset");
                    report["mesh"] = built.name;
                    report["assetPath"] = saved;
                    report["source"] = AssetDatabase.GetAssetPath(source);
                    if (assign && go != null)
                    {
                        OTTLabsMCPAvatarMeshes.AssignMesh(go, built, true);
                        report["assignedTo"] = OTTLabsMCPSceneUtil.PathOf(go.transform);
                    }
                    return MCPEnvelope.Ok(report);
                },
                timeoutSec: timeout,
                onTimeout: () =>
                {
                    cancel = true;
                    return MCPEnvelope.Error("The wait ran out before the mesh was simplified; nothing was written. Call again with a " +
                                             "longer wait (jobs/start, or a streaming MCP call).", McpReason.WaitElapsed, true);
                },
                progressMessage: () => "simplifying " + source.name + " " + Mathf.RoundToInt(progress * 100f) + "%",
                onCancel: () => cancel = true);
            return null;
        }
    }
}
