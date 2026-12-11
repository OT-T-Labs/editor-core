using System;
using System.Collections.Generic;
using UnityEngine;

namespace OTTLabs.Editor.MCP
{
    /// <summary>
    /// Mesh simplification by half-edge collapse with quadric error metrics. A collapse moves one point of the
    /// surface onto a neighbouring one, so the result uses a subset of the input vertices: UVs, normals, colours,
    /// bone weights and blendshape deltas are never interpolated and no vertex can leave the surface.
    ///
    /// The surface is read as points (the vertices that share a position and move alike, the caller's weld ids) with
    /// one or more attribute values each (the vertices). An edge between two faces whose vertices differ at an end is
    /// a seam, an edge with one face a border, an edge between two submeshes a material border. A point on none of
    /// them collapses freely, a point on exactly two of the same kind only along that line (both sides of a seam
    /// together), every other point stays. The cost is the quadric error at the target plus what the collapse would
    /// change in motion: the difference in bone weights and in blendshape deltas of the two points. Where the faces
    /// around a collapse are smaller than the mesh's usual, the cost counts the usual area instead: a thin ring or
    /// a fine wire is not used up only because its faces are small.
    ///
    /// With regions every triangle belongs to one, and each region has a target of its own: a collapse is taken only
    /// while its region is above its target, and a point whose faces lie in two regions stays, so the line between
    /// them holds.
    ///
    /// Pure computation on arrays: no Unity objects, safe on a worker thread.
    /// </summary>
    internal static class MeshDecimator
    {
        internal sealed class Input
        {
            public Vector3[] positions;
            public Vector3[] normals;
            public Vector2[] uv;
            public int[][] triangles;
            public int[] weld;
            public int[] attr;
            public bool[] locked;
            public int[] skinStart;
            public int[] skinBone;
            public float[] skinWeight;
            public int[] shapeStart;
            public int[] shapeId;
            public Vector3[] shapeDelta;
            // Per submesh, the region of each of its triangles; null: one region.
            public int[][] region;
        }

        internal sealed class Options
        {
            public int targetTriangles;
            // With Input.region: the triangles each region keeps at most (targetTriangles is not used).
            public int[] regionTargets;
            public float maxError;
            public float skinWeight = 1f;
            public float shapeWeight = 0.25f;
            public float borderWeight = 10f;
            public float seamWeight = 2f;
            public bool lockBorders;
            public float flipDot = 0.2f;
            public Func<bool> cancelled;
            public Action<float> progress;
        }

        internal sealed class Result
        {
            public int[][] triangles;
            public int trianglesBefore;
            public int trianglesAfter;
            public int collapses;
            public float maxError;
            public int points;
            public int lockedPoints;
            public int cornerPoints;
            public int linePoints;
            public int droppedDegenerate;
            public string stopped;
            public int[] regionBefore;
            public int[] regionAfter;
        }

        public static Result Run(Input input, Options options) => new Solver(input, options).Solve();

        private struct Quadric
        {
            public double a2, ab, ac, ad, b2, bc, bd, c2, cd, d2;

            public void AddPlane(double a, double b, double c, double d, double w)
            {
                a2 += w * a * a; ab += w * a * b; ac += w * a * c; ad += w * a * d;
                b2 += w * b * b; bc += w * b * c; bd += w * b * d;
                c2 += w * c * c; cd += w * c * d;
                d2 += w * d * d;
            }

            public void Add(ref Quadric o)
            {
                a2 += o.a2; ab += o.ab; ac += o.ac; ad += o.ad;
                b2 += o.b2; bc += o.bc; bd += o.bd;
                c2 += o.c2; cd += o.cd;
                d2 += o.d2;
            }

            public double Eval(double x, double y, double z) =>
                a2 * x * x + 2 * ab * x * y + 2 * ac * x * z + 2 * ad * x +
                b2 * y * y + 2 * bc * y * z + 2 * bd * y +
                c2 * z * z + 2 * cd * z + d2;
        }

        private struct Candidate
        {
            public double cost;
            public int a, b, sa, sb;
        }

        private sealed class Heap
        {
            private Candidate[] _items = new Candidate[1024];
            public int Count;

            public void Push(Candidate c)
            {
                if (Count == _items.Length) Array.Resize(ref _items, Count * 2);
                int i = Count++;
                while (i > 0)
                {
                    int parent = (i - 1) >> 1;
                    if (_items[parent].cost <= c.cost) break;
                    _items[i] = _items[parent];
                    i = parent;
                }
                _items[i] = c;
            }

