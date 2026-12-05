using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace OTTLabs.Editor.MCP
{
    /// <summary>Small scene helpers shared by the 1.14 handler files.</summary>
    internal static class OTTLabsMCPSceneUtil
    {
        public static string PathOf(Transform t)
        {
            if (t == null) return null;
            var parts = new List<string>();
            for (var c = t; c != null; c = c.parent) parts.Insert(0, c.name);
            return string.Join("/", parts);
        }

        public static JArray Vec(Vector3 v) => new JArray(R(v.x), R(v.y), R(v.z));
        public static JArray Vec(Vector2 v) => new JArray(R(v.x), R(v.y));
        public static JArray Vec(Vector4 v) => new JArray(R(v.x), R(v.y), R(v.z), R(v.w));
        public static double R(float f) => Math.Round(f, 4);

        public static JObject BoundsJson(Bounds b) => new JObject
        {
            ["min"] = Vec(b.min), ["max"] = Vec(b.max), ["center"] = Vec(b.center), ["size"] = Vec(b.size),
        };

        /// <summary>"minx miny minz maxx maxy maxz" or [[min],[max]] or {min,max} -> Bounds.</summary>
        public static bool TryBox(JToken token, out Bounds bounds, out string error)
        {
            bounds = default; error = null;
            try
            {
                float[] q = null;
                if (token == null) { error = "box is required"; return false; }
                if (token.Type == JTokenType.String)
                    q = token.ToString().Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                             .Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                else if (token is JArray a && a.Count == 2 && a[0] is JArray)
                    q = new[] { a[0][0].Value<float>(), a[0][1].Value<float>(), a[0][2].Value<float>(), a[1][0].Value<float>(), a[1][1].Value<float>(), a[1][2].Value<float>() };
                else if (token is JArray a6 && a6.Count >= 6)
                    q = a6.Take(6).Select(x => x.Value<float>()).ToArray();
                else if (token is JObject o && o["min"] is JArray mn && o["max"] is JArray mx)
                    q = new[] { mn[0].Value<float>(), mn[1].Value<float>(), mn[2].Value<float>(), mx[0].Value<float>(), mx[1].Value<float>(), mx[2].Value<float>() };
                if (q == null || q.Length < 6) { error = "box must be 'minx miny minz maxx maxy maxz', [[min],[max]] or {min:[],max:[]}"; return false; }
                var b = new Bounds();
                b.SetMinMax(new Vector3(Mathf.Min(q[0], q[3]), Mathf.Min(q[1], q[4]), Mathf.Min(q[2], q[5])),
                            new Vector3(Mathf.Max(q[0], q[3]), Mathf.Max(q[1], q[4]), Mathf.Max(q[2], q[5])));
                bounds = b;
                return true;
            }
            catch (Exception ex) { error = "box could not be parsed: " + ex.Message; return false; }
        }

        public static bool TryVec3(JToken token, out Vector3 v)
        {
            v = Vector3.zero;
            if (token == null) return false;
            try
            {
                if (token is JArray a && a.Count >= 3) { v = new Vector3(a[0].Value<float>(), a[1].Value<float>(), a[2].Value<float>()); return true; }
                if (token is JObject o && o["x"] != null) { v = new Vector3(o["x"].Value<float>(), o["y"].Value<float>(), o["z"].Value<float>()); return true; }
                if (token.Type == JTokenType.String)
                {
                    var q = token.ToString().Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries)
                                 .Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                    if (q.Length >= 3) { v = new Vector3(q[0], q[1], q[2]); return true; }
                }
            }
            catch { }
            return false;
        }

        /// <summary>Every root of every loaded scene.</summary>
        public static IEnumerable<GameObject> Roots()
        {
            for (int s = 0; s < SceneManager.sceneCount; s++)
            {
                var scene = SceneManager.GetSceneAt(s);
                if (!scene.isLoaded) continue;
                foreach (var r in scene.GetRootGameObjects()) yield return r;
            }
        }
    }

    /// <summary>Asset folders and type lookup by name, shared by the endpoint modules and the MCP server.</summary>
    internal static class OTTLabsMCPEditorUtil
    {
        internal static string EnsureFolder(string path)
        {
            if (string.IsNullOrEmpty(path)) return "Folder path is empty";
            path = path.Replace('\\', '/').TrimEnd('/');
            if (AssetDatabase.IsValidFolder(path)) return null;
            if (!path.StartsWith("Assets", StringComparison.Ordinal) &&
                !path.StartsWith("Packages", StringComparison.Ordinal))
                return "Folder path must start with Assets/ or Packages/: " + path;

            var parent = System.IO.Path.GetDirectoryName(path)?.Replace('\\', '/');
            var name   = System.IO.Path.GetFileName(path);
            if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(name))
                return "Cannot create folder: " + path;

            var err = EnsureFolder(parent);
            if (err != null) return err;

            // a folder made outside the editor is on disk before the database knows it: CreateFolder would add "<name> 1" beside it
            if (System.IO.Directory.Exists(path))
            {
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                return AssetDatabase.IsValidFolder(path) ? null : "Folder exists on disk but is not an asset folder (Unity ignores names that start with a dot or end in ~): " + path;
            }

            var made = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder(parent, name));
            if (string.IsNullOrEmpty(made)) return $"CreateFolder failed: {parent}/{name}";
            if (!string.Equals(made, path, StringComparison.OrdinalIgnoreCase))
            {
                AssetDatabase.DeleteAsset(made);
                return $"CreateFolder made '{made}' instead of '{path}': the name is taken by something that is not a folder";
            }
            return null;
        }

        private static readonly Dictionary<string, Type> _typeCache =
            new Dictionary<string, Type>(StringComparer.Ordinal);

        internal static Type FindTypeInAll(string typeName)
        {
            if (_typeCache.TryGetValue(typeName, out var cached))
                return cached;

            var found = FindTypeIn(AppDomain.CurrentDomain.GetAssemblies(), typeName);
            _typeCache[typeName] = found; // cache null too to avoid re-scanning
            return found;
        }

        /// <summary>
        /// A type by its full name in any assembly first, then by short or full name among every assembly's types. An
        /// assembly that cannot list its types is skipped (one that loads only partly still offers what it has).
        /// </summary>
        internal static Type FindTypeIn(IEnumerable<Assembly> assemblies, string typeName)
        {
            var list = assemblies as IList<Assembly> ?? assemblies.ToList();
            var exact = FindTypeByFullName(list, typeName);
            if (exact != null) return exact;
            foreach (var asm in list)
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                catch { continue; }
                foreach (var at in types)
                    if (at != null && (at.Name == typeName || at.FullName == typeName)) return at;
            }
            return null;
        }

        /// <summary>A type by its full name only, without listing every type: cheap enough for each domain load.</summary>
        internal static Type FindTypeByFullName(IEnumerable<Assembly> assemblies, string fullName)
        {
            foreach (var asm in assemblies)
            {
                try
                {
                    var t = asm.GetType(fullName);
                    if (t != null) return t;
                }
                catch { }
            }
            return null;
        }
    }

    /// <summary>
    /// The console lines logged while a piece of work runs (a VRCFury build, a bake): errors and warnings, from the
    /// main thread and others, without the MCP server's log buffer. Start it before the work, Take when it is done (or
    /// Stop when it is dropped).
    /// </summary>
    internal sealed class OTTLabsMCPLogTap
    {
        private const int Capacity = 2000;
        private readonly List<(LogType type, string message)> _lines = new List<(LogType, string)>();
        private readonly object _lock = new object();
        private readonly int _mainThread;
        private bool _on;

        private OTTLabsMCPLogTap()
        {
            _mainThread = Thread.CurrentThread.ManagedThreadId;
        }

        /// <summary>Start listening. Main thread.</summary>
        public static OTTLabsMCPLogTap Start()
        {
            var tap = new OTTLabsMCPLogTap { _on = true };
            Application.logMessageReceived += tap.OnMain;
            Application.logMessageReceivedThreaded += tap.OnThreaded;
            return tap;
        }

        public void Stop()
        {
            if (!_on) return;
            _on = false;
            Application.logMessageReceived -= OnMain;
            Application.logMessageReceivedThreaded -= OnThreaded;
        }

        /// <summary>Stop and return the errors (errors, exceptions, asserts) and the warnings, oldest first.</summary>
        public (JArray errors, JArray warnings) Take()
        {
            Stop();
            var errors = new JArray();
            var warnings = new JArray();
            lock (_lock)
            {
                foreach (var (type, message) in _lines)
                {
                    if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert) errors.Add(message);
                    else if (type == LogType.Warning) warnings.Add(message);
                }
            }
            return (errors, warnings);
        }

        private void OnMain(string message, string stackTrace, LogType type) => Add(type, message);

        // The threaded event also delivers what the main thread logs: only other threads are taken from it.
        private void OnThreaded(string message, string stackTrace, LogType type)
        {
            if (Thread.CurrentThread.ManagedThreadId != _mainThread) Add(type, message);
        }

        private void Add(LogType type, string message)
        {
            lock (_lock)
                if (_lines.Count < Capacity) _lines.Add((type, message));
        }
    }
}
