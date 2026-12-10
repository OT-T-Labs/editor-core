using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace OTTLabs.Editor.MCP
{
    /// <summary>
    /// Stock VRCFury's components, read and written through their serialized data, so nothing here needs VRCFury to
    /// compile. For an avatar that is not built yet: the objects its toggles' Object Toggle actions turn on and off,
    /// which Merge Meshes counts as toggles like animated ones; when it merges such an object's renderer into another
    /// mesh with a hide blendshape, a blendshape action on every state that toggles the object (shown is 0, hidden 100,
    /// on every renderer that has the shape), as the VRCFury fork's optimizer rewrites its toggles at build time. The
    /// Object Toggle action stays: the object may hold more than the mesh (PhysBones, contacts). The fields that bring
    /// animations (Full Controller controllers, toggles' Animation Clip actions) with the objects their paths name as
    /// VRCFury resolves them, the paths to write so that they name another object, and copies put in their place. And
    /// the bones an Armature Link moves onto the avatar's.
    /// </summary>
    internal static class VRCFuryInterop
    {
        internal sealed class ObjectToggle
        {
            public Component component;
            public string actionsPath;
            public GameObject obj;
            public int mode;
        }

        // VRCFury's ObjectToggleAction.Mode.
        public const int TurnOn = 0, TurnOff = 1, Flip = 2;

        private static readonly string[] States =
            { "state", "localState", "transitionStateIn", "transitionStateOut", "localTransitionStateIn", "localTransitionStateOut" };

        public static bool IsVRCFury(Component c) => c != null && c.GetType().FullName == "VF.Model.VRCFury";

        /// <summary>The feature of a VRCFury component ("Toggle", "ArmatureLink" ...), or null.</summary>
        public static string Feature(SerializedObject so)
        {
            string type = so.FindProperty("content")?.managedReferenceFullTypename;
            return string.IsNullOrEmpty(type) ? null : type.Substring(type.LastIndexOf('.') + 1);
        }

        public static List<ObjectToggle> Read(GameObject root)
        {
            var list = new List<ObjectToggle>();
            foreach (var c in root.GetComponentsInChildren<Component>(true))
            {
                if (!IsVRCFury(c)) continue;
                var so = new SerializedObject(c);
                if (Feature(so) != "Toggle") continue;
                foreach (string state in States)
                {
                    var actions = so.FindProperty("content." + state + ".actions");
                    if (actions == null || !actions.isArray) continue;
                    for (int i = 0; i < actions.arraySize; i++)
                    {
                        var a = actions.GetArrayElementAtIndex(i);
                        if (!(a.managedReferenceFullTypename ?? "").EndsWith(".ObjectToggleAction", StringComparison.Ordinal)) continue;
                        var obj = a.FindPropertyRelative("obj")?.objectReferenceValue as GameObject;
                        if (obj == null || obj == root || !obj.transform.IsChildOf(root.transform)) continue;
                        list.Add(new ObjectToggle { component = c, actionsPath = actions.propertyPath, obj = obj, mode = a.FindPropertyRelative("mode")?.enumValueIndex ?? TurnOn });
                    }
                }
            }
            return list;
        }

        public static bool Toggles(List<ObjectToggle> toggles, Transform t) => toggles.Any(x => x.obj != null && x.obj.transform == t);

        /// <summary>
        /// Whether the object shows while its toggles are off: VRCFury builds a resting state from every toggle's off
        /// state, so an object a toggle turns on rests hidden and one a toggle turns off rests shown.
        /// </summary>
        public static bool RestShown(List<ObjectToggle> toggles, Transform t)
        {
            var mine = toggles.Where(x => x.obj != null && x.obj.transform == t).ToList();
            if (mine.Any(x => x.mode == TurnOn)) return false;
            if (mine.Any(x => x.mode == TurnOff)) return true;
            return t.gameObject.activeSelf;
        }

        /// <summary>Adds the hide blendshape action to every state that toggles t; answers how many.</summary>
        public static int AddHide(List<ObjectToggle> toggles, Transform t, string shape)
        {
            bool restShown = RestShown(toggles, t);
            int added = 0;
            foreach (var x in toggles.Where(x => x.obj != null && x.obj.transform == t))
            {
                var type = x.component.GetType().Assembly.GetType("VF.Model.StateAction.BlendShapeAction");
                var so = new SerializedObject(x.component);
                var actions = so.FindProperty(x.actionsPath);
                if (type == null || actions == null) continue;
                int i = actions.arraySize;
                actions.InsertArrayElementAtIndex(i);
                var a = actions.GetArrayElementAtIndex(i);
                a.managedReferenceValue = Activator.CreateInstance(type, true);
                a.FindPropertyRelative("blendShape").stringValue = shape;
                a.FindPropertyRelative("blendShapeValue").floatValue = x.mode == TurnOn ? 0f : x.mode == TurnOff ? 100f : restShown ? 100f : 0f;
                a.FindPropertyRelative("allRenderers").boolValue = true;
                so.ApplyModifiedPropertiesWithoutUndo();
                EditorUtility.SetDirty(x.component);
                added++;
            }
            return added;
        }

        /// <summary>
        /// A VRCFury field that brings animations along: a Full Controller's controller or a toggle's Animation Clip
        /// action. VRCFury finds the objects their paths name when it builds the avatar: after the Full Controller's
        /// binding rewrites, below the owner (the component's object, or the Full Controller's root override), else below
        /// each parent of it up to the avatar root.
        /// </summary>
        internal sealed class ClipHolder
        {
            public Component component;
            public string feature;
            public string propertyPath;
            public Transform owner;
            public UnityEngine.Object asset;
            public bool rootBindingsApplyToAvatar;
            public readonly List<(string from, string to, bool delete)> rewrites = new List<(string, string, bool)>();
        }

        public static List<ClipHolder> ClipHolders(GameObject root)
        {
            var list = new List<ClipHolder>();
            foreach (var c in root.GetComponentsInChildren<Component>(true))
            {
                if (!IsVRCFury(c)) continue;
                var so = new SerializedObject(c);
                string feature = Feature(so);
                if (feature == "FullController")
                {
                    var rootObj = so.FindProperty("content.rootObjOverride")?.objectReferenceValue as GameObject;
                    var owner = rootObj != null ? rootObj.transform : c.transform;
                    bool rootApplies = so.FindProperty("content.rootBindingsApplyToAvatar")?.boolValue ?? false;
                    var rewrites = new List<(string, string, bool)>();
                    var rw = so.FindProperty("content.rewriteBindings");
                    if (rw != null && rw.isArray)
                        for (int i = 0; i < rw.arraySize; i++)
                        {
                            var e = rw.GetArrayElementAtIndex(i);
                            rewrites.Add((e.FindPropertyRelative("from")?.stringValue, e.FindPropertyRelative("to")?.stringValue,
                                          e.FindPropertyRelative("delete")?.boolValue ?? false));
                        }
                    var controllers = so.FindProperty("content.controllers");
                    if (controllers == null || !controllers.isArray) continue;
                    for (int i = 0; i < controllers.arraySize; i++)
                    {
                        var wrapper = controllers.GetArrayElementAtIndex(i).FindPropertyRelative("controller");
                        var asset = wrapper?.FindPropertyRelative("objRef")?.objectReferenceValue;
                        if (asset == null) continue;
                        var h = new ClipHolder
                        {
                            component = c, feature = feature, propertyPath = wrapper.propertyPath, owner = owner, asset = asset,
                            rootBindingsApplyToAvatar = rootApplies,
                        };
                        h.rewrites.AddRange(rewrites);
                        list.Add(h);
                    }
                }
                else if (feature == "Toggle")
                {
                    foreach (string state in States)
                    {
                        var actions = so.FindProperty("content." + state + ".actions");
                        if (actions == null || !actions.isArray) continue;
                        for (int i = 0; i < actions.arraySize; i++)
                        {
                            var a = actions.GetArrayElementAtIndex(i);
                            if (!(a.managedReferenceFullTypename ?? "").EndsWith(".AnimationClipAction", StringComparison.Ordinal)) continue;
                            var wrapper = a.FindPropertyRelative("clip");
                            var asset = wrapper?.FindPropertyRelative("objRef")?.objectReferenceValue;
                            if (asset == null) continue;
                            list.Add(new ClipHolder { component = c, feature = feature, propertyPath = wrapper.propertyPath, owner = c.transform, asset = asset });
                        }
                    }
                }
            }
            return list;
        }

        /// <summary>Points the field at another asset (a copy), and clears its id the way VRCFury's own setter does.</summary>
        public static void SetAsset(ClipHolder h, UnityEngine.Object asset)
        {
            var so = new SerializedObject(h.component);
            var wrapper = so.FindProperty(h.propertyPath);
            var objRef = wrapper?.FindPropertyRelative("objRef");
            if (objRef == null) throw new InvalidOperationException("The VRCFury field " + h.propertyPath + " on " + h.component.name + " is gone");
            objRef.objectReferenceValue = asset;
            var id = wrapper.FindPropertyRelative("id");
            if (id != null) id.stringValue = "";
            so.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(h.component);
            h.asset = asset;
        }

        /// <summary>The object a path in the holder's animations names for a binding of this type, or null.</summary>
        public static Transform Resolve(ClipHolder h, Transform avatar, string path, Type type)
        {
            if (path == null || h.owner == null) return null;
            string p = Rewrite(h, path);
            if (p == null) return null;
            if (h.owner == avatar || (p == "" && h.rootBindingsApplyToAvatar)) return Valid(avatar, p, type);
            if (!h.owner.IsChildOf(avatar)) return null;
            for (var current = h.owner; current != null; current = current.parent)
            {
                var t = Valid(avatar, Join(PathOf(current, avatar), p), type);
                if (t != null) return t;
                if (current == avatar) break;
            }
            return null;
        }

        /// <summary>
        /// A path to write into the holder's animations that VRCFury resolves to target for a binding of this type: from
        /// the owner or the nearest parent that holds the target, unless a closer object matches first, else from the
        /// avatar root ("/..."). Null when none does.
        /// </summary>
        public static string PathFor(ClipHolder h, Transform avatar, Transform target, Type type)
        {
            if (target == null || h.owner == null || !(target == avatar || target.IsChildOf(avatar))) return null;
            for (var current = h.owner; current != null; current = current.parent)
            {
                if (target == current || target.IsChildOf(current))
                {
                    string candidate = PathOf(target, current);
                    if (Resolve(h, avatar, candidate, type) == target) return candidate;
                }
                if (current == avatar) break;
            }
            string absolute = "/" + PathOf(target, avatar);
            return h.owner != avatar && Resolve(h, avatar, absolute, type) == target ? absolute : null;
        }

        private static string PathOf(Transform t, Transform root) => t == root ? "" : AnimationUtility.CalculateTransformPath(t, root);

        // VRCFury's check of a resolved binding: the object exists below the avatar root and carries the binding's type.
        // Animator bindings always land on the avatar root.
        private static Transform Valid(Transform avatar, string path, Type type)
        {
            if (type == null || path.StartsWith("/", StringComparison.Ordinal)) return null;
            if (typeof(Animator).IsAssignableFrom(type)) return avatar;
            var t = path == "" ? avatar : avatar.Find(path);
            if (t == null) return null;
            if (type == typeof(GameObject)) return t;
            if (!typeof(Component).IsAssignableFrom(type)) return null;
            return t.GetComponent(type) != null ? t : null;
        }

        // VRCFury's path join: a part starting with '/' starts from the avatar root, '..' goes up, '.' and empty parts drop.
        private static string Join(string a, string b)
        {
            var parts = new List<string>();
            foreach (var path in new[] { a, b })
            {
                if (path.StartsWith("/", StringComparison.Ordinal)) parts.Clear();
                foreach (var part in path.Split('/'))
                {
                    if (part == ".." && parts.Count > 0 && parts[parts.Count - 1] != "..") parts.RemoveAt(parts.Count - 1);
                    else if (part != "." && part != "") parts.Add(part);
                }
            }
            return string.Join("/", parts);
        }

        // A Full Controller's binding rewrites, in order; null when one deletes the binding.
        private static string Rewrite(ClipHolder h, string path)
        {
            foreach (var (fromRaw, toRaw, delete) in h.rewrites)
            {
                string from = (fromRaw ?? "").TrimEnd('/');
                string to = (toRaw ?? "").TrimEnd('/');
                if (from == "") path = Join(to, path);
                else if (path.StartsWith(from + "/", StringComparison.Ordinal)) path = Join(to, path.Substring(from.Length + 1));
                else if (path == from) path = to;
                else continue;
                if (delete) return null;
            }
            return path;
        }

        /// <summary>
        /// The bones an Armature Link moves onto the avatar's: its link-from object, or, left empty, the one VRCFury
        /// picks (the hips under a child named like an armature, else the component's own object).
        /// </summary>
        public static Transform LinkFrom(SerializedObject so, Component c)
        {
            var given = so.FindProperty("content.propBone")?.objectReferenceValue as GameObject;
            if (given != null) return given.transform;
            foreach (Transform child in c.transform)
            {
                string name = child.name.ToLowerInvariant();
                if (!name.Contains("armature") && !name.Contains("skeleton")) continue;
                foreach (Transform hip in child)
                    if (hip.name.ToLowerInvariant().Contains("hip")) return hip;
            }
            return c.transform;
        }
    }
}
