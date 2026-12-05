using System;
using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace OTTLabs.Editor.MCP
{
    /// <summary>What the mesh passes share: reading meshes (unreadable ones too), saving generated assets, assigning meshes.</summary>
    internal static class OTTLabsMCPAvatarMeshes
    {
        public static Mesh MeshOf(GameObject go)
        {
            if (go == null) return null;
            var mf = go.GetComponent<MeshFilter>();
            if (mf != null && mf.sharedMesh != null) return mf.sharedMesh;
            var smr = go.GetComponent<SkinnedMeshRenderer>();
            return smr != null ? smr.sharedMesh : null;
        }

        public static Mesh MeshOf(Renderer r)
        {
            if (r is SkinnedMeshRenderer smr) return smr.sharedMesh;
            if (r is MeshRenderer)
            {
                var mf = r.GetComponent<MeshFilter>();
                return mf != null ? mf.sharedMesh : null;
            }
            return null;
        }

        /// <summary>
        /// The mesh as a buffer. An import without Read/Write keeps its data in the editor; a readable copy of it is
        /// read then, so no import setting has to change.
        /// </summary>
        public static MeshBuffer Read(Mesh mesh, bool withShapes = true)
        {
            if (mesh.isReadable) return MeshBuffer.Read(mesh, withShapes);
            var copy = UnityEngine.Object.Instantiate(mesh);
            try
            {
                var so = new SerializedObject(copy);
                var readable = so.FindProperty("m_IsReadable");
                if (readable != null)
                {
                    readable.boolValue = true;
                    so.ApplyModifiedPropertiesWithoutUndo();
                }
                var buffer = MeshBuffer.Read(copy, withShapes);
                buffer.name = mesh.name;
                return buffer;
            }
            finally { UnityEngine.Object.DestroyImmediate(copy); }
        }

        public static string SafeName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "asset";
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
                sb.Append(c < 32 || "\\/:*?\"<>|".IndexOf(c) >= 0 ? '_' : c);
            var s = sb.ToString().Trim().TrimEnd('.');
            return s.Length == 0 ? "asset" : s;
        }

        /// <summary>Saves a new asset under a path nothing uses yet and returns that path.</summary>
        public static string SaveAsset(UnityEngine.Object asset, string folder, string name, string extension)
        {
            folder = folder.Replace('\\', '/').TrimEnd('/');
            var err = OTTLabsMCPEditorUtil.EnsureFolder(folder);
            if (err != null) throw new InvalidOperationException(err);
            string path = AssetDatabase.GenerateUniqueAssetPath(folder + "/" + SafeName(name) + extension);
            AssetDatabase.CreateAsset(asset, path);
            return path;
        }

        public static void AssignMesh(GameObject go, Mesh mesh, bool undo)
        {
            var smr = go.GetComponent<SkinnedMeshRenderer>();
            if (smr != null)
            {
                var weights = new List<float>();
                if (smr.sharedMesh != null)
                    for (int i = 0; i < smr.sharedMesh.blendShapeCount; i++) weights.Add(smr.GetBlendShapeWeight(i));
                var bounds = smr.localBounds;
                if (undo) Undo.RecordObject(smr, "Assign mesh");
                smr.sharedMesh = mesh;
                for (int i = 0; i < weights.Count && i < mesh.blendShapeCount; i++) smr.SetBlendShapeWeight(i, weights[i]);
                smr.localBounds = bounds;
                EditorUtility.SetDirty(smr);
                return;
            }
            var mf = go.GetComponent<MeshFilter>();
            if (mf == null) return;
            if (undo) Undo.RecordObject(mf, "Assign mesh");
            mf.sharedMesh = mesh;
            EditorUtility.SetDirty(mf);
        }
    }
}