            public Candidate Pop()
            {
                var top = _items[0];
                var last = _items[--Count];
                int i = 0;
                while (true)
                {
                    int child = 2 * i + 1;
                    if (child >= Count) break;
                    if (child + 1 < Count && _items[child + 1].cost < _items[child].cost) child++;
                    if (last.cost <= _items[child].cost) break;
                    _items[i] = _items[child];
                    i = child;
                }
                if (Count > 0) _items[i] = last;
                return top;
            }

            public void Filter(Func<Candidate, bool> keep)
            {
                int n = 0;
                for (int i = 0; i < Count; i++)
                    if (keep(_items[i])) _items[n++] = _items[i];
                Count = n;
                for (int i = (Count >> 1) - 1; i >= 0; i--)
                {
                    var item = _items[i];
                    int at = i;
                    while (true)
                    {
                        int child = 2 * at + 1;
                        if (child >= Count) break;
                        if (child + 1 < Count && _items[child + 1].cost < _items[child].cost) child++;
                        if (item.cost <= _items[child].cost) break;
                        _items[at] = _items[child];
                        at = child;
                    }
                    _items[at] = item;
                }
            }
        }

        private sealed class Solver
        {
            private const byte Interior = 0, Line = 1, Corner = 2, Locked = 3;
            private const int Border = 1, Seam = 2, Material = 4, NonManifold = 8;

            private readonly Input _in;
            private readonly Options _opt;

            private int _pCount, _fCount, _live;
            private int[] _cls, _rep;
            private double[] _px, _py, _pz;
            private double _diag;
            private int[] _fv, _fp, _fsub, _attached;
            private bool[] _falive, _isAttached;
            private List<int>[] _faces;
            private Quadric[] _q;
            private double[] _area;
            private double _areaFloor;
            private byte[] _kind;
            private int[] _lineA, _lineB, _stampSrc, _stampDst;
            private bool[] _forceLock, _alive;
            private int[] _freg, _preg, _regLive, _regTarget;
            private int _open;
            private readonly Heap _heap = new Heap();

            private int[] _mark, _mark2, _slot;
            private int _epoch;
            private readonly List<int> _nb = new List<int>();
            private readonly List<int> _nbCount = new List<int>();
            private readonly List<int> _nbF0 = new List<int>();
            private readonly List<int> _nbF1 = new List<int>();
            private readonly List<int> _nbMask = new List<int>();

            private readonly List<int> _dying = new List<int>();
            private readonly List<int> _surviving = new List<int>();
            private readonly List<int> _mapFrom = new List<int>();
            private readonly List<int> _mapTo = new List<int>();
            private readonly List<int> _bWedges = new List<int>();
            private readonly List<int> _wedgeFrom = new List<int>();
            private readonly List<int> _wedgeTo = new List<int>();
            private readonly List<int> _editFace = new List<int>();
            private readonly List<int> _editCorner = new List<int>();
            private readonly List<int> _editWedge = new List<int>();
            private readonly List<int> _around = new List<int>();

            private int _collapses, _dropped;
            private double _maxGeo;

            public Solver(Input input, Options options)
            {
                _in = input;
                _opt = options;
            }

