using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private static readonly System.Reflection.MethodInfo NativeDatalinkSearch =
            AccessTools.Method(typeof(Turret), "DatalinkTargetSearch");

        private IEnumerator VerifyTurretDistribution(Aircraft parked)
        {
            if (!IsUnownedReviewAircraft(parked) || parked.disabled || parked.NetworkHQ == null || Spawner.i == null ||
                LockTime == null || ManualMode == null || NativeDatalinkSearch == null || NativeSensorSearch == null)
            {
                Record("turret_distribution", "FAIL;offline fixture or native search unavailable");
                yield break;
            }

            var bank = parked.weaponStations.FirstOrDefault(station => station.WeaponInfo?.name == NativeBattery.UpperInfoKey);
            var definition = ReviewAircraftDefinition();
            var hostile = FactionRegistry.HQLookup.Values.FirstOrDefault(hq => hq != null && hq != parked.NetworkHQ &&
                hq.faction != null && !FactionHelper.EmptyOrNoFactionOrNeutral(hq.faction.factionName));
            var sensors = parked.GetComponentsInChildren<TargetDetector>(true).Where(sensor => sensor.activated &&
                sensor.IsOperational() && sensor.GetAttachedUnit() == parked && sensor.GetScanPoint() != null).ToArray();
            if (bank?.Turrets.Count != 4 || definition == null || hostile == null || sensors.Length == 0)
            {
                Record("turret_distribution", "FAIL;upper bank, unarmed stock aircraft, faction or native sensor unavailable");
                yield break;
            }

            var turrets = bank.Turrets.ToArray();
            var allTurrets = parked.weaponStations.SelectMany(station => station.Turrets).Distinct().ToArray();
            var lockTimes = allTurrets.Select(turret => (float)LockTime.GetValue(turret)).ToArray();
            var modes = turrets.Select(turret => (bool)ManualMode.GetValue(turret)).ToArray();
            var guns = allTurrets.Select(turret => turret.GetWeapon()).OfType<Gun>().ToArray();
            var initialAmmo = guns.Select(gun => gun.GetAmmoTotal()).ToArray();
            var guards = turrets.Select(turret => turret.GetWeapon().GetComponent<FortressGunGuard>()).ToArray();
            var orders = parked.GetComponent<FortressTurretOrders>();
            var contacts = new Aircraft[2];
            GameObject obstruction = null;
            bool tracked = false, split = false, manual = false, blocked = false, shared = false, category = false;
            string failure = null;
            int onFirst = 0, onSecond = 0, single = 0;

            void SearchBank()
            {
                foreach (var turret in turrets) NativeDatalinkSearch.Invoke(turret, null);
            }

            bool Remove(Aircraft contact)
            {
                if (contact == null || !contact.gameObject.activeInHierarchy) return true;
                if (contact.Identity == null || contact.NetworkHQ != hostile || contact.Player != null) return false;
                NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(contact.Identity);
                return true;
            }

            try
            {
                // Let the normal datalink and aim paths run with no firing during this parked review.
                foreach (var turret in allTurrets) LockTime.SetValue(turret, float.MaxValue);
                foreach (var turret in turrets) turret.SetManual(false);
                float geometryDeadline = Time.realtimeSinceStartup + 12f;
                while (!parked.disabled && Time.realtimeSinceStartup < geometryDeadline &&
                    guards.Any(guard => guard == null || !guard.GeometryReady)) yield return null;
                if (parked.disabled || guards.Any(guard => guard == null || !guard.GeometryReady))
                {
                    failure = "airframe clearance geometry unavailable";
                    yield break;
                }

                var forward = Vector3.ProjectOnPlane(parked.transform.forward, Vector3.up).normalized;
                var right = Vector3.Cross(Vector3.up, forward);
                var positions = new Vector3[contacts.Length];
                for (int i = 0; i < positions.Length; ++i)
                {
                    float side = i == 0 ? -1f : 1f;
                    bool placed = false;
                    foreach (var dimensions in new[] { new Vector3(150f, 420f, 705f), new Vector3(230f, 310f, 1000f),
                        new Vector3(315f, 560f, 980f), new Vector3(70f, 220f, 720f) })
                    {
                        var position = parked.transform.position + forward * dimensions.z +
                            Vector3.up * dimensions.y + right * (dimensions.x * side);
                        if (BombTestTerrainClearance(position) < 130f || !guards.All(guard => guard.CanAimWithoutObstruction(position)) ||
                            (i != 0 && Vector3.Distance(positions[0], position) < 160f)) continue;
                        positions[i] = position;
                        placed = true;
                        break;
                    }
                    if (!placed) { failure = "no two mutually reachable review contact placements"; yield break; }
                }

                int slots = definition.unitPrefab.GetComponent<Aircraft>().weaponManager.hardpointSets.Length;
                for (int i = 0; i < contacts.Length; ++i)
                {
                    var empty = FortressLoadouts.Empty(slots);
                    contacts[i] = Spawner.i.SpawnAircraft(null, definition.unitPrefab, empty, .35f, default,
                        positions[i].ToGlobalPosition(), Quaternion.LookRotation(forward), Vector3.zero, null, hostile,
                        $"DFB isolated turret distribution {i + 1}", .15f, .75f);
                    var contact = contacts[i];
                    if (contact == null || contact.NetworkHQ != hostile || contact.Player != null || contact.rb == null)
                    {
                        failure = "stationary unarmed stock aircraft spawn failed";
                        yield break;
                    }
                    if (contact.autopilot != null) contact.autopilot.enabled = false;
                    foreach (var pilot in contact.pilots) if (pilot != null) pilot.SwitchState(null);
                    contact.rb.constraints = RigidbodyConstraints.FreezeAll;
                }

                float deadline = Time.realtimeSinceStartup + 5f, rescanAt = 0f;
                while (!parked.disabled && contacts.All(contact => contact != null && !contact.disabled) &&
                    Time.realtimeSinceStartup < deadline)
                {
                    if (Time.time >= rescanAt)
                    {
                        foreach (var sensor in sensors) NativeSensorSearch.Invoke(sensor, null);
                        rescanAt = Time.time + .25f;
                    }
                    tracked = contacts.All(contact => parked.NetworkHQ.GetTrackingData(contact.persistentID) != null);
                    if (tracked)
                    {
                        SearchBank();
                        onFirst = turrets.Count(turret => turret.GetTarget() == contacts[0]);
                        onSecond = turrets.Count(turret => turret.GetTarget() == contacts[1]);
                        split = onFirst == 2 && onSecond == 2;
                        if (split) break;
                    }
                    yield return new WaitForFixedUpdate();
                }
                if (!split) { failure = "native datalink did not maintain a two-and-two assignment"; yield break; }

                var first = turrets[0];
                var firstGun = (Gun)first.GetWeapon();
                var original = first.GetTarget();
                var explicitTarget = contacts.First(contact => contact != original);
                first.SetManual(true);
                var nativeIndex = (byte)bank.Turrets.IndexOf(first);
                parked.SetStationTurretTarget(bank.Number, nativeIndex, explicitTarget.persistentID);
                SearchBank();
                manual = first.GetTarget() == explicitTarget;
                first.SetManual(false);

                // An external collider in this barrel's native 200 m test must clear its reservation.
                var origin = guards[0].AimOrigin.position;
                obstruction = GameObject.CreatePrimitive(PrimitiveType.Cube);
                obstruction.name = "DFB offline turret obstruction";
                obstruction.transform.position = Vector3.MoveTowards(origin, original.transform.position, 84f);
                obstruction.transform.localScale = Vector3.one * 9f;
                obstruction.GetComponent<MeshRenderer>().enabled = false;
                Physics.SyncTransforms();
                SearchBank();
                blocked = !FortressAutomaticBattery.HasClearAim(first, firstGun, original) &&
                    first.GetTarget() == explicitTarget;
                obstruction.GetComponent<Collider>().enabled = false;
                Physics.SyncTransforms();

                if (!Remove(contacts[1])) { failure = "unable to despawn the second review contact"; yield break; }
                yield return new WaitForFixedUpdate();
                SearchBank();
                single = turrets.Count(turret => turret.GetTarget() == contacts[0]);
                shared = single == turrets.Length;

                if (orders != null)
                {
                    orders.SetBank(0, FortressTurretOrders.TargetTypes.Missile, 0f);
                    SearchBank();
                    category = turrets.All(turret => turret.GetTarget() != contacts[0]);
                }
            }
            finally
            {
                if (obstruction != null) Destroy(obstruction);
                bool clean = true;
                foreach (var contact in contacts) clean &= Remove(contact);
                bool quiet = initialAmmo.SequenceEqual(guns.Select(gun => gun.GetAmmoTotal()));
                if (parked != null && !parked.disabled)
                {
                    for (int i = 0; i < allTurrets.Length; ++i) LockTime.SetValue(allTurrets[i], lockTimes[i]);
                    for (int i = 0; i < turrets.Length; ++i) turrets[i].SetManual(modes[i]);
                    if (orders != null) orders.SetBank(0, FortressTurretOrders.TargetTypes.All, 0f);
                }
                Record("turret_distribution", $"{(split && manual && blocked && shared && category && quiet && clean ? "PASS_NATIVE_BANK_DISTRIBUTION" : "FAIL")};" +
                    $"bank={bank.WeaponInfo.name};tracked={tracked};split={onFirst}/{onSecond};manual={manual};foreign_block={blocked};" +
                    $"shared={single}/{turrets.Length};category_filter={category};no_ammo_used={quiet};contacts_removed={clean};error={failure}");
            }
        }
    }
}
