using System;
using System.Collections;
using System.Linq;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private static readonly bool opticalReview = Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-optical-review") >= 0;

        private IEnumerator VerifyNativeOptical(Aircraft fixture, Action<bool> report)
        {
            var optical = fixture != null ? fixture.GetComponentInChildren<FortressOpticalDetector>(true) : null;
            var definition = ReviewAircraftDefinition();
            var own = fixture?.NetworkHQ;
            var hostile = FactionRegistry.HQLookup.Values.FirstOrDefault(hq => hq != null && hq != own && hq.faction != null &&
                !FactionHelper.EmptyOrNoFactionOrNeutral(hq.faction.factionName));
            if (!IsUnownedReviewAircraft(fixture) || fixture.disabled || Spawner.i == null || optical == null ||
                !optical.activated || !optical.IsOperational() || own == null || hostile == null || definition == null)
            {
                Record("native_optical", "FAIL: isolated active Fortress optical detector or unarmed native target fixture unavailable");
                report(false);
                yield break;
            }

            var donorVisual = fixture.GetComponentsInChildren<Radar>(true).FirstOrDefault(radar => radar.GetAttachedUnit() == fixture);
            float legacyRange = donorVisual != null ? Mathf.Min(donorVisual.GetVisualRange(),
                definition.visibleRange * donorVisual.GetVisualMagnification()) : 0f;
            float configuredRange = optical.GetVisualRange();
            float opticalLimit = Mathf.Min(configuredRange, definition.visibleRange * optical.GetVisualMagnification());
            float targetRange = Mathf.Min(110000f, opticalLimit * .72f);
            var from = optical.GetScanPoint().position;
            var forward = Vector3.ProjectOnPlane(fixture.transform.forward, Vector3.up).normalized;
            var altitude = Vector3.up * Mathf.Clamp(targetRange * .07f, 2300f, 6300f);
            Vector3 targetPosition = default, heading = default;
            bool clear = false;
            if (targetRange > Mathf.Max(14000f, legacyRange + 3500f))
                foreach (float angle in new[] { 0f, 30f, -30f, 70f, -70f, 125f, -125f, 180f })
                {
                    heading = Quaternion.AngleAxis(angle, Vector3.up) * forward;
                    targetPosition = from + heading * targetRange + altitude;
                    if (Physics.Linecast(from, targetPosition, PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore)) continue;
                    clear = true;
                    break;
                }
            if (!clear)
            {
                Record("native_optical", $"FAIL: no clear test line beyond donor optical range;stock_m={legacyRange:F0};range_m={configuredRange:F0};" +
                    $"target_visibility_m={definition.visibleRange:F0};candidate_m={targetRange:F0}");
                report(false);
                yield break;
            }

            var prototype = definition.unitPrefab.GetComponent<Aircraft>();
            var empty = FortressLoadouts.Empty(prototype.weaponManager.hardpointSets.Length);
            var identity = "DFB isolated optical contact " + Guid.NewGuid().ToString("N");
            var target = Spawner.i.SpawnAircraft(null, definition.unitPrefab, empty, .35f, default, targetPosition.ToGlobalPosition(),
                Quaternion.LookRotation(heading, Vector3.up), heading * 97f, null, hostile, identity, .15f, .75f);
            if (IsPilotReviewScene() && target != null && target.IsServer && target.Player == null)
            {
                if (target.autopilot != null) target.autopilot.enabled = false;
                foreach (var pilot in target.pilots) if (pilot != null) pilot.SwitchState(null);
            }
            bool seen = false, track = false;
            float seenDistance = float.NaN;
            void OnOpticalContact(Unit observed)
            {
                if (!seen && observed == target && target != null && target.NetworkHQ == hostile && IsUnownedReviewAircraft(fixture))
                {
                    seen = true;
                    seenDistance = Vector3.Distance(optical.GetScanPoint().position, target.transform.position);
                }
            }
            optical.onDetectTarget += OnOpticalContact;
            try
            {
                float until = Time.realtimeSinceStartup + 12f;
                while (IsUnownedReviewAircraft(fixture) && !fixture.disabled && target != null && !target.disabled &&
                       Time.realtimeSinceStartup < until)
                {
                    if (seen && own.GetTrackingData(target.persistentID) != null)
                    {
                        track = true;
                        break;
                    }
                    yield return null;
                }
            }
            finally
            {
                if (optical != null) optical.onDetectTarget -= OnOpticalContact;
                if (IsPilotReviewScene() && target != null && target.IsServer && target.Player == null &&
                    target.NetworkHQ == hostile && target.Identity != null)
                    NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(target.Identity);
            }
            yield return null;
            bool removed = target == null || !target.gameObject.activeInHierarchy || !target.IsServer;
            bool passed = seen && track && removed && seenDistance > legacyRange + 2500f && seenDistance <= configuredRange;
            Record("native_optical", $"{(passed ? "PASS_NATIVE_OPTICAL_TRACK_BEYOND_DONOR" : "FAIL")};unowned=True;target={definition.jsonKey};" +
                $"detector_callback={seen};native_hq_track={track};distance_m={seenDistance:F0};donor_limit_m={legacyRange:F0};" +
                $"configured_m={configuredRange:F0};target_signature_optical_limit_m={opticalLimit:F0};disposable_target_removed={removed}");
            report(passed);
        }

        private IEnumerator VerifyNativeOpticalPod(Aircraft fixture, Action<bool> report)
        {
            const string podKey = "Aryx_ExternalTargetingPod";
            const string detectorType = "AryxWeaponryExpansion.AryxHardpointTargetDetector";
            if (!Encyclopedia.WeaponLookup.TryGetValue(podKey, out var pod))
            {
                Record("native_optical_pod", "SKIP_OPTIONAL_ARYX_PACK_NOT_INSTALLED");
                report(true);
                yield break;
            }

            if (!IsUnownedReviewAircraft(fixture) || fixture.disabled || fixture.loadout?.mounts == null)
            {
                Record("native_optical_pod", "FAIL: isolated native fixture unavailable");
                report(false);
                yield break;
            }
            var original = fixture.loadout;
            var sets = fixture.weaponManager.hardpointSets;
            int index = Enumerable.Range(1, PayloadRegistry.WingMountCount).FirstOrDefault(i =>
                sets[i].weaponOptions.Contains(pod) && sets[i].hardpoints.Count == 1 && original.mounts[i].WeaponMount == null);
            if (index == 0)
            {
                Record("native_optical_pod", "FAIL: no unoccupied authorized ETS-15 wing station");
                report(false);
                yield break;
            }

            var station = sets[index].hardpoints[0];
            int before = fixture.GetLaserDesignator()?.GetMaxTargets() ?? 0, mounted = before;
            bool attached = false;
            try
            {
                var loaded = original.Clone();
                loaded.SetWeapon(index, pod);
                fixture.Networkloadout = loaded;
                yield return null;
                yield return null;
                if (IsUnownedReviewAircraft(fixture))
                {
                    var provider = station.transform.GetComponentsInChildren<TargetDetector>(true)
                        .FirstOrDefault(detector => detector.GetType().FullName == detectorType);
                    attached = station.GetMount().WeaponMount == pod && provider != null && provider.IsOperational() && provider.activated &&
                        provider.GetAttachedUnit() == fixture && provider.GetScanPoint() != null;
                    mounted = fixture.GetLaserDesignator()?.GetMaxTargets() ?? 0;
                }
            }
            finally
            {
                if (IsUnownedReviewAircraft(fixture)) fixture.Networkloadout = original;
            }
            yield return null;
            yield return null;
            bool restored = IsUnownedReviewAircraft(fixture) && station.GetMount().WeaponMount == null &&
                !station.transform.GetComponentsInChildren<TargetDetector>(true).Any(detector => detector.GetType().FullName == detectorType);
            int after = IsUnownedReviewAircraft(fixture) ? fixture.GetLaserDesignator()?.GetMaxTargets() ?? 0 : -1;
            bool passed = attached && mounted > before && restored && after == before;
            Record("native_optical_pod", $"{(passed ? "PASS_ORIGINAL_ETS15_BOUND_AND_REMOVED" : "FAIL")};source={podKey};" +
                $"station={station.HardpointIndex};native_detector_bound={attached};laser_slots={before}->{mounted}->{after};mount_and_detector_removed={restored}");
            report(passed);
        }
    }
}