            public Result Solve()
            {
                var result = new Result();
                Build();
                result.trianglesBefore = _live;
                result.droppedDegenerate = _dropped;
                result.points = _pCount;

                int target = 0;
                for (int r = 0; r < _regTarget.Length; r++) target += Math.Min(_regLive[r], _regTarget[r]);
                result.regionBefore = (int[])_regLive.Clone();
                int start = _live;
                if (_open > 0 && _diag > 0)
                {
                    SetAreaFloor();
                    for (int p = 0; p < _pCount; p++) Classify(p);
                    AddEdgeQuadrics();
                    for (int p = 0; p < _pCount; p++)
                    {
                        if (_kind[p] == Locked) result.lockedPoints++;
                        else if (_kind[p] == Corner) result.cornerPoints++;
                        else if (_kind[p] == Line) result.linePoints++;
                    }
                    for (int p = 0; p < _pCount; p++)
                    {
                        if (_kind[p] != Interior && _kind[p] != Line) continue;
                        Analyze(p);
                        GenerateFrom(p);
                    }

                    int sinceReport = 0;
                    int compactAt = Math.Max(1 << 20, _heap.Count * 6);
                    result.stopped = "exhausted";
                    while (_heap.Count > 0)
                    {
                        if (_open == 0) { result.stopped = "target"; break; }
                        var c = _heap.Pop();
                        if (!_alive[c.a] || !_alive[c.b] || _stampSrc[c.a] != c.sa || _stampDst[c.b] != c.sb) continue;
                        if (Reached(_preg[c.a])) continue;
                        if (!TryCollapse(c.a, c.b)) continue;
                        _collapses++;
                        if (++sinceReport >= 2048)
                        {
                            sinceReport = 0;
                            if (_opt.cancelled != null && _opt.cancelled()) { result.stopped = "cancelled"; break; }
                            _opt.progress?.Invoke(start > target ? (float)(start - _live) / (start - target) : 1f);
                            if (_heap.Count > compactAt)
                            {
                                _heap.Filter(k => _alive[k.a] && _alive[k.b] && _stampSrc[k.a] == k.sa && _stampDst[k.b] == k.sb);
                                compactAt = Math.Max(1 << 20, _heap.Count * 6);
                            }
                        }
                    }
                    if (_open == 0) result.stopped = "target";
                }
                else result.stopped = _open == 0 ? "target" : "exhausted";

                result.trianglesAfter = _live;
                result.regionAfter = (int[])_regLive.Clone();
                result.collapses = _collapses;
                result.maxError = (float)_maxGeo;

                int subs = _in.triangles.Length;
                var counts = new int[subs];
                for (int f = 0; f < _fCount; f++) if (_falive[f]) counts[_fsub[f]]++;
                result.triangles = new int[subs][];
                for (int s = 0; s < subs; s++) result.triangles[s] = new int[counts[s] * 3];
                var at = new int[subs];
                for (int f = 0; f < _fCount; f++)
                {
                    if (!_falive[f]) continue;
                    int s = _fsub[f];
                    var dst = result.triangles[s];
                    dst[at[s]++] = _fv[f * 3];
                    dst[at[s]++] = _fv[f * 3 + 1];
                    dst[at[s]++] = _fv[f * 3 + 2];
                }
                return result;
            }

            // -- Build ----------------------------------------------------------------------------------

