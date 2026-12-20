using System;
using System.Collections;
using System.Linq;
using NuclearOption.Networking;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private static readonly bool clusterReviewOnly = Array.IndexOf(Environment.GetCommandLineArgs(),
            "-fortress-cluster-review-only") >= 0;

        private IEnumerator VerifyClusterFromRunway()
        {
            var parked = aircraft;
            Aircraft test = null;
            bool heavy = false, removed = false;
            clusterEmissionVerified = false;
            try
            {
                var forward = plan.Rotation * Vector3.forward;
                var position = parked.transform.position + plan.Rotation * Vector3.right * 2400f + Vector3.up * 700f;
                test = Spawner.i.SpawnAircraft(null, AircraftRegistry.Definition.unitPrefab, parked.loadout, PilotReviewFuel,
                    default, position.ToGlobalPosition(), plan.Rotation, forward * 100f, null, parked.NetworkHQ,
                    "DFB isolated cluster review aircraft", .35f, .5f);
                if (test != null)
                {
                    aircraft = test;
                    if (test.autopilot != null) test.autopilot.enabled = false;
                    foreach (var pilot in test.pilots) if (pilot != null) pilot.SwitchState(null);
                    yield return new WaitForFixedUpdate();
                    yield return new WaitForFixedUpdate();
                    RecordLoadedSystems();
                    var battery = test.weaponStations.FirstOrDefault(station => station.WeaponInfo?.name == NativeBattery.LowerInfoKey);
                    if (battery != null) yield return VerifyHeavyHangarFire(test, battery, valid => heavy = valid);
                }
            }
            finally
            {
                if (test != null && test != parked && test.IsServer && test.Player == null)
                {
                    NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(test.Identity);
                    removed = test == null || !test.gameObject.activeInHierarchy || !test.IsServer;
                }
                aircraft = parked;
            }
            Record("cluster_review_result", $"{(heavy && clusterEmissionVerified && removed ? "PASS_NATIVE_CLUSTER_AND_AUTOMATIC_SHELTER" : "FAIL")};" +
                $"heavy_hangar={heavy};cluster_children_verified={clusterEmissionVerified};airframe_removed={removed}");
        }
    }
}
