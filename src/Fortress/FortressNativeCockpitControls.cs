using System;
using System.Linq;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class FortressNativeCockpitControls
    {
        internal const string RenderPrefix = "CockpitView_LowerCabin_Native_Controls_";
        private const string Binding = "Cockpit_Control_Native_Asset_Binding";
        private const string DonorCabin = "fuselage_F/cockpit/cockpit_int/";

        internal static void Configure(Encyclopedia encyclopedia, Aircraft aircraft, ModelAsset model, Transform[] nodes)
        {
            if (!nodes.Any(node => node.name == Binding)) return;
            var donor = encyclopedia.aircraft.FirstOrDefault(definition => definition?.jsonKey == "CAS1")?.unitPrefab;
            if (donor == null) throw new InvalidOperationException("The A-19 Brawler cockpit control source is unavailable.");

            var stick = RequirePivot(aircraft, model, nodes, "Cockpit_Control_Stick_Pivot", 25);
            var throttle = RequirePivot(aircraft, model, nodes, "Cockpit_Control_Throttle_Pivot", 26);
            var throttleOrigin = nodes.Single(node => node.name == "Cockpit_Control_Native_Throttle_Origin");
            if (throttleOrigin.parent != throttle || stick.GetComponentInChildren<MeshRenderer>(true) != null ||
                throttle.GetComponentInChildren<MeshRenderer>(true) != null)
                throw new InvalidOperationException("The native Fortress control anchors overlap authored moving geometry.");

            var nativeStick = ReadDonor(donor.transform, "joystick", "CAS1_joystick");
            var nativeThrottle = ReadDonor(donor.transform, "throttleZero/throttle", "CAS1_throttle");
            // Native Cockpit.Joystick writes identity at rest. The throttle
            // leaf carries a large imported mesh offset retained below.
            var right = BindRenderer(nativeStick, stick, "Right_Stick", Vector3.zero, Quaternion.identity);
            var left = BindRenderer(nativeThrottle, throttleOrigin, "Left_Throttle", nativeThrottle.transform.localPosition,
                nativeThrottle.transform.localRotation);
            Plugin.Log.LogInfo($"Fortress native cockpit controls: CAS1 right={right.GetComponent<MeshFilter>().sharedMesh.name};" +
                $"left={left.GetComponent<MeshFilter>().sharedMesh.name};material={right.sharedMaterial.name};" +
                $"throttle_leaf_offset_m={left.transform.localPosition.ToString("F4")};" +
                "original_meshes_shared=2;source_behaviours_added=0.");
        }

        private static Transform RequirePivot(Aircraft aircraft, ModelAsset model, Transform[] nodes, string name, int kind)
        {
            int index = Enumerable.Range(0, nodes.Length).Single(i => nodes[i].name == name);
            if (model.Nodes[index].Kind != kind || !nodes[index].IsChildOf(aircraft.transform))
                throw new InvalidOperationException($"Missing Fortress native cockpit input anchor {name}.");
            return nodes[index];
        }

        private static MeshRenderer ReadDonor(Transform donor, string path, string meshName)
        {
            var source = donor.Find(DonorCabin + path)?.GetComponent<MeshRenderer>();
            var mesh = source?.GetComponent<MeshFilter>()?.sharedMesh;
            if (mesh == null || mesh.name != meshName || source.sharedMaterials.Length != mesh.subMeshCount ||
                source.sharedMaterials.Any(material => material == null))
                throw new InvalidOperationException($"The A-19 cockpit renderer is missing its original {meshName} mesh or material.");
            return source;
        }

        private static MeshRenderer BindRenderer(MeshRenderer source, Transform parent, string label, Vector3 offset, Quaternion rotation)
        {
            var view = new GameObject(RenderPrefix + label) { layer = parent.gameObject.layer };
            view.transform.SetParent(parent, false);
            view.transform.localPosition = offset;
            view.transform.localRotation = rotation;
            view.transform.localScale = source.transform.localScale;
            view.AddComponent<MeshFilter>().sharedMesh = source.GetComponent<MeshFilter>().sharedMesh;
            var renderer = view.AddComponent<MeshRenderer>();
            renderer.sharedMaterials = source.sharedMaterials;
            renderer.shadowCastingMode = source.shadowCastingMode;
            renderer.receiveShadows = source.receiveShadows;
            renderer.lightProbeUsage = source.lightProbeUsage;
            renderer.reflectionProbeUsage = source.reflectionProbeUsage;
            return renderer;
        }
    }
}