            private void Build()
            {
                int vCount = _in.positions.Length;
                _cls = new int[vCount];
                var ids = new Dictionary<int, int>();
                var rep = new List<int>();
                for (int v = 0; v < vCount; v++)
                {
                    int id = _in.weld != null ? _in.weld[v] : v;
                    if (!ids.TryGetValue(id, out int p)) { p = rep.Count; ids[id] = p; rep.Add(v); }
                    _cls[v] = p;
                }
                _pCount = rep.Count;
                _rep = rep.ToArray();

                var min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                var max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
                for (int v = 0; v < vCount; v++)
                {
                    min = Vector3.Min(min, _in.positions[v]);
                    max = Vector3.Max(max, _in.positions[v]);
                }
                var center = vCount > 0 ? (min + max) * 0.5f : Vector3.zero;
                _diag = vCount > 0 ? (max - min).magnitude : 0;
                double inv = _diag > 0 ? 1.0 / _diag : 1.0;
                _px = new double[_pCount];
                _py = new double[_pCount];
                _pz = new double[_pCount];
                for (int p = 0; p < _pCount; p++)
                {
                    var pos = _in.positions[_rep[p]];
                    _px[p] = (pos.x - center.x) * inv;
                    _py[p] = (pos.y - center.y) * inv;
                    _pz[p] = (pos.z - center.z) * inv;
                }

                int total = 0;
                foreach (var t in _in.triangles) total += t.Length / 3;
                int regions = _in.region != null ? (_opt.regionTargets?.Length ?? 0) : 1;
                if (regions == 0) throw new ArgumentException("Regions need regionTargets");
                _regTarget = new int[regions];
                for (int r = 0; r < regions; r++) _regTarget[r] = Math.Max(0, _in.region != null ? _opt.regionTargets[r] : _opt.targetTriangles);
                _regLive = new int[regions];
                _freg = new int[total];
                _fv = new int[total * 3];
                _fp = new int[total * 3];
                _fsub = new int[total];
                _falive = new bool[total];
                _isAttached = new bool[total];
                _attached = new int[total];
                _faces = new List<int>[_pCount];
                for (int p = 0; p < _pCount; p++) _faces[p] = new List<int>(8);

                var bySet = new Dictionary<long, int>();
                var setNext = new int[total];
                for (int s = 0; s < _in.triangles.Length; s++)
                {
                    var tris = _in.triangles[s];
                    var regionOf = _in.region?[s];
                    for (int i = 0; i + 2 < tris.Length; i += 3)
                    {
                        int v0 = tris[i], v1 = tris[i + 1], v2 = tris[i + 2];
                        int p0 = _cls[v0], p1 = _cls[v1], p2 = _cls[v2];
                        if (p0 == p1 || p1 == p2 || p0 == p2) { _dropped++; continue; }
                        int f = _fCount++;
                        int region = regionOf != null ? regionOf[i / 3] : 0;
                        if (region < 0 || region >= regions) throw new ArgumentException("Region " + region + " of a triangle is not one of the " + regions + " regions");
                        _freg[f] = region;
                        _regLive[region]++;
                        _fv[f * 3] = v0; _fv[f * 3 + 1] = v1; _fv[f * 3 + 2] = v2;
                        _fp[f * 3] = p0; _fp[f * 3 + 1] = p1; _fp[f * 3 + 2] = p2;
                        _fsub[f] = s;
                        _falive[f] = true;
                        _attached[f] = -1;
                        setNext[f] = -1;

                        int lo = Math.Min(p0, Math.Min(p1, p2)), hi = Math.Max(p0, Math.Max(p1, p2)), mid = p0 + p1 + p2 - lo - hi;
                        long key = ((long)lo * 73856093L) ^ ((long)mid * 19349663L) ^ ((long)hi * 83492791L);
                        int primary = -1;
                        if (bySet.TryGetValue(key, out int head))
                        {
                            for (int g = head; g >= 0; g = setNext[g])
                                if (SamePoints(g, lo, mid, hi)) { primary = g; break; }
                            if (primary < 0) { setNext[f] = head; bySet[key] = f; }
                        }
                        else bySet[key] = f;

                        if (primary >= 0)
                        {
                            _isAttached[f] = true;
                            _attached[f] = _attached[primary];
                            _attached[primary] = f;
                        }
                        else
                        {
                            _faces[p0].Add(f);
                            _faces[p1].Add(f);
                            _faces[p2].Add(f);
                        }
                    }
                }
                _live = _fCount;
                for (int r = 0; r < regions; r++) if (_regLive[r] > _regTarget[r]) _open++;

                _q = new Quadric[_pCount];
                _area = new double[_pCount];
                for (int f = 0; f < _fCount; f++)
                {
                    if (_isAttached[f]) continue;
                    int p0 = _fp[f * 3], p1 = _fp[f * 3 + 1], p2 = _fp[f * 3 + 2];
                    FaceNormal(p0, p1, p2, out double nx, out double ny, out double nz);
                    double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                    if (len < 1e-24) continue;
                    nx /= len; ny /= len; nz /= len;
                    double w = len * 0.5;
                    double d = -(nx * _px[p0] + ny * _py[p0] + nz * _pz[p0]);
                    _q[p0].AddPlane(nx, ny, nz, d, w);
                    _q[p1].AddPlane(nx, ny, nz, d, w);
                    _q[p2].AddPlane(nx, ny, nz, d, w);
                    _area[p0] += w; _area[p1] += w; _area[p2] += w;
                }

                _kind = new byte[_pCount];
                _lineA = new int[_pCount];
                _lineB = new int[_pCount];
                _stampSrc = new int[_pCount];
                _stampDst = new int[_pCount];
                _forceLock = new bool[_pCount];
                _preg = new int[_pCount];
                _alive = new bool[_pCount];
                _mark = new int[_pCount];
                _mark2 = new int[_pCount];
                _slot = new int[_pCount];
                for (int p = 0; p < _pCount; p++) _alive[p] = true;
                if (_in.locked != null)
                    for (int v = 0; v < vCount; v++)
                        if (_in.locked[v]) _forceLock[_cls[v]] = true;
            }

            private bool SamePoints(int f, int lo, int mid, int hi)
            {
                int p0 = _fp[f * 3], p1 = _fp[f * 3 + 1], p2 = _fp[f * 3 + 2];
                int l = Math.Min(p0, Math.Min(p1, p2)), h = Math.Max(p0, Math.Max(p1, p2));
                return l == lo && h == hi && p0 + p1 + p2 - l - h == mid;
            }

            private void FaceNormal(int p0, int p1, int p2, out double nx, out double ny, out double nz)
            {
                double ax = _px[p1] - _px[p0], ay = _py[p1] - _py[p0], az = _pz[p1] - _pz[p0];
                double bx = _px[p2] - _px[p0], by = _py[p2] - _py[p0], bz = _pz[p2] - _pz[p0];
                nx = ay * bz - az * by;
                ny = az * bx - ax * bz;
                nz = ax * by - ay * bx;
            }

