using System.Collections;
using System.Linq;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private IEnumerator ReviewCiwsDurability(Aircraft parked)
        {
            if (!IsUnownedReviewAircraft(parked) || parked.disabled || Spawner.i == null || parked.NetworkHQ == null)
            {
                Record("fortress_ciws_durability", "FAIL;offline runway fixture unavailable");
                yield break;
            }

            var own = AircraftRegistry.Definition;
            var preset = own.aircraftParameters.StandardLoadouts.FirstOrDefault(item => item.Name == "Fortress flight check");
            var stock = ReviewAircraftDefinition();
            var hostile = FactionRegistry.HQLookup.Values.FirstOrDefault(hq => hq != null && hq != parked.NetworkHQ &&
                hq.faction != null && !FactionHelper.EmptyOrNoFactionOrNeutral(hq.faction.factionName));
            if (preset?.loadout == null || stock == null || hostile == null)
            {
                Record("fortress_ciws_durability", "FAIL;separate airframe or opposing stock fixture unavailable");
                yield break;
            }

            var forward = Vector3.ProjectOnPlane(parked.transform.forward, Vector3.up).normalized;
            var right = Vector3.Cross(Vector3.up, forward);
            var position = parked.transform.position + Vector3.up * 1800f + forward * 3200f;
            var rotation = Quaternion.LookRotation(forward, Vector3.up);
            int slots = stock.unitPrefab.GetComponent<Aircraft>().weaponManager.hardpointSets.Length;
            var empty = FortressLoadouts.Empty(slots);
            Aircraft fixture = null, dealer = null;

            try
            {
                fixture = Spawner.i.SpawnAircraft(null, own.unitPrefab, preset.loadout, .35f, default,
                    (position + right * 2100f).ToGlobalPosition(), rotation, forward * 110f, null, parked.NetworkHQ,
                    "DFB isolated CIWS damage receiver", .35f, .5f);
                if (TestFixture(fixture, parked, parked.NetworkHQ))
                {
                    foreach (var turret in fixture.GetComponentsInChildren<Turret>()) turret.enabled = false;
                }
                dealer = Spawner.i.SpawnAircraft(null, stock.unitPrefab, empty, .35f, default,
                    (position - right * 2100f).ToGlobalPosition(), rotation, forward * 110f, null, hostile,
                    "DFB isolated CIWS damage attribution", .15f, .75f);
                float deadline = Time.realtimeSinceStartup + 5f;
                while (IsUnownedReviewAircraft(parked) && Time.realtimeSinceStartup < deadline &&
                    (!IsRegistered(fixture) || !IsRegistered(dealer))) yield return null;

                if (TestFixture(fixture, parked, parked.NetworkHQ) && TestFixture(dealer, parked, hostile) &&
                    IsRegistered(fixture) && IsRegistered(dealer))
                    VerifyFortressCiwsDurability(fixture, dealer);
                else
                    Record("fortress_ciws_durability", "FAIL;isolated native fixtures were not registered");
            }
            finally
            {
                RemoveFixture(fixture, parked.NetworkHQ);
                RemoveFixture(dealer, hostile);
            }

            void RemoveFixture(Aircraft candidate, FactionHQ hq)
            {
                if (TestFixture(candidate, parked, hq) && candidate.Identity != null)
                    NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(candidate.Identity);
            }
        }

        private static bool TestFixture(Aircraft candidate, Aircraft parked, FactionHQ hq) =>
            IsPilotReviewScene() && candidate != null && candidate != parked && candidate.Player == null &&
            candidate.IsServer && candidate.NetworkHQ == hq;

        private static bool IsRegistered(Unit unit) => unit != null && !unit.disabled && unit.persistentID.IsValid &&
            UnitRegistry.TryGetUnit(unit.persistentID, out var registered) && registered == unit;
    }
}
