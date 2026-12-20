using System.Linq;
using BepInEx.Configuration;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed class FortressAutomaticJammer : MonoBehaviour
    {
        private static ConfigEntry<bool> automatic;
        [SerializeField] private Aircraft owner;
        private WeaponStation station;
        private Unit target;
        private float scanAfter;

        internal static void BindSettings(ConfigFile config)
        {
            automatic = config.Bind("Fortress Directional ECM", "Automatic", true,
                "Jam a tracked hostile radar automatically while the directional ECM station is not selected.");
        }

        internal void SetOwner(Aircraft aircraft) => owner = aircraft;

        private void Update()
        {
            if (owner == null || owner.disabled || !owner.IsServer || owner.NetworkHQ == null || owner.weaponStations == null ||
                GameManager.gameResolution != GameResolution.Ongoing || automatic?.Value == false)
            {
                ReleaseTarget();
                return;
            }

            bool scanDue = Time.time >= scanAfter;
            if (scanDue)
            {
                scanAfter = Time.time + .35f;
                var loadedStation = owner.weaponStations.FirstOrDefault(weapons =>
                    weapons.WeaponInfo?.name == FortressDirectionalJammers.InfoKey);
                if (loadedStation != station)
                {
                    ReleaseTarget();
                    station = loadedStation;
                }
            }
            if (station == null) return;

            if (owner.weaponManager.currentWeaponStation == station)
            {
                // SetActiveStation owns the manually selected target on the same weapons.
                target = null;
                return;
            }

            if (scanDue) SetTarget(FindTarget());
            if (target == null || target.disabled || !target.HasRadarEmission())
            {
                ReleaseTarget();
                return;
            }

            foreach (var weapon in station.Weapons)
            {
                if (weapon is JammingPod pod && pod.GetComponent<FortressDirectionalJammerSupport>()?.CanOperate == true)
                {
                    if (pod.GetTarget() != target) pod.SetTarget(target);
                    pod.Fire(owner, target, Vector3.zero, station, default);
                }
            }
        }

        private Unit FindTarget()
        {
            var hq = owner.NetworkHQ;
            var origin = owner.transform.position;
            Unit best = null;
            float bestDistance = FortressDirectionalJammers.RangeMetres * FortressDirectionalJammers.RangeMetres;
            foreach (var entry in hq.trackingDatabase)
            {
                var track = entry.Value;
                if (track == null || !track.Observed() || !track.TryGetUnit(out var contact) || contact == null ||
                    contact.disabled || contact.NetworkHQ == null || contact.NetworkHQ == hq ||
                    !contact.HasRadarEmission() || !hq.IsTargetBeingTracked(contact)) continue;
                float distance = (contact.transform.position - origin).sqrMagnitude;
                if (distance >= bestDistance || Physics.Linecast(origin, contact.radar.GetScanPoint().position,
                    PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore)) continue;
                best = contact;
                bestDistance = distance;
            }
            return best;
        }

        private void SetTarget(Unit next)
        {
            if (target == next) return;
            ReleaseTarget();
            target = next;
        }

        private void ReleaseTarget()
        {
            if (ReferenceEquals(target, null)) return;
            if (station != null)
            {
                foreach (var weapon in station.Weapons)
                    if (weapon is JammingPod pod && pod.GetTarget() == target)
                        pod.GetComponent<FortressDirectionalJammerSupport>()?.Stop();
            }
            target = null;
        }

        private void OnDisable() => ReleaseTarget();
    }
}