            // Planes through every border, seam and material edge, at right angles to its faces: moving a point
            // along its line is free, moving it off the line is not.
            private void AddEdgeQuadrics()
            {
                for (int p = 0; p < _pCount; p++)
                {
                    Analyze(p);
                    for (int i = 0; i < _nb.Count; i++)
                    {
                        int n = _nb[i];
                        int mask = _nbMask[i];
                        if (n < p || mask == 0 || (mask & NonManifold) != 0) continue;
                        double weight = (mask & Border) != 0 ? _opt.borderWeight : _opt.seamWeight;
                        double ex = _px[n] - _px[p], ey = _py[n] - _py[p], ez = _pz[n] - _pz[p];
                        double e2 = ex * ex + ey * ey + ez * ez;
                        if (e2 < 1e-24) continue;
                        for (int k = 0; k < 2; k++)
                        {
                            int f = k == 0 ? _nbF0[i] : _nbF1[i];
                            if (f < 0) continue;
                            FaceNormal(_fp[f * 3], _fp[f * 3 + 1], _fp[f * 3 + 2], out double nx, out double ny, out double nz);
                            double mx = ey * nz - ez * ny, my = ez * nx - ex * nz, mz = ex * ny - ey * nx;
                            double len = Math.Sqrt(mx * mx + my * my + mz * mz);
                            if (len < 1e-24) continue;
                            mx /= len; my /= len; mz /= len;
                            double d = -(mx * _px[p] + my * _py[p] + mz * _pz[p]);
                            double w = weight * e2;
                            _q[p].AddPlane(mx, my, mz, d, w);
                            _q[n].AddPlane(mx, my, mz, d, w);
                        }
                    }
                }
            }

            // -- Neighbourhood --------------------------------------------------------------------------

            private int CornerOf(int f, int point)
            {
                int b = f * 3;
                if (_fp[b] == point) return 0;
                if (_fp[b + 1] == point) return 1;
                return _fp[b + 2] == point ? 2 : -1;
            }

            private int WedgeAt(int f, int point) => _fv[f * 3 + CornerOf(f, point)];

            // True when 'to' follows 'from' in the winding of f.
            private bool Follows(int f, int from, int to) => _fp[f * 3 + (CornerOf(f, from) + 1) % 3] == to;

            // The neighbours of a point with the faces on each edge and the edge's kind; also drops dead faces
            // from the point's list.
            private void Analyze(int p)
            {
                _epoch++;
                _nb.Clear(); _nbCount.Clear(); _nbF0.Clear(); _nbF1.Clear(); _nbMask.Clear();
                var list = _faces[p];
                int keep = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    int f = list[i];
                    if (!_falive[f]) continue;
                    list[keep++] = f;
                    int k = CornerOf(f, p);
                    Touch(_fp[f * 3 + (k + 1) % 3], f);
                    Touch(_fp[f * 3 + (k + 2) % 3], f);
                }
                if (keep < list.Count) list.RemoveRange(keep, list.Count - keep);

                for (int i = 0; i < _nb.Count; i++)
                {
                    int n = _nb[i];
                    int count = _nbCount[i];
                    int mask = 0;
                    if (count == 1) mask = Border;
                    else if (count > 2) mask = NonManifold;
                    else
                    {
                        int f0 = _nbF0[i], f1 = _nbF1[i];
                        if (_in.attr != null &&
                            (_in.attr[WedgeAt(f0, p)] != _in.attr[WedgeAt(f1, p)] || _in.attr[WedgeAt(f0, n)] != _in.attr[WedgeAt(f1, n)]))
                            mask |= Seam;
                        if (_fsub[f0] != _fsub[f1]) mask |= Material;
                        if (Follows(f0, p, n) == Follows(f1, p, n)) mask |= NonManifold;
                    }
                    _nbMask.Add(mask);
                }
            }

            private void Touch(int n, int f)
            {
                if (_mark[n] != _epoch)
                {
                    _mark[n] = _epoch;
                    _slot[n] = _nb.Count;
                    _nb.Add(n); _nbCount.Add(1); _nbF0.Add(f); _nbF1.Add(-1);
                    return;
                }
                int s = _slot[n];
                _nbCount[s]++;
                if (_nbF1[s] < 0) _nbF1[s] = f;
            }

