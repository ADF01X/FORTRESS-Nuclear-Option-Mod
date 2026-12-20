using System;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class NativeFlightBaseline
    {
        internal const float MaxTakeoffMassKg = 150000f;
        internal const int PropellerEngineCount = 6;
        internal const float EngineThrustTonneForce = 20f;
        internal const float ReferenceThrustMassKg = PropellerEngineCount * EngineThrustTonneForce * 1000f;
        internal static float RatedStaticThrustNewtons => ReferenceThrustMassKg * Physics.gravity.magnitude;
        private const float DefaultFuelConsumptionMultiplier = .50f;
        private static readonly System.Reflection.FieldInfo IdleFuel = AccessTools.Field(typeof(Turbofan), "fuelConsumptionMin");
        private static readonly System.Reflection.FieldInfo FullFuel = AccessTools.Field(typeof(Turbofan), "fuelConsumptionMax");
        private static readonly System.Reflection.FieldInfo EngineNozzles = AccessTools.Field(typeof(Turbofan), "nozzles");
        private static readonly System.Reflection.FieldInfo NozzleAfterburners = AccessTools.Field(typeof(JetNozzle), "afterburners");
        private static readonly System.Reflection.FieldInfo AfterburnerFuel = AccessTools.Field(AccessTools.Inner(typeof(JetNozzle), "Afterburner"), "fuelConsumption");
        private static ConfigEntry<float> fuelConsumptionMultiplier;
        private static float donorIdleFuelDraw, donorFullFuelDraw;
        internal static float AppliedFuelConsumptionMultiplier { get; private set; } = DefaultFuelConsumptionMultiplier;

        internal static void BindSettings(ConfigFile config)
        {
            FortressRadar.BindSettings(config);
            FortressFlightControls.BindSettings(config);
            FortressPropellerMotion.BindSettings(config);
            FortressPropellerAudio.BindSettings(config);
            fuelConsumptionMultiplier = config.Bind("Fortress Flight", "FuelConsumptionMultiplier", DefaultFuelConsumptionMultiplier,
                new ConfigDescription("Fortress native engine fuel use relative to the stock donor. Applied when the game loads.",
                    new AcceptableValueRange<float>(.10f, 1f)));
        }

        private static JetNozzle[] Nozzles(Turbofan engine) =>
            (JetNozzle[])EngineNozzles.GetValue(engine) ?? Array.Empty<JetNozzle>();

        private static void ConfigureFuelConsumption(Aircraft aircraft, Turbofan[] engines)
        {
            if (IdleFuel?.FieldType != typeof(float) || FullFuel?.FieldType != typeof(float) ||
                EngineNozzles?.FieldType != typeof(JetNozzle[]) || NozzleAfterburners == null || AfterburnerFuel?.FieldType != typeof(float))
                throw new InvalidOperationException("The native engine fuel consumption settings were not found.");
            float scale = fuelConsumptionMultiplier?.Value ?? DefaultFuelConsumptionMultiplier;
            AppliedFuelConsumptionMultiplier = scale;
            float oldIdle = 0f, oldFull = 0f, oldAfterburner = 0f;
            foreach (var engine in engines)
            {
                float idle = (float)IdleFuel.GetValue(engine), full = (float)FullFuel.GetValue(engine);
                if (!float.IsFinite(idle) || !float.IsFinite(full) || idle < 0f || full <= 0f)
                    throw new InvalidOperationException("Fortress inherited an invalid native engine fuel rate.");
                IdleFuel.SetValue(engine, idle * scale);
                FullFuel.SetValue(engine, full * scale);
                oldIdle += idle;
                oldFull += full;
            }
            foreach (var nozzle in engines.SelectMany(Nozzles).Distinct())
            {
                if (nozzle == null || !nozzle.transform.IsChildOf(aircraft.transform))
                    throw new InvalidOperationException("Fortress engine nozzle is not part of its private template.");
                if (!(NozzleAfterburners.GetValue(nozzle) is Array stages)) continue;
                foreach (var stage in stages)
                {
                    float consumption = (float)AfterburnerFuel.GetValue(stage);
                    AfterburnerFuel.SetValue(stage, consumption * scale);
                    oldAfterburner += consumption;
                }
            }
            donorIdleFuelDraw = oldIdle;
            donorFullFuelDraw = oldFull;
            Plugin.Log.LogInfo($"Fortress engine fuel: multiplier={scale:F2};engines={engines.Length};" +
                $"dry_idle_kg_per_tick={oldIdle:F3}->{oldIdle * scale:F3};dry_full_kg_per_tick={oldFull:F3}->{oldFull * scale:F3};" +
                $"maximum_afterburner_kg_per_tick={oldAfterburner:F3}->{oldAfterburner * scale:F3}.");
        }

        internal static float FullRpmFuelDraw(Turbofan[] engines) => engines.Sum(engine =>
            (float)FullFuel.GetValue(engine) + Nozzles(engine).Sum(nozzle => nozzle.GetFuelConsumption()));

        internal static bool HasConfiguredHalfRate(Turbofan[] engines) => engines.Length == 2 && donorFullFuelDraw > 0f &&
            Mathf.Approximately(AppliedFuelConsumptionMultiplier, .5f) &&
            Mathf.Abs(engines.Sum(engine => (float)IdleFuel.GetValue(engine)) - .5f * donorIdleFuelDraw) < .001f &&
            Mathf.Abs(engines.Sum(engine => (float)FullFuel.GetValue(engine)) - .5f * donorFullFuelDraw) < .001f;

        // Initial lift-area mapping from the supplied CAD planform, not a full flight model.
        internal static void Configure(Aircraft aircraft)
        {
            if (!(((Unit)aircraft).definition is AircraftDefinition definition) || definition.aircraftInfo == null)
                throw new InvalidOperationException("Fortress has no native aircraft information to copy.");
            FortressRadar.Configure(aircraft);
            var donor = definition.aircraftInfo;
            definition.aircraftInfo = new AircraftInfo
            {
                emptyWeight = donor.emptyWeight,
                maxSpeed = donor.maxSpeed,
                stallSpeed = donor.stallSpeed,
                maneuverability = donor.maneuverability,
                maxWeight = MaxTakeoffMassKg
            };
            var engines = aircraft.GetComponentsInChildren<Turbofan>(true);
            if (engines.Length != 2 || engines.Any(engine => !float.IsFinite(engine.staticThrust) || engine.staticThrust <= 0f))
                throw new InvalidOperationException("Fortress must have two native thrust groups with valid installed power.");
            float donorThrust = engines.Sum(engine => engine.GetMaxThrust());
            float bankThrust = RatedStaticThrustNewtons / engines.Length;
            foreach (var engine in engines)
            {
                // Each native thrust group represents the three propeller engines on that wing.
                float nozzleContribution = engine.GetMaxThrust() - engine.staticThrust;
                engine.staticThrust = bankThrust - nozzleContribution;
                if (!float.IsFinite(engine.staticThrust) || engine.staticThrust <= 0f)
                    throw new InvalidOperationException("Invalid Fortress bank thrust after native nozzle contribution.");
            }
            ConfigureFuelConsumption(aircraft, engines);
            float fuelCapacity = aircraft.GetComponentsInChildren<FuelTank>(true).Sum(tank => tank.FuelCapacity);
            Plugin.Log.LogInfo($"Fortress takeoff balance: donor_max_mass_kg={donor.maxWeight:F0};" +
                $"own_max_mass_kg={definition.aircraftInfo.maxWeight:F0};fuel_capacity_kg={fuelCapacity:F0};" +
                $"native_rated_thrust_n={donorThrust:F0}->{engines.Sum(engine => engine.GetMaxThrust()):F0};" +
                $"display_engines={PropellerEngineCount};per_engine_tonne_force={EngineThrustTonneForce:F1};" +
                $"reference_mass_kg={ReferenceThrustMassKg:F0}.");

            var area = AccessTools.Field(typeof(AeroPart), "wingArea");
            var parts = aircraft.GetComponentsInChildren<AeroPart>(true);
            void Map(string label, Func<AeroPart, bool> matches, float target)
            {
                var group = parts.Where(matches).ToArray(); float total = group.Sum(p => (float)area.GetValue(p));
                if (total <= 0) throw new InvalidOperationException("Missing aerodynamic group " + label);
                foreach (var p in group) p.SetWingArea((float)area.GetValue(p) * target / total);
                Plugin.Log.LogInfo($"Fortress initial CAD lift area {label}: {total:F2} -> {target:F2} square metres");
            }
            // Darkreach's canted wingtip parts mostly generate side force. Keep their donor areas and retain
            // the established scale of the approximately horizontal main wing, ailerons and flaps.
            bool IsCantedWingtip(AeroPart p) => p.name.StartsWith("wingtip_", StringComparison.Ordinal);
            bool IsMainwing(AeroPart p) => p.name.StartsWith("wing", StringComparison.Ordinal) ||
                p.name.StartsWith("aileron", StringComparison.Ordinal) || p.name.StartsWith("flap_", StringComparison.Ordinal);
            float donorMainwingArea = parts.Where(IsMainwing).Sum(p => p.WingArea);
            float donorTipArea = parts.Where(IsCantedWingtip).Sum(p => p.WingArea);
            if (donorMainwingArea <= donorTipArea || donorTipArea <= 0f)
                throw new InvalidOperationException("Darkreach main wing and canted tip groups are missing");
            Map("mainwing", p => IsMainwing(p) && !IsCantedWingtip(p),
                677.722f * (1f - donorTipArea / donorMainwingArea));
            Plugin.Log.LogInfo($"Fortress lateral baseline retained donor canted wingtip area {donorTipArea:F2} square metres");
            Map("pitch_surfaces", p => p.name.StartsWith("rudder_", StringComparison.Ordinal), 42.1195f);
            Map("fixed_tail", p => p.name.StartsWith("vstab", StringComparison.Ordinal) || p.name == "hstab", 116.568f);
        }
        internal static void BindCanards(Aircraft aircraft, Transform[] nodes)
        {
            var parts=aircraft.GetComponentsInChildren<AeroPart>(true);
            var normal=AccessTools.Field(typeof(AeroPart),"liftNormal");
            var center=AccessTools.Field(typeof(AeroPart),"centerOfLift");
            var airfoil=AccessTools.Field(typeof(AeroPart),"airfoil");
            var parameters=(((Unit)aircraft).definition as AircraftDefinition)?.aircraftParameters;
            Airfoil donorPolar=null;
            foreach(string side in new[]{"R","L"})
            {
                var part=parts.First(p=>p.name=="intake_"+side);
                float sign=Mathf.Sign(aircraft.transform.InverseTransformPoint(part.transform.position).x);
                var pivot=nodes.First(t=>t.name.StartsWith("Control_Canard_",StringComparison.Ordinal) && Mathf.Sign(aircraft.transform.InverseTransformPoint(t.position).x)==sign);
                part.SetWingArea(25.2545f);normal.SetValue(part,pivot);center.SetValue(part,Vector3.zero);
                if (airfoil?.GetValue(part) is int index && parameters?.airfoils != null &&
                    index >= 0 && index < parameters.airfoils.Length)
                    donorPolar=parameters.airfoils[index];
                Plugin.Log.LogInfo($"Fortress canard {side}: native lift at {pivot.localPosition}, area 25.2545 square metres");
            }
            FortressFlightControls.ConfigureCanardPolar(donorPolar);
        }
    }
}
