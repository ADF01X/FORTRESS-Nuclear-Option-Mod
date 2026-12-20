using System;
using System.IO;
using System.Linq;
using HarmonyLib;
using Mirage;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class AircraftRegistry
    {
        internal const string Key = "DFB_Fortress";
        internal const float BaseRadarCrossSection = 25f;
        internal static ModelAsset Model;
        internal static AircraftDefinition Definition;
        private const int PrefabHash = 1330009154;
        private static GameObject templates;

        internal static void Register(Encyclopedia enc)
        {
            if (Encyclopedia.Lookup.TryGetValue(Key, out var existing))
            {
                Definition = existing as AircraftDefinition; return;
            }
            var stock = enc.aircraft.FirstOrDefault(a => a != null &&
                ((a.unitName ?? "").IndexOf("Darkreach", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 (a.code ?? "").StartsWith("SFB-81", StringComparison.OrdinalIgnoreCase)));
            if (stock == null || stock.unitPrefab == null)
                throw new InvalidOperationException("The stock Darkreach heavy-bomber prototype is unavailable. Found: " +
                    string.Join(", ", enc.aircraft.Select(a => a.jsonKey + "=" + a.unitName)));
            if (Resources.FindObjectsOfTypeAll<NetworkIdentity>().Any(n => n.PrefabHash == PrefabHash))
                throw new InvalidOperationException("Fortress network prefab hash is already in use.");
            var fallback = stock.unitPrefab.GetComponentsInChildren<MeshRenderer>(true)
                .OrderByDescending(r => r.GetComponent<MeshFilter>()?.sharedMesh != null ? r.GetComponent<MeshFilter>().sharedMesh.bounds.size.sqrMagnitude : 0f)
                .Select(r => r.sharedMaterial).FirstOrDefault(m => m != null);
            using (var modelStream = FortressEmbeddedAssets.Open(FortressEmbeddedAssets.ModelFile))
                Model = ModelAsset.Load(modelStream, fallback);
            templates = new GameObject("DFB_Fortress_Prototype_Templates");
            templates.SetActive(false); UnityEngine.Object.DontDestroyOnLoad(templates);
            var prefab = UnityEngine.Object.Instantiate(stock.unitPrefab, templates.transform, false);
            prefab.name = Key; prefab.SetActive(true);
            var def = UnityEngine.Object.Instantiate(stock);
            def.name = Key; def.jsonKey = Key; def.WorkshopTag = Key;
            def.width = 100f; def.length = 55.9f; def.height = 14.3f;
            def.radarSize = BaseRadarCrossSection;
            def.spawnOffset=new Vector3(0,6.25f,0);def.restRotation=Vector3.zero;
            def.aircraftParameters = UnityEngine.Object.Instantiate(stock.aircraftParameters);
            def.aircraftParameters.name = Key + "_Parameters";
            def.unitPrefab = prefab;
            prefab.GetComponent<NetworkIdentity>().PrefabHash = PrefabHash;
            var aircraft = prefab.GetComponent<Aircraft>(); ((Unit)aircraft).definition = def;
            aircraft.RCS = def.radarSize;
            NativeFlightBaseline.Configure(aircraft);
            var originalRenderers = prefab.GetComponentsInChildren<Renderer>(true);
            var hidden = originalRenderers.Where(r => !KeepStockRenderer(r.transform, prefab.transform)).ToArray();
            foreach (var r in hidden) r.enabled = false;
            var nodes = Model.Build(prefab.transform);
            FortressLiveries.Configure(aircraft, def.aircraftParameters, nodes);
            FortressNavigationEffects.Configure(aircraft, Model, nodes);
            FortressCockpit.Configure(aircraft, nodes);
            FortressNativeCockpitControls.Configure(enc, aircraft, Model, nodes);
            FortressPanorama.Configure(aircraft, nodes);
            NativeFlightBaseline.BindCanards(aircraft,nodes);
            NativeLandingGear.Configure(aircraft, nodes);
            NativeEngineHulls.Configure(aircraft, nodes);
            FortressFlareDispenser.Configure(aircraft, nodes, templates.transform);
            FortressWingJammer.Configure(enc, aircraft, nodes);
            FortressRoundGauges.Configure(aircraft, Model, nodes);
            FortressCondensation.Configure(enc, aircraft, nodes);
            var stockPropeller = FortressPropellerMotion.ReadStockPropeller(enc);
            FortressPropellerAudio.Configure(stockPropeller, aircraft, nodes);
            FortressPropellerMotion.Configure(stockPropeller, aircraft, Model, nodes);
            prefab.AddComponent<StockVisualGuard>().Configure(hidden);
            prefab.AddComponent<AirframeAnimator>().Configure(aircraft, Model, nodes);
            FortressOutboardTail.Configure(aircraft, Model, nodes);
            PayloadRegistry.Configure(enc, aircraft, def, nodes, templates.transform);
            NativeBattery.Configure(enc, aircraft, def, nodes, templates.transform);
            FortressTurretOrders.Configure(aircraft, nodes);
            FortressDirectionalJammers.Configure(enc, aircraft, def, nodes, templates.transform);
            FortressStatusDiagram.Configure(def.aircraftParameters, aircraft, templates.transform);
            def.CacheMass();
            FortressPerformance.Configure(aircraft);
            FortressPresentation.Configure(def, aircraft);
            FortressGearStrength.Configure(aircraft);
            FortressStructure.Configure(aircraft);
            FortressCrashWreck.Configure(aircraft, nodes[0]);
            ((INetworkDefinition)def).LookupIndex = enc.IndexLookup.Count;
            enc.aircraft.Add(def); enc.IndexLookup.Add(def); Encyclopedia.Lookup.Add(Key, def); enc.SortByValue();
            AccessTools.Field(typeof(Encyclopedia), "aircraftAndVehiclesCache")?.SetValue(enc, null);
            Definition = def;
            FortressTakeoffMusic.Bind(def.aircraftParameters);
            Plugin.Log.LogInfo($"Registered {Key}: {Model.Nodes.Count} model nodes; stock donor {stock.jsonKey}. " +
                "Custom cockpit anchors installed; flight, collision and runway validation pending.");
        }
        private static bool KeepStockRenderer(Transform t, Transform root)
        {
            while (t != null && t != root)
            {
                var name = t.name.ToLowerInvariant();
                // The custom recessed cabin replaces all donor visual geometry.
                // Native Pilot objects remain for authority, ejection and HUD logic.
                t = t.parent;
            }
            return false;
        }
    }
    public sealed class StockVisualGuard : MonoBehaviour
    {
        [SerializeField] private Renderer[] hidden;
        internal void Configure(Renderer[] renderers) => hidden = renderers;
        private void LateUpdate()
        {
            if (hidden != null) foreach (var renderer in hidden) if (renderer != null && renderer.enabled) renderer.enabled = false;
        }
    }
}