            // Needs the Analyze of the same point.
            private void ClassifyAnalyzed(int p)
            {
                if (_forceLock[p]) { _kind[p] = Locked; return; }
                if (_regTarget.Length > 1 && !OneRegion(p)) { _kind[p] = Locked; return; }
                int features = 0, n0 = -1, n1 = -1, m0 = 0, m1 = 0;
                bool bad = _nb.Count == 0;
                for (int i = 0; i < _nb.Count; i++)
                {
                    int mask = _nbMask[i];
                    if ((mask & NonManifold) != 0) { bad = true; break; }
                    if (mask == 0) continue;
                    features++;
                    if (features == 1) { n0 = _nb[i]; m0 = mask; }
                    else if (features == 2) { n1 = _nb[i]; m1 = mask; }
                }
                if (bad) _kind[p] = Locked;
                else if (features == 0) _kind[p] = Interior;
                else if (features == 2 && m0 == m1)
                {
                    if (_opt.lockBorders && (m0 & Border) != 0) _kind[p] = Locked;
                    else { _kind[p] = Line; _lineA[p] = n0; _lineB[p] = n1; }
                }
                else _kind[p] = Corner;
            }

            private void Classify(int p)
            {
                Analyze(p);
                ClassifyAnalyzed(p);
            }

            // Needs the Analyze of the same point (its face list holds live faces only). Sets the point's region.
            private bool OneRegion(int p)
            {
                var list = _faces[p];
                int region = -1;
                for (int i = 0; i < list.Count; i++)
                    for (int f = list[i]; f >= 0; f = _attached[f])
                    {
                        if (region < 0) region = _freg[f];
                        else if (_freg[f] != region) return false;
                    }
                _preg[p] = Math.Max(0, region);
                return true;
            }

            private bool Reached(int region) => _regLive[region] <= _regTarget[region];

            private void Drop(int f)
            {
                _falive[f] = false;
                _live--;
                int r = _freg[f];
                if (--_regLive[r] == _regTarget[r]) _open--;
            }

            // Needs the Analyze of the same point.
            private void GenerateFrom(int p)
            {
                if (_kind[p] == Interior)
                {
                    for (int i = 0; i < _nb.Count; i++) Push(p, _nb[i]);
                }
                else if (_kind[p] == Line)
                {
                    Push(p, _lineA[p]);
                    Push(p, _lineB[p]);
                }
            }

            private void Push(int a, int b)
            {
                if (!_alive[b] || Reached(_preg[a])) return;
                double cost = Cost(a, b, out double geo);
                if (_opt.maxError > 0 && geo > _opt.maxError) return;
                _heap.Push(new Candidate { cost = cost, a = a, b = b, sa = _stampSrc[a], sb = _stampDst[b] });
            }

            private double Cost(int a, int b, out double geo)
            {
                Quadric q = _q[a];
                q.Add(ref _q[b]);
                double err = q.Eval(_px[b], _py[b], _pz[b]);
                if (err < 0) err = 0;
                double areaSum = _area[a] + _area[b];
                geo = areaSum > 0 ? Math.Sqrt(err / areaSum) : 0;

                double dx = _px[b] - _px[a], dy = _py[b] - _py[a], dz = _pz[b] - _pz[a];
                double e2 = dx * dx + dy * dy + dz * dz;
                double pen = 0;
                if (_in.skinStart != null && _opt.skinWeight > 0) pen += _opt.skinWeight * SkinDiff(_rep[a], _rep[b]) * e2;
                if (_in.shapeStart != null && _opt.shapeWeight > 0) pen += _opt.shapeWeight * ShapeDiff(_rep[a], _rep[b]) / (_diag * _diag);
                return (err + pen * _area[a]) * (1 + _areaFloor / Math.Max(areaSum, 1e-30));
            }

            // The quadric error is the squared distance a collapse moves the surface, times the area it moves. Measured so,
            // a part made of small faces (the ring of a glasses frame, a wire, a whisker) costs next to nothing and is
            // used up first, however far its collapses move it. Below the usual area around a point (twice the mean, the
            // area of a collapse's two points) the cost counts that usual area: such a part is weighed by how far it
            // moves, while a surface of ordinary faces keeps the plain quadric error.
            private void SetAreaFloor()
            {
                double total = 0;
                for (int p = 0; p < _pCount; p++) total += _area[p];
                _areaFloor = _pCount > 0 ? 2 * total / _pCount : 0;
            }

            private double SkinDiff(int u, int v)
            {
                int i = _in.skinStart[u], ie = _in.skinStart[u + 1];
                int j = _in.skinStart[v], je = _in.skinStart[v + 1];
                double sum = 0;
                while (i < ie || j < je)
                {
                    int bi = i < ie ? _in.skinBone[i] : int.MaxValue;
                    int bj = j < je ? _in.skinBone[j] : int.MaxValue;
                    double d;
                    if (bi == bj) { d = _in.skinWeight[i] - _in.skinWeight[j]; i++; j++; }
                    else if (bi < bj) { d = _in.skinWeight[i]; i++; }
                    else { d = _in.skinWeight[j]; j++; }
                    sum += d * d;
                }
                return sum;
            }

