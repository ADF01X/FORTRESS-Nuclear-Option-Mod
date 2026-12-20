using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace DFB.Fortress
{
    internal sealed class ModelAsset
    {
        internal sealed class Node
        {
            internal string Name;
            internal int Parent, Kind;
            internal float Parameter;
            internal Vector3 Position, Scale, Axis;
            internal int Anchor, Target;
            internal Quaternion Rotation;
            internal Mesh Mesh;
            internal Material Material;
        }
        internal readonly List<Node> Nodes = new List<Node>();
        internal Transform BuildStore(int sourceIndex, Transform parent)
        {
            var map = new Dictionary<int, Transform>();
            for (int i = sourceIndex; i < Nodes.Count; i++)
            {
                var node = Nodes[i];
                if (i != sourceIndex && !map.ContainsKey(node.Parent)) continue;
                var obj = new GameObject(node.Name); obj.transform.SetParent(i == sourceIndex ? parent : map[node.Parent], false);
                obj.transform.localPosition = i == sourceIndex ? Vector3.zero : node.Position;
                obj.transform.localRotation = i == sourceIndex ? Quaternion.identity : node.Rotation;
                obj.transform.localScale = node.Scale;
                if (node.Mesh != null)
                {
                    obj.AddComponent<MeshFilter>().sharedMesh = node.Mesh;
                    obj.AddComponent<MeshRenderer>().sharedMaterial = node.Material;
                }
                map.Add(i, obj.transform);
            }
            return map[sourceIndex];
        }
        private static int Count(BinaryReader r, int max)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > max) throw new InvalidDataException("Invalid Fortress asset count.");
            return count;
        }
        private static string Text(BinaryReader r)
        {
            int n = Count(r, 8192); byte[] bytes = r.ReadBytes(n);
            if (bytes.Length != n) throw new EndOfStreamException();
            return Encoding.UTF8.GetString(bytes);
        }
        private static float Float(BinaryReader r)
        {
            float f = r.ReadSingle();
            if (float.IsNaN(f) || float.IsInfinity(f)) throw new InvalidDataException("Non-finite Fortress geometry.");
            return f;
        }
        private static Vector3 Vector(BinaryReader r) => new Vector3(Float(r), Float(r), Float(r));
        // The caller retains ownership of the compressed embedded stream.
        internal static ModelAsset Load(Stream compressed, Material fallback)
        {
            if (compressed == null || !compressed.CanRead)
                throw new ArgumentException("A readable compressed Fortress model stream is required.", nameof(compressed));
            var model = new ModelAsset();
            using (var stream = new GZipStream(compressed, CompressionMode.Decompress, leaveOpen: true))
            using (var r = new BinaryReader(stream))
            {
                if (Encoding.ASCII.GetString(r.ReadBytes(8)) != "DFBPACK2") throw new InvalidDataException("Unknown Fortress asset format.");
                var materials = new Material[Count(r, 64)];
                for (int i = 0; i < materials.Length; i++)
                {
                    string name = Text(r);
                    var color = new Color(Float(r), Float(r), Float(r), Float(r));
                    float metallic = Float(r), roughness = Float(r);
                    Shader shader = Shader.Find("Universal Render Pipeline/Lit");
                    var material = shader != null ? new Material(shader) : fallback != null ? new Material(fallback) : new Material(Shader.Find("Standard"));
                    material.name = name;
                    foreach (string property in material.GetTexturePropertyNames()) material.SetTexture(property, null);
                    if (material.HasProperty("_Color")) material.SetColor("_Color", color);
                    if (material.HasProperty("_BaseColor")) material.SetColor("_BaseColor", color);
                    if (material.HasProperty("_Metallic")) material.SetFloat("_Metallic", metallic);
                    if (material.HasProperty("_Glossiness")) material.SetFloat("_Glossiness", 1f - roughness);
                    if (material.HasProperty("_Smoothness")) material.SetFloat("_Smoothness", 1f - roughness);
                    if (color.a < .99f)
                    {
                        if (material.HasProperty("_Surface")) material.SetFloat("_Surface", 1f);
                        if (material.HasProperty("_Blend")) material.SetFloat("_Blend", 0f);
                        if (material.HasProperty("_SrcBlend")) material.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                        if (material.HasProperty("_DstBlend")) material.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                        if (material.HasProperty("_ZWrite")) material.SetFloat("_ZWrite", 0f);
                        material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                        material.SetOverrideTag("RenderType", "Transparent"); material.renderQueue = 3000;
                        material.SetShaderPassEnabled("ShadowCaster", false);
                    }
                    bool gaugeBacklight = name == "DFB_Gauge_Backlight" || name == "DFB_Gauge_Needle";
                    if (gaugeBacklight || name.StartsWith("Nav_") || name.StartsWith("Beacon_"))
                    {
                        material.EnableKeyword("_EMISSION");
                        var emission = color * (gaugeBacklight ? .55f : 3f);
                        if (material.HasProperty("_EmissionColor")) material.SetColor("_EmissionColor", emission);
                        if (material.HasProperty("_EmissiveColor")) material.SetColor("_EmissiveColor", emission);
                    }
                    materials[i] = material;
                }
                int count = Count(r, 4096);
                for (int i = 0; i < count; i++)
                {
                    var n = new Node { Name = Text(r), Parent = r.ReadInt32(), Position = Vector(r) };
                    if (n.Parent >= i || n.Parent < -1 || (i != 0 && n.Parent < 0)) throw new InvalidDataException("Invalid Fortress hierarchy.");
                    n.Rotation = new Quaternion(Float(r), Float(r), Float(r), Float(r));
                    n.Scale = Vector(r); n.Kind = r.ReadInt32(); n.Parameter = Float(r); n.Axis = Vector(r); n.Anchor = r.ReadInt32(); n.Target = r.ReadInt32();
                    if (n.Kind == 10 && (n.Anchor < 0 || n.Target < 0 || n.Anchor >= i || n.Target >= i)) throw new InvalidDataException("Invalid actuator linkage.");
                    int vertices = Count(r, 2000000);
                    if (vertices != 0)
                    {
                        var positions = new Vector3[vertices]; var normals = new Vector3[vertices]; var uv = new Vector2[vertices];
                        for (int v = 0; v < vertices; v++) { positions[v] = Vector(r); normals[v] = Vector(r); uv[v] = new Vector2(Float(r), Float(r)); }
                        int indexCount = Count(r, 6000000);
                        if (indexCount % 3 != 0) throw new InvalidDataException("Incomplete Fortress triangle.");
                        var indices = new int[indexCount];
                        for (int t = 0; t < indexCount; t++) { indices[t] = r.ReadInt32(); if ((uint)indices[t] >= vertices) throw new InvalidDataException("Invalid Fortress vertex index."); }
                        int mi = r.ReadInt32();
                        if ((uint)mi >= materials.Length) throw new InvalidDataException("Invalid Fortress material index.");
                        n.Mesh = new Mesh { name = n.Name, indexFormat = vertices > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16,
                            vertices = positions, normals = normals, uv = uv, triangles = indices };
                        n.Mesh.RecalculateBounds(); n.Mesh.RecalculateTangents(); n.Material = materials[mi];
                    }
                    model.Nodes.Add(n);
                }
                foreach (var node in model.Nodes)
                    if (node.Kind == 20 && ((uint)node.Anchor >= (uint)model.Nodes.Count ||
                        model.Nodes[node.Anchor].Kind != 4 || node.Parameter <= 0f || node.Parameter > 85f ||
                        Mathf.Abs(node.Axis.sqrMagnitude - 1f) > .002f))
                        throw new InvalidDataException("Invalid rear cosmetic turret pivot linkage.");
            }
            model.ValidateRearTurrets();
            return model;
        }

        private void ValidateRearTurrets()
        {
            int mounts = 0, pitches = 0, muzzles = 0;
            for (int index = 0; index < Nodes.Count; index++)
            {
                var node = Nodes[index];
                switch (node.Kind)
                {
                    case NativeBattery.RearYawKind:
                        mounts++;
                        if (node.Parent < 0) throw new InvalidDataException("Missing aft mounting frame.");
                        var parent = Nodes[node.Parent];
                        if (parent.Kind != 0 || Quaternion.Angle(node.Rotation, Quaternion.identity) > .01f ||
                            (node.Axis - Vector3.up).sqrMagnitude > .001f || node.Parameter <= 0f || node.Parameter > 180f ||
                            Nodes.FindAll(n => n.Parent == index && n.Kind == NativeBattery.RearPitchKind).Count != 1)
                            throw new InvalidDataException("Invalid independent aft yaw pivot: " + node.Name);
                        break;
                    case NativeBattery.RearPitchKind:
                        pitches++;
                        if (node.Parent < 0 || Nodes[node.Parent].Kind != NativeBattery.RearYawKind ||
                            Quaternion.Angle(node.Rotation, Quaternion.identity) > .01f ||
                            (node.Axis + Vector3.right).sqrMagnitude > .001f || node.Parameter <= 0f || node.Parameter > 85f ||
                            Nodes.FindAll(n => n.Parent == index && n.Kind == NativeBattery.RearMuzzleKind).Count != 2)
                            throw new InvalidDataException("Invalid independent aft pitch pivot: " + node.Name);
                        break;
                    case NativeBattery.RearMuzzleKind:
                        muzzles++;
                        if (node.Parent < 0 || Nodes[node.Parent].Kind != NativeBattery.RearPitchKind || node.Mesh != null ||
                            Vector3.Angle(node.Rotation * Vector3.forward, Vector3.forward) > 1f)
                            throw new InvalidDataException("Invalid aft muzzle locator: " + node.Name);
                        break;
                }
            }
            if (mounts == 0 && pitches == 0 && muzzles == 0) return;
            if (mounts != 4 || pitches != 4 || muzzles != 8 || Nodes.Exists(node => node.Kind == 20))
                throw new InvalidDataException("Independent aft turret groups are missing or mixed with old followers.");
        }
        internal Transform[] Build(Transform parent)
        {
            var transforms = new Transform[Nodes.Count];
            for (int i = 0; i < Nodes.Count; i++)
            {
                var n = Nodes[i]; var go = new GameObject(n.Name); var t = go.transform;
                t.SetParent(n.Parent < 0 ? parent : transforms[n.Parent], false);
                t.localPosition = n.Position; t.localRotation = n.Rotation; t.localScale = n.Scale;
                if (n.Mesh != null) { go.AddComponent<MeshFilter>().sharedMesh = n.Mesh; go.AddComponent<MeshRenderer>().sharedMaterial = n.Material; }
                if (n.Kind == 11 || n.Kind == 18) go.SetActive(false); // The native loadout owns store and rack visibility.
                transforms[i] = t;
            }
            return transforms;
        }
    }
}
