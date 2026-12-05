using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace OTTLabs.Editor.MCP
{
    /// <summary>
    /// Shared JSON-token -> CLR value converter used by every set_field-style endpoint.
    /// Handles scalars, common Unity structs, enums, arrays/lists, UnityEngine.Object
    /// references (by asset path) and the VRChat VRCUrl wrapper. VRCUrl is resolved by
    /// reflection so there is no compile-time dependency on the VRChat SDK -- the same
    /// pattern the VRCFury handlers use.
    /// </summary>
    internal static class MCPValueConverter
    {
        public static bool IsVrcUrl(Type t) => t != null && t.FullName == "VRC.SDKBase.VRCUrl";

        private static Type _vrcUrlType;
        public static Type VrcUrlType => _vrcUrlType ??=
            OTTLabsMCPEditorUtil.FindTypeInAll("VRC.SDKBase.VRCUrl");

        /// <summary>Build a VRCUrl instance from a plain string via reflection.</summary>
        public static object BuildVrcUrl(string url)
        {
            var t = VrcUrlType;
            if (t == null)
                throw new InvalidOperationException("VRCUrl type not found (VRChat SDK base not installed).");

            var ctor = t.GetConstructor(new[] { typeof(string) });
            if (ctor != null) return ctor.Invoke(new object[] { url ?? "" });

            // Fallback: parameterless ctor + set the backing 'url' string field.
            var inst = Activator.CreateInstance(t);
            var f = t.GetField("url", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            f?.SetValue(inst, url ?? "");
            return inst;
        }

        /// <summary>
        /// Converters consulted before the built-in rules, for wrapper types the generic
        /// converter cannot know about (VRCFury GuidWrapper and friends). Return true to
        /// claim the conversion.
        /// </summary>
        public delegate bool TryConvertDelegate(JToken token, Type targetType, out object value);
        public static readonly List<TryConvertDelegate> Extensions = new List<TryConvertDelegate>();

        /// <summary>Convert a JSON token to an instance of <paramref name="targetType"/>.</summary>
        public static object Convert(JToken token, Type targetType)
        {
            if (targetType == null) throw new ArgumentNullException(nameof(targetType));
            if (token == null || token.Type == JTokenType.Null)
                return targetType.IsValueType ? Activator.CreateInstance(targetType) : null;

            foreach (var ext in Extensions)
                if (ext(token, targetType, out var extValue)) return extValue;

            // -- Primitives ------------------------------------------------------
            if (targetType == typeof(bool))   return token.Value<bool>();
            if (targetType == typeof(int))    return token.Value<int>();
            if (targetType == typeof(uint))   return token.Value<uint>();
            if (targetType == typeof(long))   return token.Value<long>();
            if (targetType == typeof(ulong))  return token.Value<ulong>();
            if (targetType == typeof(short))  return token.Value<short>();
            if (targetType == typeof(byte))   return token.Value<byte>();
            if (targetType == typeof(float))  return token.Value<float>();
            if (targetType == typeof(double)) return token.Value<double>();
            if (targetType == typeof(string)) return token.Value<string>();
            if (targetType == typeof(char))   { var s = token.ToString(); return s.Length > 0 ? s[0] : '\0'; }

            // -- Enums -----------------------------------------------------------
            if (targetType.IsEnum)
            {
                if (token.Type == JTokenType.Integer) return Enum.ToObject(targetType, token.Value<long>());
                return Enum.Parse(targetType, token.ToString(), ignoreCase: true);
            }

            // -- Unity structs ---------------------------------------------------
            if (targetType == typeof(Vector2) && token is JArray a2 && a2.Count >= 2)
                return new Vector2(a2[0].Value<float>(), a2[1].Value<float>());
            if (targetType == typeof(Vector3) && token is JArray a3 && a3.Count >= 3)
                return new Vector3(a3[0].Value<float>(), a3[1].Value<float>(), a3[2].Value<float>());
            if (targetType == typeof(Vector4) && token is JArray a4 && a4.Count >= 4)
                return new Vector4(a4[0].Value<float>(), a4[1].Value<float>(), a4[2].Value<float>(), a4[3].Value<float>());
            if (targetType == typeof(Vector2Int) && token is JArray i2 && i2.Count >= 2)
                return new Vector2Int(i2[0].Value<int>(), i2[1].Value<int>());
            if (targetType == typeof(Vector3Int) && token is JArray i3 && i3.Count >= 3)
                return new Vector3Int(i3[0].Value<int>(), i3[1].Value<int>(), i3[2].Value<int>());
            if (targetType == typeof(Quaternion) && token is JArray aq)
            {
                if (aq.Count >= 4) return new Quaternion(aq[0].Value<float>(), aq[1].Value<float>(), aq[2].Value<float>(), aq[3].Value<float>());
                if (aq.Count == 3) return Quaternion.Euler(aq[0].Value<float>(), aq[1].Value<float>(), aq[2].Value<float>());
            }
            if (targetType == typeof(Color))   return ParseColor(token);
            if (targetType == typeof(Color32)) return (Color32)ParseColor(token);
            if (targetType == typeof(LayerMask))
            {
                if (token.Type == JTokenType.Integer) return (LayerMask)token.Value<int>();
                int bit = LayerMask.NameToLayer(token.ToString());
                return (LayerMask)(bit >= 0 ? (1 << bit) : 0);
            }
            if (targetType == typeof(AnimationCurve) && token is JArray ac)
            {
                var curve = new AnimationCurve();
                foreach (var kt in ac)
                    if (kt is JArray ka && ka.Count >= 2)
                        curve.AddKey(ka[0].Value<float>(), ka[1].Value<float>());
                return curve;
            }

            // -- VRCUrl ----------------------------------------------------------
            if (IsVrcUrl(targetType))
                return BuildVrcUrl(token.ToString());

            // -- UnityEngine.Object reference by asset path ----------------------
            if (typeof(UnityEngine.Object).IsAssignableFrom(targetType))
            {
                // Structured ref: { "assetPath" | "guid" | "scenePath" [, "targetComponentType"] }
                if (token is JObject objRef)
                    return ResolveObjectRef(objRef, targetType);
                if (token.Type != JTokenType.String)
                    throw new Exception($"a {targetType.Name} argument takes an asset path, a hierarchy path or " +
                                        "{assetPath|guid|scenePath}; got " + token.Type);
                var path = token.ToString();
                if (string.IsNullOrEmpty(path))
                    throw new Exception($"an empty string is not a {targetType.Name}; pass JSON null for a null argument");

                // 1.14: a plain string is an asset path when it looks like one, otherwise a hierarchy path
                // (inactive objects included). Nothing silently becomes null any more: a native method
                // given null here crashed the editor and lost the user's work.
                bool assetLike = path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ||
                                 path.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase) ||
                                 path.StartsWith("Library/", StringComparison.OrdinalIgnoreCase);
                if (assetLike)
                {
                    var asset = AssetDatabase.LoadAssetAtPath(path, targetType);
                    if (asset != null) return asset;
                    var any = AssetDatabase.LoadMainAssetAtPath(path);
                    throw new Exception(any == null
                        ? $"no asset at '{path}' (for a {targetType.Name})"
                        : $"the asset at '{path}' is a {any.GetType().Name}, not a {targetType.Name}");
                }
                var go = FindSceneObject(path);
                if (go == null)
                    throw new Exception($"'{path}' is neither an asset path nor a scene object; a {targetType.Name} " +
                                        "argument would be null (use {\"assetPath\": ...} or {\"scenePath\": ...})");
                if (targetType == typeof(GameObject) || targetType == typeof(UnityEngine.Object)) return go;
                if (typeof(Component).IsAssignableFrom(targetType))
                {
                    var c = go.GetComponent(targetType);
                    if (c == null) throw new Exception($"{targetType.Name} not found on scene object '{path}'");
                    return c;
                }
                throw new Exception($"'{path}' is a scene object; a {targetType.Name} needs an asset path");
            }

            // -- Arrays ----------------------------------------------------------
            if (targetType.IsArray && token is JArray arr)
            {
                var elemType = targetType.GetElementType();
                var array = Array.CreateInstance(elemType, arr.Count);
                for (int i = 0; i < arr.Count; i++)
                    array.SetValue(Convert(arr[i], elemType), i);
                return array;
            }

            // -- Generic List<T> -------------------------------------------------
            if (targetType.IsGenericType && targetType.GetGenericTypeDefinition() == typeof(List<>) && token is JArray larr)
            {
                var elemType = targetType.GetGenericArguments()[0];
                var list = (IList)Activator.CreateInstance(targetType);
                foreach (var it in larr)
                    list.Add(Convert(it, elemType));
                return list;
            }

            // -- Plain [Serializable] model from a JSON object ---------------------
            // Keys name serialized fields; a type without any (Unity structs like Rect
            // expose properties) is left to JSON.NET.
            if (token is JObject jobj && IsPlainSerializable(targetType) && TryBuildPlainObject(jobj, targetType, out var built))
                return built;

            // -- Fallback: let JSON.NET try --------------------------------------
            return token.ToObject(targetType);
        }

        private static bool IsPlainSerializable(Type t)
        {
            if (t.IsPrimitive || t.IsEnum || t.IsAbstract || t.IsInterface || t == typeof(string)) return false;
            if (typeof(UnityEngine.Object).IsAssignableFrom(t)) return false;
            if (typeof(IEnumerable).IsAssignableFrom(t)) return false;
            return t.IsValueType || t.GetConstructor(Type.EmptyTypes) != null;
        }

        private static bool IsSerializedField(FieldInfo fi) =>
            fi.IsPublic || fi.GetCustomAttribute<SerializeField>() != null;

        private static bool TryBuildPlainObject(JObject jobj, Type t, out object inst)
        {
            inst = null;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var serialized = new List<string>();
            foreach (var fi in t.GetFields(flags))
                if (IsSerializedField(fi)) serialized.Add(fi.Name);
            if (serialized.Count == 0) return false;

            var fields = new List<(FieldInfo fi, JToken value)>();
            foreach (var prop in jobj.Properties())
            {
                var fi = t.GetField(prop.Name, flags);
                if (fi == null || !IsSerializedField(fi))
                    throw new Exception(
                        $"{t.Name} has no serialized field '{prop.Name}' (fields: {string.Join(", ", serialized)})");
                fields.Add((fi, prop.Value));
            }
            inst = Activator.CreateInstance(t);
            foreach (var (fi, value) in fields)
                fi.SetValue(inst, Convert(value, fi.FieldType));
            return true;
        }

        /// <summary>
        /// Resolve a structured object-reference token -- { assetPath } / { guid } /
        /// { scenePath [, targetComponentType] } -- to a UnityEngine.Object assignable to
        /// <paramref name="targetType"/>. Throws with a descriptive message on failure so
        /// callers surface a useful error instead of a silent null.
        /// </summary>
        public static UnityEngine.Object ResolveObjectRef(JObject objRef, Type targetType)
        {
            var assetPath = objRef["assetPath"]?.ToString();
            var guid      = objRef["guid"]?.ToString();
            if (!string.IsNullOrEmpty(guid))
            {
                var gp = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(gp))
                    throw new Exception("GUID does not resolve to an asset: " + guid);
                assetPath = gp;
            }
            if (!string.IsNullOrEmpty(assetPath))
            {
                var loaded = AssetDatabase.LoadAssetAtPath(assetPath, targetType);
                if (loaded == null)
                    throw new Exception($"No {targetType.Name} at asset path: {assetPath}");
                return loaded;
            }

            var scenePath = objRef["scenePath"]?.ToString();
            if (!string.IsNullOrEmpty(scenePath))
            {
                var go = FindSceneObject(scenePath);
                if (go == null) throw new Exception("Scene object not found: " + scenePath);

                var compTypeName = objRef["targetComponentType"]?.ToString();
                if (!string.IsNullOrEmpty(compTypeName))
                {
                    var ct = OTTLabsMCPEditorUtil.FindTypeInAll(compTypeName);
                    if (ct == null) throw new Exception("targetComponentType not found: " + compTypeName);
                    var c = go.GetComponent(ct);
                    if (c == null) throw new Exception($"{compTypeName} not found on {scenePath}");
                    return c;
                }
                if (targetType == typeof(GameObject) || targetType == typeof(UnityEngine.Object))
                    return go;
                if (typeof(Component).IsAssignableFrom(targetType))
                {
                    var c = go.GetComponent(targetType);
                    if (c == null) throw new Exception($"{targetType.Name} not found on {scenePath}");
                    return c;
                }
                return go;
            }

            throw new Exception("Object reference must provide assetPath, guid, or scenePath.");
        }

        /// <summary>
        /// Resolve a scene GameObject by hierarchy path ("Parent/Child/...").
        /// Searches the active scene first, then every other loaded scene, and in play mode the DontDestroyOnLoad scene.
        /// </summary>
        public static GameObject FindSceneObject(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            var parts = path.Split('/');
            var sm = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            GameObject cur = null;
            foreach (var root in sm.GetRootGameObjects())
                if (root.name == parts[0]) { cur = root; break; }
            for (int s = 0; cur == null && s < UnityEngine.SceneManagement.SceneManager.sceneCount; s++)
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(s);
                if (scene == sm || !scene.isLoaded) continue;
                foreach (var root in scene.GetRootGameObjects())
                    if (root.name == parts[0]) { cur = root; break; }
            }
            for (int i = 1; cur != null && i < parts.Length; i++)
                cur = cur.transform.Find(parts[i])?.gameObject;
            return cur != null || !Application.isPlaying ? cur : FindInDontDestroyOnLoad(parts);
        }

        // SceneManager does not list the DontDestroyOnLoad scene (ClientSim moves its systems and menus there): a probe
        // object moved into it names the scene.
        private static GameObject FindInDontDestroyOnLoad(string[] parts)
        {
            var probe = new GameObject("OTTLabsMCP_DDOLProbe");
            UnityEngine.Object.DontDestroyOnLoad(probe);
            var ddol = probe.scene;
            UnityEngine.Object.DestroyImmediate(probe);
            foreach (var root in ddol.GetRootGameObjects())
            {
                if (root.name != parts[0]) continue;
                var t = root.transform;
                for (int i = 1; i < parts.Length && t != null; i++)
                    t = t.Find(parts[i]);
                if (t != null) return t.gameObject;
            }
            return null;
        }

        public static Color ParseColor(JToken token)
        {
            if (token.Type == JTokenType.String && ColorUtility.TryParseHtmlString(token.ToString(), out Color c))
                return c;
            if (token is JArray a && a.Count >= 3)
                return new Color(a[0].Value<float>(), a[1].Value<float>(), a[2].Value<float>(),
                                 a.Count >= 4 ? a[3].Value<float>() : 1f);
            return Color.white;
        }
    }
}