            private double ShapeDiff(int u, int v)
            {
                int i = _in.shapeStart[u], ie = _in.shapeStart[u + 1];
                int j = _in.shapeStart[v], je = _in.shapeStart[v + 1];
                double sum = 0;
                while (i < ie || j < je)
                {
                    int si = i < ie ? _in.shapeId[i] : int.MaxValue;
                    int sj = j < je ? _in.shapeId[j] : int.MaxValue;
                    Vector3 d;
                    if (si == sj) { d = _in.shapeDelta[i] - _in.shapeDelta[j]; i++; j++; }
                    else if (si < sj) { d = _in.shapeDelta[i]; i++; }
                    else { d = _in.shapeDelta[j]; j++; }
                    sum += (double)d.x * d.x + (double)d.y * d.y + (double)d.z * d.z;
                }
                return sum;
            }

            // -- Collapse -------------------------------------------------------------------------------

            private bool TryCollapse(int a, int b)
            {
                if (_kind[a] != Interior && _kind[a] != Line) return false;
                _dying.Clear();
                _surviving.Clear();
                var fa = _faces[a];
                for (int i = 0; i < fa.Count; i++)
                {
                    int f = fa[i];
                    if (!_falive[f]) continue;
                    if (CornerOf(f, b) >= 0) _dying.Add(f);
                    else _surviving.Add(f);
                }
                if (_dying.Count == 0 || _dying.Count > 2) return false;
                if (_kind[a] == Line && _lineA[a] != b && _lineB[a] != b) return false;

                // Link condition: the only points next to both ends are the ones opposite the edge.
                _epoch++;
                for (int i = 0; i < fa.Count; i++)
                {
                    int f = fa[i];
                    if (!_falive[f]) continue;
                    _mark[_fp[f * 3]] = _epoch; _mark[_fp[f * 3 + 1]] = _epoch; _mark[_fp[f * 3 + 2]] = _epoch;
                }
                int common = 0;
                var fb = _faces[b];
                for (int i = 0; i < fb.Count; i++)
                {
                    int f = fb[i];
                    if (!_falive[f]) continue;
                    for (int k = 0; k < 3; k++)
                    {
                        int n = _fp[f * 3 + k];
                        if (n == a || n == b || _mark[n] != _epoch || _mark2[n] == _epoch) continue;
                        _mark2[n] = _epoch;
                        common++;
                    }
                }
                if (common != _dying.Count) return false;

                // Which attribute value of b each attribute value of a continues into, read off the dying faces.
                _mapFrom.Clear();
                _mapTo.Clear();
                for (int i = 0; i < _dying.Count; i++)
                {
                    int f = _dying[i];
                    if (!MapAttr(Attr(WedgeAt(f, a)), Attr(WedgeAt(f, b)))) return false;
                    for (int t = _attached[f]; t >= 0; t = _attached[t])
                        if (!MapAttr(Attr(WedgeAt(t, a)), Attr(WedgeAt(t, b)))) return false;
                }

                _bWedges.Clear();
                for (int i = 0; i < fb.Count; i++)
                {
                    int f = fb[i];
                    if (!_falive[f]) continue;
                    AddDistinct(_bWedges, WedgeAt(f, b));
                    for (int t = _attached[f]; t >= 0; t = _attached[t]) AddDistinct(_bWedges, WedgeAt(t, b));
                }

                _wedgeFrom.Clear();
                _wedgeTo.Clear();
                _editFace.Clear();
                _editCorner.Clear();
                _editWedge.Clear();
                double bx = _px[b], by = _py[b], bz = _pz[b];
                for (int i = 0; i < _surviving.Count; i++)
                {
                    int f = _surviving[i];
                    int k = CornerOf(f, a);
                    int p1 = _fp[f * 3 + (k + 1) % 3], p2 = _fp[f * 3 + (k + 2) % 3];

                    FaceNormal(a, p1, p2, out double n0x, out double n0y, out double n0z);
                    double ux = _px[p1] - bx, uy = _py[p1] - by, uz = _pz[p1] - bz;
                    double vx = _px[p2] - bx, vy = _py[p2] - by, vz = _pz[p2] - bz;
                    double n1x = uy * vz - uz * vy, n1y = uz * vx - ux * vz, n1z = ux * vy - uy * vx;
                    double l0 = n0x * n0x + n0y * n0y + n0z * n0z;
                    double l1 = n1x * n1x + n1y * n1y + n1z * n1z;
                    if (l0 > 1e-30)
                    {
                        if (l1 <= l0 * 1e-10) return false;
                        double dot = n0x * n1x + n0y * n1y + n0z * n1z;
                        if (dot < _opt.flipDot * Math.Sqrt(l0 * l1)) return false;
                    }

                    int wedge = _fv[f * 3 + k];
                    int target = TargetWedge(wedge);
                    if (target < 0) return false;
                    if (_in.uv != null && UvFlips(wedge, target, _fv[f * 3 + (k + 1) % 3], _fv[f * 3 + (k + 2) % 3])) return false;
                    _editFace.Add(f); _editCorner.Add(k); _editWedge.Add(target);

                    for (int t = _attached[f]; t >= 0; t = _attached[t])
                    {
                        int tk = CornerOf(t, a);
                        int tt = TargetWedge(_fv[t * 3 + tk]);
                        if (tt < 0) return false;
                        _editFace.Add(t); _editCorner.Add(tk); _editWedge.Add(tt);
                    }
                }

                Cost(a, b, out double geo);
                if (geo > _maxGeo) _maxGeo = geo;

                for (int i = 0; i < _dying.Count; i++)
                {
                    int f = _dying[i];
                    Drop(f);
                    for (int t = _attached[f]; t >= 0; t = _attached[t]) Drop(t);
                }
                for (int i = 0; i < _editFace.Count; i++)
                {
                    int at = _editFace[i] * 3 + _editCorner[i];
                    _fv[at] = _editWedge[i];
                    _fp[at] = b;
                }
                for (int i = 0; i < _surviving.Count; i++) fb.Add(_surviving[i]);
                fa.Clear();
                _alive[a] = false;
                _q[b].Add(ref _q[a]);
                _area[b] += _area[a];
                _stampDst[b]++;

                Analyze(b);
                _around.Clear();
                _around.AddRange(_nb);
                Refresh(b, true);
                for (int i = 0; i < _around.Count; i++) Refresh(_around[i], false);
                return true;
            }

