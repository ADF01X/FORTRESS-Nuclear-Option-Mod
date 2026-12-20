using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed class FortressWingJammer : MonoBehaviour
    {
        internal const float NominalCapacityKj = 10000f;
        private const float FullThrottleChargeKw = 250f;
        private static readonly FieldInfo MaxCharge = AccessTools.Field(typeof(PowerSupply), "maxCharge");
        private static readonly FieldInfo ExtraCapacitance = AccessTools.Field(typeof(PowerSupply), "extraCapacitance");
        private static readonly FieldInfo PowerSources = AccessTools.Field(typeof(PowerSupply), "powerSources");
        private static readonly FieldInfo ChargePerRpm = AccessTools.Field(typeof(PowerSupply), "chargePerRPM");
        private static readonly FieldInfo Usage = AccessTools.Field(typeof(RadarJammer), "powerUsage");
        private static readonly FieldInfo Capacitance = AccessTools.Field(typeof(RadarJammer), "capacitance");
        private static readonly FieldInfo PreviousIntensity = AccessTools.Field(typeof(RadarJammer), "jamIntensityPrev");
        private static readonly FieldInfo CurrentIntensity = AccessTools.Field(typeof(RadarJammer), "jamIntensityCurrent");
        private static readonly FieldInfo LastActivated = AccessTools.Field(typeof(RadarJammer), "lastActivated");
        private static readonly FieldInfo DischargeSource = AccessTools.Field(typeof(RadarJammer), "dischargeSource");
        private static readonly string[] CopiedFields = { "powerUsage", "capacitance", "jammingIntensity", "dischargeVolume", "dischargeSound", "volumeMultiplier" };

        [SerializeField] private AeroPart support;
        [SerializeField] private RadarJammer pod;

        internal AeroPart Support => support;
        internal RadarJammer Pod => pod;
        internal bool CanEmit => support != null && support.hitPoints > 0f && !support.IsDetached() &&
            pod != null && pod.aircraft != null && !pod.aircraft.disabled;
        internal float SuppliedJamming => pod == null ? 0f : (float)PreviousIntensity.GetValue(pod);
        internal float PowerUsage => pod == null ? 0f : (float)Usage.GetValue(pod);
        internal static float BaseCapacity(PowerSupply power) => (float)MaxCharge.GetValue(power);
        internal static float Capacity(PowerSupply power) => BaseCapacity(power) + (float)ExtraCapacitance.GetValue(power);

        internal static void Configure(Encyclopedia encyclopedia, Aircraft aircraft, Transform[] nodes)
        {
            var stockMount = encyclopedia.weaponMounts.SingleOrDefault(mount => mount?.prefab != null && mount.prefab.name == "ECMPod1");
            var stock = stockMount?.prefab.GetComponentInChildren<RadarJammer>(true);
            var stockOwn = aircraft.GetComponentsInChildren<RadarJammer>(true).SingleOrDefault();
            var power = aircraft.GetPowerSupply();
            if (stock == null || stockOwn == null || power == null || aircraft.gameObject.activeInHierarchy ||
                stock.displayName != stockOwn.displayName || stock.displayImage == null || !stock.chargeable)
                throw new InvalidOperationException("Fortress requires the native Radar ECM pod and its inherited aircraft power supply.");

            float originalTotal = BaseCapacity(power) + (float)Capacitance.GetValue(stockOwn);
            float contribution = (float)Capacitance.GetValue(stock);
            float templateCapacity = NominalCapacityKj - 2f * contribution;
            if (!float.IsFinite(templateCapacity) || contribution < 0f || templateCapacity <= 0f)
                throw new InvalidOperationException("Invalid native ECM capacitor contribution.");
            var sources = (GameObject[])PowerSources.GetValue(power);
            var generators = sources?.Select(source => source == null ? null : source.GetComponent<Turbofan>()).ToArray();
            if (generators == null || generators.Length == 0 || generators.Any(engine => engine == null))
                throw new InvalidOperationException("Fortress requires native engine-driven generators.");
            float fullRpm = generators.Sum(engine => engine.GetMaxRPM());
            if (!float.IsFinite(fullRpm) || fullRpm <= 0f)
                throw new InvalidOperationException("Invalid full-throttle RPM for the native generators.");
            float chargeRate = FullThrottleChargeKw / fullRpm;
            float idleChargeKw = chargeRate * generators.Sum(engine => engine.GetMinRPM());
            var wingParts = aircraft.GetComponentsInChildren<AeroPart>(true);
            foreach (int side in new[] { -1, 1 })
            {
                bool port = side < 0;
                var wing = wingParts.Single(part => part.name == (port ? "wing2_L" : "wing2_R"));
                string lensName = port ? "Crank_Navigation_Light_-1_Nav_Red" : "Crank_Navigation_Light_1_Nav_Green";
                var fixture = nodes.Single(node => node.name == lensName);
                var lens = fixture.GetComponent<MeshFilter>();
                if (wing.parentUnit != aircraft || fixture.parent != nodes[0] || lens?.sharedMesh == null)
                    throw new InvalidOperationException("Fortress ECM pod must be fitted to a fixed wing block: " + lensName);

                var functional = new GameObject(port ? "Fortress_Wing_ECM_Port" : "Fortress_Wing_ECM_Starboard");
                functional.transform.SetParent(fixture, false);
                functional.transform.localPosition = lens.sharedMesh.bounds.center;
                var jammer = functional.AddComponent<RadarJammer>();
                jammer.aircraft = aircraft;
                jammer.displayName = stock.displayName;
                jammer.displayImage = stock.displayImage;
                jammer.chargeable = stock.chargeable;
                foreach (string name in CopiedFields)
                {
                    var field = AccessTools.DeclaredField(typeof(RadarJammer), name);
                    field.SetValue(jammer, field.GetValue(stock));
                }
                var ownership = functional.AddComponent<FortressWingJammer>();
                ownership.support = wing;
                ownership.pod = jammer;
                Plugin.Log.LogInfo($"Fortress ECM wing station {functional.name}: donor={stockMount.jsonKey};" +
                    $"support={wing.name};aircraft_position_m={aircraft.transform.InverseTransformPoint(functional.transform.position):F3};" +
                    $"draw_kW={ownership.PowerUsage:F1};native_intensity={jammer.GetMaxJammingIntensity():F1};pod_capacitance_kJ={contribution:F0}.");
            }

            // Store the base values on the template. The two native pods add their capacity in Awake.
            UnityEngine.Object.DestroyImmediate(stockOwn);
            MaxCharge.SetValue(power, templateCapacity);
            ChargePerRpm.SetValue(power, chargeRate);
            Plugin.Log.LogInfo($"Fortress native capacitor: stock_total_kJ={originalTotal:F0};" +
                $"new_base_kJ={templateCapacity:F0};native_pod_contribution_kJ={contribution:F0}x2;" +
                $"ready_total_kJ={NominalCapacityKj:F0};full_throttle_kW={FullThrottleChargeKw:F1};idle_kW={idleChargeKw:F1};" +
                $"charge_per_RPM={chargeRate:G};ordinary_hardpoints_untouched=True.");
        }

        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(RadarJammer), nameof(RadarJammer.Fire)),
                prefix: new HarmonyMethod(typeof(FortressWingJammer), nameof(BeforeFire)));
        }

        private static bool BeforeFire(RadarJammer __instance)
        {
            var owner = __instance.GetComponent<FortressWingJammer>();
            if (owner == null || owner.pod != __instance) return true;
            if (owner.CanEmit)
            {
                __instance.ammo = 1;
                return true;
            }
            owner.ClearEmission();
            return false;
        }

        private void Awake()
        {
            if (support == null || pod == null) return;
            support.OnDetach += OnSupportDetached;
            support.onApplyDamage += OnSupportDamaged;
        }

        private void OnSupportDetached(UnitPart part) => ClearEmission();

        private void OnSupportDamaged(UnitPart.OnApplyDamage damage)
        {
            if (!CanEmit) ClearEmission();
        }

        private void ClearEmission()
        {
            if (pod == null) return;
            float jamming = SuppliedJamming;
            if (pod.aircraft != null && jamming != 0f) pod.aircraft.AddECMIntensity(-jamming);
            PreviousIntensity.SetValue(pod, 0f);
            CurrentIntensity.SetValue(pod, 0f);
            LastActivated.SetValue(pod, float.NegativeInfinity);
            if (DischargeSource.GetValue(pod) is AudioSource source && source != null) source.Stop();
            pod.ammo = 0;
            pod.enabled = false;
        }

        private void OnDestroy()
        {
            if (support != null)
            {
                support.OnDetach -= OnSupportDetached;
                support.onApplyDamage -= OnSupportDamaged;
            }
            ClearEmission();
        }
    }
}
