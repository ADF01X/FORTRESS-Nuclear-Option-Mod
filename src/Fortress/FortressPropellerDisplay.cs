using System;
using UnityEngine;
using HarmonyLib;

namespace DFB.Fortress
{
    public sealed class FortressPropellerDisplay : MonoBehaviour
    {
        private const float NativeDiskThreshold = .10f, NativeHighDiskThreshold = .55f;

        [SerializeField] private MeshRenderer[] solidBlades, nativeDisks;
        [SerializeField] private MeshFilter[] diskFilters;
        [SerializeField] private Mesh[] lowMeshes, highMeshes;
        private int[] levels;

        internal static FortressPropellerDisplay Configure(PropFan stock, Aircraft aircraft, ModelAsset model,
            Transform[] nodes, int[] indices)
        {
            var stockProps = AccessTools.Field(typeof(PropFan), "props").GetValue(stock) as Array;
            if (stockProps?.Length != 2) throw new InvalidOperationException("The A-19 must supply two native coaxial propeller display stages.");
            int count = indices.Length;
            var result = aircraft.gameObject.AddComponent<FortressPropellerDisplay>();
            result.solidBlades = new MeshRenderer[count];
            result.nativeDisks = new MeshRenderer[count];
            result.diskFilters = new MeshFilter[count];
            result.lowMeshes = new Mesh[count];
            result.highMeshes = new Mesh[count];
            for (int i = 0; i < count; i++)
            {
                var rotor = nodes[indices[i]];
                int stage = rotor.name.EndsWith("_Front", StringComparison.Ordinal) ? 0 : 1;
                var native = stockProps.GetValue(stage);
                var baseRenderer = (MeshRenderer)AccessTools.Field(native.GetType(), "diskRenderer").GetValue(native);
                var nativeMeshes = (Mesh[])AccessTools.Field(native.GetType(), "diskMeshes").GetValue(native);
                if (baseRenderer?.sharedMaterial == null || nativeMeshes?.Length != 2 || nativeMeshes[0] == null || nativeMeshes[1] == null)
                    throw new InvalidOperationException("The A-19 native mesh and material for " + rotor.name + " are missing.");
                foreach (var renderer in rotor.GetComponentsInChildren<MeshRenderer>(true))
                {
                    if (!renderer.name.StartsWith("RotorBlade_", StringComparison.Ordinal) && renderer.name != "Detail_Carbon_Blades") continue;
                    if (result.solidBlades[i] != null) throw new InvalidOperationException("Multiple authored rotor blade groups: " + rotor.name);
                    result.solidBlades[i] = renderer;
                }
                var blade = result.solidBlades[i];
                var bladeMesh = blade?.GetComponent<MeshFilter>()?.sharedMesh;
                if (bladeMesh == null) throw new InvalidOperationException("No authored six-blade mesh on " + rotor.name);

                Vector3 axis = model.Nodes[indices[i]].Axis.normalized;
                float axialMin = float.PositiveInfinity, axialMax = float.NegativeInfinity, radius = 0f;
                foreach (var vertex in bladeMesh.vertices)
                {
                    Vector3 local = rotor.InverseTransformPoint(blade.transform.TransformPoint(vertex));
                    float axial = Vector3.Dot(local, axis);
                    axialMin = Mathf.Min(axialMin, axial);
                    axialMax = Mathf.Max(axialMax, axial);
                    radius = Mathf.Max(radius, (local - axial * axis).magnitude);
                }
                var nativeBounds = nativeMeshes[1].bounds;
                float nativeRadius = Mathf.Max(nativeBounds.extents.x, nativeBounds.extents.y);
                if (radius <= .1f || nativeRadius <= .1f || nativeBounds.size.z <= .001f)
                    throw new InvalidOperationException("Invalid propeller display envelope: " + rotor.name);

                var visual = new GameObject(rotor.name + "_A19_Native_Visual");
                visual.transform.SetParent(rotor, false);
                Quaternion direction = Quaternion.FromToRotation(Vector3.forward, axis);
                Vector3 stockScale = baseRenderer.transform.localScale;
                float radial = radius / nativeRadius;
                float axialScale = (axialMax - axialMin) / nativeBounds.size.z;
                Vector3 scale = new Vector3(radial * Mathf.Sign(stockScale.x), radial * Mathf.Sign(stockScale.y),
                    axialScale * Mathf.Sign(stockScale.z));
                visual.transform.localRotation = direction;
                visual.transform.localScale = scale;
                visual.transform.localPosition = axis * (.5f * (axialMin + axialMax)) - direction * Vector3.Scale(scale, nativeBounds.center);
                var filter = visual.AddComponent<MeshFilter>();
                var rendererCopy = visual.AddComponent<MeshRenderer>();
                filter.sharedMesh = nativeMeshes[0];
                rendererCopy.sharedMaterial = baseRenderer.sharedMaterial;
                rendererCopy.enabled = false;
                rendererCopy.shadowCastingMode = baseRenderer.shadowCastingMode;
                rendererCopy.receiveShadows = baseRenderer.receiveShadows;

                result.nativeDisks[i] = rendererCopy;
                result.diskFilters[i] = filter;
                result.lowMeshes[i] = nativeMeshes[0];
                result.highMeshes[i] = nativeMeshes[1];
            }
            Plugin.Log.LogInfo($"Fortress A-19 propeller display: native_material={result.nativeDisks[0].sharedMaterial.name};" +
                $"front={result.lowMeshes[0].name}/{result.highMeshes[0].name};" +
                $"stages={count};stock_thresholds={NativeDiskThreshold:F2}/{NativeHighDiskThreshold:F2};" +
                "thresholds_above_native_turbofan_idle=True;original_hubs_retained=True.");
            return result;
        }

        private void Awake()
        {
            if (solidBlades?.Length != 12 || nativeDisks?.Length != solidBlades.Length || diskFilters?.Length != solidBlades.Length ||
                lowMeshes?.Length != solidBlades.Length || highMeshes?.Length != solidBlades.Length)
            {
                Plugin.Log.LogError("Fortress A-19 display bindings are missing on the spawned aircraft.");
                return;
            }
            levels = new int[solidBlades.Length];
        }

        internal void SetStage(int stage, float aboveIdleRatio)
        {
            if (levels == null) return;
            // Match A-19's two stock display bands above the custom powerplant's resting idle.
            int level = aboveIdleRatio * Time.timeScale <= NativeDiskThreshold ? 0 : aboveIdleRatio > NativeHighDiskThreshold ? 2 : 1;
            if (levels[stage] == level) return;
            levels[stage] = level;
            bool blurred = level != 0;
            solidBlades[stage].enabled = !blurred;
            nativeDisks[stage].enabled = blurred;
            if (blurred) diskFilters[stage].sharedMesh = level == 2 ? highMeshes[stage] : lowMeshes[stage];
        }

        internal bool TryReadStage(Transform pivot, out int level, out MeshRenderer display)
        {
            level = -1;
            display = null;
            if (levels == null) return false;
            for (int i = 0; i < levels.Length; i++)
            {
                if (nativeDisks[i]?.transform.parent != pivot) continue;
                level = levels[i];
                display = nativeDisks[i];
                return display.sharedMaterial != null && solidBlades[i] != null &&
                    solidBlades[i].enabled == (level == 0) && display.enabled == (level != 0) &&
                    (level == 0 || diskFilters[i]?.sharedMesh == (level == 2 ? highMeshes[i] : lowMeshes[i]));
            }
            return false;
        }
    }
}