            private void Refresh(int p, bool analyzed)
            {
                if (!_alive[p]) return;
                if (!analyzed) Analyze(p);
                ClassifyAnalyzed(p);
                _stampSrc[p]++;
                GenerateFrom(p);
            }

            private int Attr(int wedge) => _in.attr != null ? _in.attr[wedge] : 0;

            private bool MapAttr(int from, int to)
            {
                for (int i = 0; i < _mapFrom.Count; i++)
                    if (_mapFrom[i] == from) return _mapTo[i] == to;
                _mapFrom.Add(from);
                _mapTo.Add(to);
                return true;
            }

            private static void AddDistinct(List<int> list, int value)
            {
                for (int i = 0; i < list.Count; i++) if (list[i] == value) return;
                list.Add(value);
            }

            // The vertex of b that a corner on vertex 'wedge' of a moves to: the one with the attribute value its
            // own continues into, and of several the one whose normal is closest.
            private int TargetWedge(int wedge)
            {
                for (int i = 0; i < _wedgeFrom.Count; i++)
                    if (_wedgeFrom[i] == wedge) return _wedgeTo[i];
                int from = Attr(wedge), to = int.MinValue;
                for (int i = 0; i < _mapFrom.Count; i++)
                    if (_mapFrom[i] == from) { to = _mapTo[i]; break; }
                int best = -1;
                if (to != int.MinValue)
                {
                    float bestDot = float.NegativeInfinity;
                    for (int i = 0; i < _bWedges.Count; i++)
                    {
                        int w = _bWedges[i];
                        if (Attr(w) != to) continue;
                        float dot = _in.normals != null ? Vector3.Dot(_in.normals[wedge], _in.normals[w]) : 0f;
                        if (best < 0 || dot > bestDot) { best = w; bestDot = dot; }
                    }
                }
                _wedgeFrom.Add(wedge);
                _wedgeTo.Add(best);
                return best;
            }

            private bool UvFlips(int from, int to, int w1, int w2)
            {
                var uv = _in.uv;
                double s0 = Cross(uv[w1] - uv[from], uv[w2] - uv[from]);
                double s1 = Cross(uv[w1] - uv[to], uv[w2] - uv[to]);
                if (Math.Abs(s0) < 1e-14) return false;
                return s0 * s1 < 0;
            }

            private static double Cross(Vector2 a, Vector2 b) => (double)a.x * b.y - (double)a.y * b.x;
        }
    }
}
