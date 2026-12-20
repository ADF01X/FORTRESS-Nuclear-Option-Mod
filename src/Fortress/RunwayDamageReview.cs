using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private static bool IsUnlimitedHealthPatch(string name)
        {
            string compact = new string((name ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            return compact.Contains("infinitehealth") || compact.Contains("infinitehp") || compact.Contains("unlimitedhealth") ||
                compact.Contains("godmode") || compact.Contains("invincib") || compact.Contains("nodamage") ||
                compact.Contains("无限血") || compact.Contains("无限生命") || compact.Contains("无敌");
        }

        private static IEnumerable<string> NativeDamagePatchOwners(MethodBase method)
        {
            var info = method == null ? null : Harmony.GetPatchInfo(method);
            return info == null ? Array.Empty<string>() : info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers)
                .Concat(info.Finalizers).Select(patch => patch.owner).Distinct();
        }

        private bool VerifyNativeAirframeDamage(Aircraft fixture, Aircraft opposingFixture)
        {
            if (!IsPilotReviewScene() || fixture == null || fixture == aircraft || fixture.Player != null || !fixture.IsServer || fixture.disabled)
            {
                Record("native_airframe_damage", "FAIL: isolated disposable third deployment unavailable");
                return false;
            }

            var damageRoutes = new[]
            {
                AccessTools.DeclaredMethod(typeof(UnitPart), nameof(UnitPart.TakeDamage)),
                AccessTools.DeclaredMethod(typeof(UnitPart), nameof(UnitPart.ApplyDamage)),
                AccessTools.DeclaredMethod(typeof(AeroPart), nameof(AeroPart.ApplyDamage)),
                AccessTools.DeclaredMethod(typeof(Unit), nameof(Unit.RpcDamage))
            };
            var owners = damageRoutes.SelectMany(NativeDamagePatchOwners).Distinct().OrderBy(owner => owner).ToArray();
            var infiniteHealth = Chainloader.PluginInfos.Values.Where(info => IsUnlimitedHealthPatch(info.Metadata.GUID) ||
                IsUnlimitedHealthPatch(info.Metadata.Name)).Select(info => info.Metadata.GUID)
                .Concat(owners.Where(IsUnlimitedHealthPatch)).Distinct().ToArray();
            Record("native_damage_environment", $"recognized_unlimited_health={infiniteHealth.Length};" +
                $"matched_plugins={string.Join(",", infiniteHealth)};damage_patch_owners={string.Join(",", owners)}");

            var boscali = FactionRegistry.HqFromName("Boscali");
            var primeva = FactionRegistry.HqFromName("Primeva");
            var opponent = fixture.NetworkHQ == boscali ? primeva : fixture.NetworkHQ == primeva ? boscali : null;
            bool IsOpposing(Unit unit) => unit != null && unit != fixture && unit.IsServer && !unit.disabled &&
                opponent != null && unit.NetworkHQ == opponent && unit.persistentID.IsValid &&
                UnitRegistry.TryGetUnit(unit.persistentID, out var registered) && registered == unit;
            Unit dealer = IsOpposing(opposingFixture) ? opposingFixture : FindObjectsOfType<Unit>().FirstOrDefault(IsOpposing);
            var donor = Encyclopedia.i.aircraft.FirstOrDefault(definition => definition?.jsonKey == "Darkreach")?.unitPrefab;
            if (dealer == null || donor == null)
            {
                Record("native_airframe_damage", $"FAIL: registered opposing dealer or unmodified stock armor is unavailable;dealer={dealer != null};donor={donor != null}");
                return false;
            }

            var donorParts = donor.GetComponentsInChildren<AeroPart>(true).ToLookup(part => part.name);
            var part = fixture.GetAllParts().OfType<AeroPart>().Where(candidate => !candidate.IsDetached() &&
                    candidate.rb != null && !candidate.rb.isKinematic && candidate.WingArea > 5f &&
                    !candidate.name.StartsWith("gearbay_", StringComparison.Ordinal) &&
                    Mathf.Abs(candidate.hitPoints - 100f) <= .01f && donorParts[candidate.name].Count() == 1 &&
                    candidate.GetComponents<Collider>().Any(collider => collider.enabled && collider.attachedRigidbody == candidate.rb &&
                        ReferenceEquals(collider.GetComponent<IDamageable>(), candidate)))
                .OrderByDescending(candidate => candidate.WingArea).FirstOrDefault();
            if (part == null)
            {
                Record("native_airframe_damage", "FAIL: no full-health comparable stock structural part has a native receiver collider");
                return false;
            }

            var stock = donorParts[part.name].Single().GetArmorProperties();
            var reinforced = part.GetArmorProperties();
            float toleranceFactor = FortressPresentation.DamageToleranceFactor;
            float pressureFactor = FortressDurability.ShockwavePressureMultiplier;
            var profile = FortressPresentation.DamageFloors(part);
            float expectedPierceTolerance = Mathf.Max(profile.Pierce, stock.pierceTolerance) * toleranceFactor;
            float expectedBlastTolerance = Mathf.Max(profile.Blast, stock.blastTolerance) * toleranceFactor;
            bool configured = !ReferenceEquals(stock, reinforced) &&
                Mathf.Approximately(reinforced.pierceTolerance, expectedPierceTolerance) &&
                Mathf.Approximately(reinforced.blastTolerance, expectedBlastTolerance) &&
                Mathf.Approximately(reinforced.overpressureLimit, stock.overpressureLimit * FortressDurability.OverpressureToleranceMultiplier);
            var hit = part.GetComponents<Collider>().First(collider => collider.enabled && collider.attachedRigidbody == part.rb &&
                ReferenceEquals(collider.GetComponent<IDamageable>(), part));
            var recipient = AccessTools.Inner(typeof(Shockwave), "InfluencedObject");
            var constructor = recipient == null ? null : AccessTools.Constructor(recipient, new[] { typeof(Collider) });
            var reach = recipient == null ? null : AccessTools.DeclaredMethod(recipient, "HasShockwaveReached");
            var credit = AccessTools.Field(typeof(Unit), "damageCredit");
            if (!configured || constructor == null || reach == null || credit == null)
            {
                Record("native_airframe_damage", "FAIL: reinforced armor values or native pressure receiver are unavailable");
                return false;
            }

            float CreditForDealer() => credit.GetValue(fixture) is Dictionary<PersistentID, float> recorded &&
                recorded.TryGetValue(dealer.persistentID, out float amount) ? amount : 0f;
            const float stockPierceHp = 8f, stockPressureHp = 16f, propagation = 4f, gameBlastPower = .5f;
            var dimensions = hit.bounds.extents;
            float radius = (dimensions.x + dimensions.y + dimensions.z) * .333f;
            float reachSquared = (radius + propagation) * (radius + propagation);
            float exposure = Mathf.Clamp01(Mathf.Clamp(Mathf.Max(gameBlastPower * gameBlastPower, reachSquared) /
                (Mathf.PI * radius * radius), 0f, 10f) / (1f + reinforced.blastArmor * .02f));
            if (!float.IsFinite(exposure) || exposure < .01f)
            {
                Record("native_airframe_damage", "FAIL: comparable native pressure recipient has negligible exposure");
                return false;
            }

            float startHealth = part.hitPoints, startCredit = CreditForDealer();
            float inputPierce = stock.pierceArmor + stockPierceHp * Mathf.Max(.01f, stock.pierceTolerance);
            part.TakeDamage(inputPierce, 0f, 1f, 0f, 0f, dealer.persistentID);
            float afterPierce = part.hitPoints;
            float afterPierceCredit = CreditForDealer();
            float inputPressure = stockPressureHp * Mathf.Max(.01f, stock.blastTolerance) / exposure;
            var pressureReceiver = constructor.Invoke(new object[] { hit });
            bool reached = (bool)reach.Invoke(pressureReceiver, new object[] { hit.bounds.center - Vector3.right * 2f,
                propagation, inputPressure, 1000f, gameBlastPower, dealer.persistentID });
            float afterPressure = part.hitPoints, totalCredit = CreditForDealer() - startCredit;
            float expectedPierce = stockPierceHp * Mathf.Max(.01f, stock.pierceTolerance) / expectedPierceTolerance;
            float expectedPressure = stockPressureHp * Mathf.Max(.01f, stock.blastTolerance) * pressureFactor / expectedBlastTolerance;
            float pierceDamage = startHealth - afterPierce, pressureDamage = afterPierce - afterPressure;
            bool passed = infiniteHealth.Length == 0 && reached && pierceDamage > .05f && pressureDamage > .05f &&
                Mathf.Abs(pierceDamage - expectedPierce) <= .08f && Mathf.Abs(pressureDamage - expectedPressure) <= .08f &&
                Mathf.Abs(afterPierceCredit - startCredit - expectedPierce) <= .01f &&
                Mathf.Abs(totalCredit - expectedPierce - expectedPressure) <= .01f && !part.IsDetached() && !fixture.disabled;
            Record("native_airframe_damage", $"{(passed ? "PASS_NATIVE_HOSTILE_PIERCE_AND_PRESSURE_DAMAGE" : "FAIL")};part={part.name};" +
                $"attacker={dealer.definition?.jsonKey};opposing_faction=True;start_hp={startHealth:F3};after_pierce_hp={afterPierce:F3};" +
                $"after_pressure_hp={afterPressure:F3};stock_expected_pierce_hp={stockPierceHp:F3};stock_expected_pressure_hp={stockPressureHp:F3};" +
                $"actual_pierce_hp={pierceDamage:F3};actual_pressure_hp={pressureDamage:F3};attacker_credit_hp={totalCredit:F3};" +
                $"armor_multiplier={toleranceFactor:F2};pressure_multiplier={pressureFactor:F2};" +
                $"part_attached={!part.IsDetached()};disposable_fixture=True");
            return passed;
        }

        private bool VerifyFortressCiwsDurability(Aircraft fixture, Unit dealer)
        {
            const string key = "fortress_ciws_durability";
            if (!IsPilotReviewScene() || fixture == null || fixture == aircraft || fixture.Player != null ||
                !fixture.IsServer || fixture.disabled || fixture.definition != AircraftRegistry.Definition ||
                dealer == null || dealer == fixture || dealer.disabled || !dealer.IsServer ||
                fixture.NetworkHQ == null || dealer.NetworkHQ == null || dealer.NetworkHQ == fixture.NetworkHQ ||
                !dealer.persistentID.IsValid || !UnitRegistry.TryGetUnit(dealer.persistentID, out var registered) || registered != dealer)
            {
                Record(key, "FAIL: isolated Fortress and registered opposing damage dealer are required");
                return false;
            }

            const int hitCount = 6;
            var stockCiws = Resources.FindObjectsOfTypeAll<WeaponInfo>()
                .FirstOrDefault(info => info.name == "Gun20mm_CIWS" && info.pierceDamage > 0f);
            var parts = fixture.GetAllParts().Where(part => part != null && !part.IsDetached()).ToLookup(part => part.name);
            var engines = fixture.engineStates.OfType<Turbofan>().ToArray();
            var pilot = fixture.pilots?.SingleOrDefault();
            var engineHealth = AccessTools.Field(typeof(Turbofan), "hitPoints");
            var pilotHealth = AccessTools.Field(typeof(Pilot), "hitPoints");
            var partNames = new[] { "nose", "intake_L", "intake_R", "engine_L", "engine_R", "nacelle_L", "nacelle_R" };
            if (stockCiws == null || engines.Length != 2 || pilot == null || pilot.dead || pilot.ejected ||
                engineHealth?.FieldType != typeof(float) || pilotHealth?.FieldType != typeof(float) ||
                partNames.Any(name => parts[name].Count() != 1))
            {
                Record(key, "FAIL: native 20 mm CIWS input or one of its Fortress damage receivers is unavailable");
                return false;
            }

            var readings = new List<string>();
            bool VerifyReceiver(string label, IDamageable receiver, Func<float> health, float blastSpike = 0f)
            {
                // The extra pressure packets reproduce the peak post-exposure inputs in the player log.
                var armor = receiver.GetArmorProperties();
                float start = health();
                if (armor == null || start < 99.95f) return false;
                bool isPilot = receiver is Pilot;
                float pierceTolerance = isPilot ? armor.pierceTolerance + 1f : armor.pierceTolerance;
                float blastTolerance = isPilot ? armor.blastTolerance + 1f : armor.blastTolerance;
                float pierce = Mathf.Max(0f, stockCiws.pierceDamage - armor.pierceArmor) / pierceTolerance;
                float blast = Mathf.Max(0f, stockCiws.blastDamage - (isPilot ? armor.blastArmor : 0f)) / blastTolerance;
                float expected = hitCount * (pierce + blast) + blastSpike / blastTolerance;

                for (int i = 0; i < hitCount; i++)
                    receiver.TakeDamage(stockCiws.pierceDamage, stockCiws.blastDamage, 1f, 0f, 0f, dealer.persistentID);
                if (blastSpike > 0f) receiver.TakeDamage(0f, blastSpike, 1f, 0f, 0f, dealer.persistentID);

                float after = health();
                float actual = start - after;
                readings.Add($"{label}={after:F2}/{actual:F2}/{expected:F2}");
                return actual > .1f && after >= 75f && Mathf.Abs(actual - expected) <= .15f;
            }

            bool passed = true;
            foreach (string name in partNames)
            {
                var part = parts[name].Single();
                float spike = name == "nose" ? 1255.5f : name.StartsWith("intake_", StringComparison.Ordinal) ? 527.5f : 0f;
                passed &= VerifyReceiver(name, part, () => part.hitPoints, spike) && !part.IsDetached();
            }
            foreach (var engine in engines)
                passed &= VerifyReceiver("internal_" + engine.name, engine, () => (float)engineHealth.GetValue(engine));
            passed &= VerifyReceiver("pilot", pilot, () => (float)pilotHealth.GetValue(pilot)) && !pilot.dead && !pilot.ejected;
            passed &= !fixture.disabled;
            Record(key, $"{(passed ? "PASS_FINITE_NATIVE_CIWS_RESILIENCE" : "FAIL")};{stockCiws.name};" +
                $"hits_per_receiver={hitCount};hp_remaining/actual_loss/expected_loss;{string.Join(";", readings)}");
            return passed;
        }
    }
}
