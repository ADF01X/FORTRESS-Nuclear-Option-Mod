using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private IEnumerator VerifyNativeWingJammers(Aircraft fixture, Aircraft opposingFixture, Action<bool> complete)
        {
            bool Valid() => IsPilotReviewScene() && fixture != null && fixture != aircraft && fixture.IsServer &&
                fixture.LocalSim && fixture.Player == null && !fixture.disabled && fixture.definition == AircraftRegistry.Definition;
            var pods = fixture != null ? fixture.GetComponentsInChildren<FortressWingJammer>(true) : Array.Empty<FortressWingJammer>();
            var power = fixture?.GetPowerSupply();
            if (!Valid() || opposingFixture == null || opposingFixture.NetworkHQ == fixture.NetworkHQ || !opposingFixture.persistentID.IsValid ||
                pods.Length != 2 || power == null || !Mathf.Approximately(FortressWingJammer.Capacity(power), FortressWingJammer.NominalCapacityKj) ||
                pods.Any(pod => pod.Pod == null || pod.Pod.aircraft != fixture || !pod.CanEmit) ||
                pods[0].Support == pods[1].Support || pods.Any(pod => !float.IsFinite(pod.PowerUsage) || pod.PowerUsage <= 0f))
            {
                Record("native_wing_ecm", "FAIL: disposable native ECM references, capacitor or two healthy wing supports unavailable");
                complete(false);
                yield break;
            }

            var manager = fixture.countermeasureManager;
            var stations = AccessTools.Field(typeof(CountermeasureManager), "countermeasureStations").GetValue(manager) as IList;
            int index = -1;
            bool baselineFlareStation = false;
            for (int i = 0; i < (stations?.Count ?? 0); i++)
            {
                var station = stations[i];
                var items = AccessTools.Field(station.GetType(), "countermeasures").GetValue(station) as IList;
                if (i == 0) baselineFlareStation = items != null && items.Cast<object>().Any(item => item is FlareEjector);
                if (items?.Count == 2 && pods.All(pod => items.Contains(pod.Pod))) index = i;
            }
            var radar = fixture.radar as Radar;
            var radarSupply = AccessTools.DeclaredField(typeof(Radar), "powerSupply");
            var jammerSupply = AccessTools.DeclaredField(typeof(RadarJammer), "powerSupply");
            int poweredRadars = radar != null && radar.GetAttachedUnit() == fixture &&
                ReferenceEquals(radarSupply?.GetValue(radar), power) ? 1 : 0;
            int poweredPods = pods.Count(pod => ReferenceEquals(jammerSupply?.GetValue(pod.Pod), power));
            if (index < 0 || index >= byte.MaxValue || !baselineFlareStation || poweredPods != 2 || poweredRadars != 1 ||
                power.Users != poweredPods + poweredRadars ||
                pods.Any(pod => !pod.Pod.GetThreatTypes().Contains("ARH") || !pod.Pod.GetThreatTypes().Contains("SARH")))
            {
                Record("native_wing_ecm", $"FAIL: native ECM station or native flare ordering did not register;ecm_station={index};" +
                    $"power_users={power.Users};powered_pods={poweredPods};powered_radars={poweredRadars};first_station_is_flare={baselineFlareStation}");
                complete(false);
                yield break;
            }

            var generators = AccessTools.DeclaredField(typeof(PowerSupply), "engineInterfaces")?.GetValue(power) as IEngine[];
            var generatorFactor = AccessTools.DeclaredField(typeof(PowerSupply), "chargePerRPM")?.GetValue(power);
            var radarDraw = AccessTools.DeclaredField(typeof(Radar), "powerDraw")?.GetValue(radar);
            var turbines = generators?.OfType<Turbofan>().ToArray() ?? Array.Empty<Turbofan>();
            if (generatorFactor is not float chargePerRpm || !float.IsFinite(chargePerRpm) || chargePerRpm <= 0f ||
                radarDraw is not float radarKw || !float.IsFinite(radarKw) || radarKw <= 0f ||
                generators?.Length != 2 || turbines.Length != 2 || turbines.Distinct().Count() != 2 ||
                turbines.Any(engine => !fixture.engineStates.Contains(engine)))
            {
                Record("native_wing_ecm", "FAIL: the disposable capacitor does not have both native engine generators and a measurable radar load");
                complete(false);
                yield break;
            }

            float GeneratorKw() => chargePerRpm * turbines.Sum(engine => engine.GetRPM());
            bool GeneratorReady() => Valid() && fixture.Ignition && radar.activated && radar.enabled &&
                turbines.All(engine => engine != null && engine.GetRPM() >= .99f * engine.GetMinRPM()) &&
                GeneratorKw() >= radarKw + .5f;
            var nativeTick = new WaitForFixedUpdate();
            float initialRpm = turbines.Min(engine => engine.GetRPM());
            float warmupStart = Time.fixedTime, warmupDeadline = Time.realtimeSinceStartup + 20f;
            while (Valid() && !GeneratorReady() && Time.fixedTime - warmupStart < 10f &&
                Time.realtimeSinceStartup < warmupDeadline)
                yield return nativeTick;
            bool generatorReady = GeneratorReady();
            Record("native_ecm_generator_ready", $"{(generatorReady ? "PASS_NATIVE_GENERATORS_AT_IDLE" : "FAIL")};" +
                $"ignition={fixture != null && fixture.Ignition};initial_rpm_min={initialRpm:F1};" +
                $"idle_rpm_min={turbines.Min(engine => engine != null ? engine.GetRPM() : 0f):F1};" +
                $"generation_kw={(generatorReady ? GeneratorKw() : 0f):F2};radar_nominal_kw={radarKw:F2};" +
                $"warmup_sim_seconds={Time.fixedTime - warmupStart:F2}");
            if (!generatorReady)
            {
                Record("native_wing_ecm", "FAIL: the disposable native generators did not reach radar-positive idle power");
                complete(false);
                yield break;
            }

            NativeEcmEnergyReview energy;
            try { energy = new NativeEcmEnergyReview(fixture, power); }
            catch (Exception exception)
            {
                Record("native_wing_ecm", "FAIL: " + exception.Message);
                complete(false);
                yield break;
            }
            using var energyLease = energy;
            var port = pods.Single(pod => pod.Support.name == "wing2_L");
            var starboard = pods.Single(pod => pod.Support.name == "wing2_R");
            byte? beforeStation = manager.activeIndex;
            float configuredCapacity = FortressWingJammer.Capacity(power);
            power.SetFullyCharged();
            float initialCharge = power.GetChargeKJ();
            yield return new WaitForEndOfFrame();
            var fullNeedle = SampleCapacitorNeedle(fixture);
            float pairedCharge = float.NaN, releasedCharge = float.NaN;
            float peakPort = 0f, peakStarboard = 0f, pairedIntensity = 0f;
            float postDamagePort = float.NaN, postDamageStarboard = float.NaN, postDamageTotal = float.NaN;
            float oldWingHp = port.Support.hitPoints, damagedWingHp = oldWingHp;
            bool nativeTrigger = false, powerDrawVerified = false, outageVerified = false, capacitorGaugeVerified = false;
            try
            {
                fixture.Countermeasures(true, (byte)index);
                float started = Time.fixedTime, deadline = Time.realtimeSinceStartup + 3f;
                while (Valid() && Time.fixedTime - started < .6f && Time.realtimeSinceStartup < deadline)
                {
                    yield return nativeTick;
                    if (!Valid()) break;
                    nativeTrigger |= fixture.countermeasureTrigger && manager.activeIndex == index;
                    peakPort = Mathf.Max(peakPort, port.SuppliedJamming);
                    peakStarboard = Mathf.Max(peakStarboard, starboard.SuppliedJamming);
                    pairedIntensity = Mathf.Max(pairedIntensity, fixture.GetECMIntensity());
                }
                if (Valid())
                {
                    yield return new WaitForEndOfFrame();
                    capacitorGaugeVerified = VerifyCapacitorNeedle(fullNeedle, SampleCapacitorNeedle(fixture));
                    pairedCharge = power.GetChargeKJ();
                    powerDrawVerified = nativeTrigger && Mathf.Abs(initialCharge - FortressWingJammer.BaseCapacity(power)) < .05f &&
                        initialCharge-pairedCharge > 5f && peakPort > .5f && peakStarboard > .5f &&
                        Mathf.Abs(pairedIntensity - peakPort - peakStarboard) < .08f;
                    if (powerDrawVerified)
                    {
                        var armor = port.Support.GetArmorProperties();
                        float pierce = armor.pierceArmor + (oldWingHp + 5f) * Mathf.Max(.01f, armor.pierceTolerance);
                        port.Support.TakeDamage(pierce, 0f, 1f, 0f, 0f, opposingFixture.persistentID);
                        damagedWingHp = port.Support.hitPoints;
                        yield return nativeTick;
                        if (Valid())
                        {
                            postDamagePort = port.SuppliedJamming;
                            postDamageStarboard = starboard.SuppliedJamming;
                            postDamageTotal = fixture.GetECMIntensity();
                            outageVerified = damagedWingHp <= 0f && !port.CanEmit && starboard.CanEmit &&
                                Mathf.Abs(postDamagePort) < .01f && postDamageStarboard > .5f &&
                                Mathf.Abs(postDamageTotal - postDamageStarboard) < .08f;
                        }
                    }
                }
            }
            finally
            {
                if (fixture != null && fixture != aircraft && fixture.Player == null && fixture.IsServer && IsPilotReviewScene())
                    fixture.Countermeasures(false, beforeStation);
            }

            if (Valid())
            {
                float endCharge = power.GetChargeKJ();
                float generationAtRelease = GeneratorKw();
                float resetAt = Time.fixedTime, deadline = Time.realtimeSinceStartup + 3f;
                while (Valid() && Time.fixedTime - resetAt < 1f && Time.realtimeSinceStartup < deadline)
                    yield return nativeTick;
                releasedCharge = Valid() ? power.GetChargeKJ() : float.NaN;
                bool recharged = GeneratorReady() && Time.fixedTime - resetAt >= .7f && releasedCharge > endCharge + .5f;
                bool ceased = Valid() && Mathf.Abs(fixture.GetECMIntensity()) < .01f && !fixture.countermeasureTrigger;
                energy.Dispose();
                bool refillIsolated = !energy.ExternalRefillInstalled || energy.DiscardedRefills > 0;
                bool passed = recharged && ceased && powerDrawVerified && outageVerified && capacitorGaugeVerified && refillIsolated && energy.Cleaned;
                Record("native_wing_ecm", $"{(passed ? "PASS_TWO_WING_PODS_NATIVE_CHARGE_AND_DAMAGE" : "FAIL")};" +
                    $"pods=2;native_station={index};first_station_is_flare={baselineFlareStation};power_users={power.Users};" +
                    $"powered_pods={poweredPods};powered_radars={poweredRadars};" +
                    $"capacitance_kj={configuredCapacity:F0};full_charge_kj={initialCharge:F2};charge_during_dual_ecm_kj={pairedCharge:F2};" +
                    $"two_native_power_draw_kw={port.PowerUsage+starboard.PowerUsage:F1};paired_intensity={pairedIntensity:F3};" +
                    $"port_peak={peakPort:F3};starboard_peak={peakStarboard:F3};native_network_trigger={nativeTrigger};" +
                    $"damaged_port_wing_hp={oldWingHp:F2}->{damagedWingHp:F2};port_after_damage={postDamagePort:F3};" +
                    $"starboard_after_damage={postDamageStarboard:F3};combined_after_damage={postDamageTotal:F3};" +
                    $"charge_at_release_kj={endCharge:F2};charge_after_release_kj={releasedCharge:F2};recharged={recharged};" +
                    $"recharge_sim_seconds={Time.fixedTime - resetAt:F2};generation_kw_at_release={generationAtRelease:F2};" +
                    $"generation_kw_after_release={(Valid() ? GeneratorKw() : 0f):F2};radar_nominal_kw={radarKw:F2};" +
                    $"released={ceased};disposable_damage_airframe=True;external_infinite_power_owner={energy.ExternalOwner};" +
                    $"isolated_disposable_supply={energy.ExternalRefillInstalled && refillIsolated};external_refills_discarded={energy.DiscardedRefills};" +
                    $"temporary_scope_unpatched={energy.Cleaned}");
                complete(passed);
                yield break;
            }

            Record("native_wing_ecm", "FAIL: disposable airframe unavailable after the native ECM pulse");
            complete(false);
        }
    }
}
