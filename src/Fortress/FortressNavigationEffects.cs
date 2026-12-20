using System;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed class FortressNavigationEffects : MonoBehaviour
    {
        private const float LocalLightRange = 1.4f;
        private static readonly string[] StockNames = { "navlight_L_effects", "navlight_R_effects" };
        private static readonly string[] LensNames = { "Crank_Navigation_Light_-1_Nav_Red", "Crank_Navigation_Light_1_Nav_Green" };

        [SerializeField] private Light[] sources;
        [SerializeField] private MeshFilter[] lenses;
        [SerializeField] private bool[] doubleFlash;
        [SerializeField] private bool[] rapidFlash;
        [SerializeField] private float[] phaseFractions;

        internal static void Configure(Aircraft aircraft, ModelAsset model, Transform[] nodes)
        {
            var controller = aircraft.GetComponent<NavLights>();
            var records = controller == null ? null : AccessTools.Field(typeof(NavLights), "navLights")?.GetValue(controller) as Array;
            if (records == null) throw new InvalidOperationException("The native Fortress navigation-light controller is missing.");
            var lightTargets = records.Cast<object>().SelectMany(record =>
                (GameObject[])AccessTools.Field(record.GetType(), "objects").GetValue(record)).ToLookup(target => target.name);

            var component = aircraft.gameObject.AddComponent<FortressNavigationEffects>();
            component.sources = new Light[LensNames.Length];
            component.lenses = new MeshFilter[LensNames.Length];
            component.doubleFlash = new bool[LensNames.Length];
            component.rapidFlash = new bool[LensNames.Length];
            component.phaseFractions = new float[LensNames.Length];
            for (int i = 0; i < LensNames.Length; i++)
            {
                var target = lightTargets[StockNames[i]].SingleOrDefault();
                var source = target != null ? target.GetComponent<Light>() : null;
                int index = model.Nodes.FindIndex(node => node.Name == LensNames[i]);
                if (source == null || source.type != LightType.Spot || index < 0 || model.Nodes[index].Kind != 19 ||
                    !HasSideColour(source, i))
                    throw new InvalidOperationException("The Fortress wing navigation source is missing: " + StockNames[i]);
                var lens = nodes[index].GetComponent<MeshFilter>();
                if (lens?.sharedMesh == null || lens.transform.parent != nodes[0])
                    throw new InvalidOperationException("The navigation source requires a fixed, molded lens: " + LensNames[i]);

                Vector3 original = aircraft.transform.InverseTransformPoint(source.transform.position);
                float originalRange = source.range;
                // Move the existing GameObject so the native gear and manual switch still control it.
                source.transform.SetParent(lens.transform, true);
                source.transform.localPosition = lens.sharedMesh.bounds.center;
                source.range = Mathf.Min(originalRange, LocalLightRange);
                source.enabled = false;
                component.sources[i] = source;
                component.lenses[i] = lens;
                component.doubleFlash[i] = model.Nodes[index].Axis.x > .5f;
                component.rapidFlash[i] = model.Nodes[index].Axis.y > .5f;
                component.phaseFractions[i] = model.Nodes[index].Parameter;
                Vector3 relocated = aircraft.transform.InverseTransformPoint(source.transform.position);
                Plugin.Log.LogInfo($"Fortress native navigation effect: {source.name}->{lens.name};" +
                    $"original_m={original:F3};fixed_lens_m={relocated:F3};range_m={originalRange:F2}->{source.range:F2};" +
                    $"flash_phase_fraction={component.phaseFractions[i]:F2};double_flash={component.doubleFlash[i]};rapid_flash={component.rapidFlash[i]}.");
            }
        }

        private static bool HasSideColour(Light source, int index) => index == 0
            ? source.color.r > source.color.g && source.color.r > source.color.b
            : source.color.g > source.color.r && source.color.g > source.color.b;

        private void LateUpdate()
        {
            if (sources == null) return;
            for (int i = 0; i < sources.Length; i++)
            {
                var source = sources[i];
                if (source == null) continue;
                bool lit = AirframeAnimator.NavigationFlashIsOn(Time.time, doubleFlash[i], rapidFlash[i], phaseFractions[i]);
                if (source.enabled != lit) source.enabled = lit;
            }
        }

        internal bool TryObserve(out int litMask, out int expectedMask, out float maximumError)
        {
            litMask = expectedMask = 0;
            maximumError = 0f;
            if (sources?.Length != LensNames.Length || lenses?.Length != LensNames.Length ||
                doubleFlash?.Length != LensNames.Length || rapidFlash?.Length != LensNames.Length ||
                phaseFractions?.Length != LensNames.Length) return false;
            for (int i = 0; i < LensNames.Length; i++)
            {
                var source = sources[i];
                var lens = lenses[i];
                if (source == null || lens?.sharedMesh == null || source.name != StockNames[i] || lens.name != LensNames[i] ||
                    source.transform.parent != lens.transform || lens.transform.parent?.name != "Fortress_Visual" ||
                    !source.gameObject.activeInHierarchy || !HasSideColour(source, i) || source.range > LocalLightRange + .001f)
                    return false;
                float offset = Vector3.Distance(source.transform.position, lens.transform.TransformPoint(lens.sharedMesh.bounds.center));
                maximumError = Mathf.Max(maximumError, offset);
                if (source.isActiveAndEnabled) litMask |= 1 << i;
                if (AirframeAnimator.NavigationFlashIsOn(Time.time, doubleFlash[i], rapidFlash[i], phaseFractions[i])) expectedMask |= 1 << i;
            }
            return maximumError < .002f;
        }
    }
}
