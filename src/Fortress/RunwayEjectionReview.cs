using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using NuclearOption.Networking;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private static readonly bool ejectionReview = Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-ejection-review") >= 0;
        private static readonly System.Reflection.FieldInfo NativeEjectionSeat = AccessTools.Field(typeof(PilotDismounted), "ejectionSeat");
        private static readonly System.Reflection.FieldInfo NativeEjectionFireSound = AccessTools.Field(typeof(EjectionSeat), "fireSound");

        private IEnumerator VerifyNativeEjection(Aircraft fixture, Action<bool> report)
        {
            var cabin = fixture != null ? fixture.GetComponent<FortressCockpit>() : null;
            if (!IsUnownedFortressReviewFixture(fixture) || fixture.disabled || !fixture.LocalSim || fixture.HasEjected() ||
                fixture.speed < 20f || fixture.radarAlt < 12f || cabin == null || fixture.pilots?.Length != 1)
            {
                Record("native_ejection", $"FAIL;isolated airborne single-seat fixture unavailable;" +
                    $"speed_m_s={fixture?.speed:F2};agl_m={fixture?.radarAlt:F2};sim={fixture?.LocalSim};pilots={fixture?.pilots?.Length}");
                report(false);
                yield break;
            }

            var crew = fixture.pilots[0];
            bool ownerRoster = MatchesSingleActivePilot(fixture, out int nativePilotComponents);
            if (crew == null || crew.dead || crew.ejected || crew.GetUnitPart()?.rb == null || !ownerRoster ||
                !cabin.TryGetCenteredCrew(out var lateral, out float nativeOriginError) ||
                !cabin.TryGetEjectionAnchor(0, out var origin) || origin.name != "Cockpit_Eject_Origin_00" ||
                !origin.gameObject.activeInHierarchy || cabin.TryGetEjectionAnchor(1, out _))
            {
                Record("native_ejection", $"FAIL: expected one active centered native pilot and one roof origin;" +
                    $"active_owned_pilots={nativePilotComponents};owner_roster_matches={ownerRoster}");
                report(false);
                yield break;
            }

            var fixtureId = fixture.persistentID;
            PilotDismounted ejected = null;
            float railError = float.PositiveInfinity;
            bool hatchOpen = false, uniquePilot = false, secondObservation = false;
            int fireCount = 0;
            var spawned = Array.Empty<PilotDismounted>();
            float initialSpeed = fixture.speed, initialAltitude = fixture.radarAlt;
            try
            {
                fixture.StartEjectionSequence();
                float deadline = Time.realtimeSinceStartup + 6f;
                float settleUntil = float.PositiveInfinity;
                while (IsUnownedFortressReviewFixture(fixture) && Time.realtimeSinceStartup < deadline)
                {
                    if (cabin.TryGetRailObservation(0, out ejected, out railError, out hatchOpen) && float.IsPositiveInfinity(settleUntil))
                        settleUntil = Time.fixedTime + .65f;
                    secondObservation |= cabin.TryGetRailObservation(1, out _, out _, out _);
                    if (Time.fixedTime >= settleUntil) break;
                    yield return null;
                }
                if (ejected != null && NativeEjectionSeat?.GetValue(ejected) is EjectionSeat nativeSeat && nativeSeat != null &&
                    NativeEjectionFireSound?.GetValue(nativeSeat) is AudioClip fireSound && fireSound != null)
                {
                    // The native FireEffects method adds one temporary copy of this source on every actual Fire call.
                    fireCount = nativeSeat.GetComponents<AudioSource>().Count(source => source.clip == fireSound);
                }
            }
            finally
            {
                if (IsPilotReviewScene())
                {
                    spawned = FindObjectsOfType<PilotDismounted>().Where(pilot => pilot.IsServer && pilot.NetworkparentUnit == fixtureId).ToArray();
                    uniquePilot = spawned.Length == 1 && ReferenceEquals(spawned[0], ejected) && spawned[0].pilotNumber.IsPrimary &&
                        spawned[0].Networkplayer == null && spawned[0].Identity != null;
                    foreach (var pilot in spawned)
                    {
                        if (pilot.Networkplayer != null || pilot.Identity == null) continue;
                        if (NativeEjectionSeat?.GetValue(pilot) is EjectionSeat seat && seat != null && !seat.transform.IsChildOf(pilot.transform))
                            Destroy(seat.gameObject);
                        NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(pilot.Identity);
                    }
                }
            }

            yield return null;
            bool removed = spawned.Length == 1 && (spawned[0] == null || !spawned[0].IsServer || !spawned[0].gameObject.activeInHierarchy);
            bool passed = uniquePilot && fireCount == 1 && float.IsFinite(railError) && railError <= .01f &&
                hatchOpen && !secondObservation && removed;
            Record("native_ejection", $"{(passed ? "PASS_ONE_NATIVE_SEAT_FROM_CENTERED_ROOF" : "FAIL")};unowned=True;" +
                $"speed_m_s={initialSpeed:F2};agl_m={initialAltitude:F2};native_pilot_components={nativePilotComponents};" +
                $"seat_eye_exit_lateral_m={lateral.x:F5},{lateral.y:F5},{lateral.z:F5};native_origin_error_m={nativeOriginError:F5};" +
                $"seat_0_error_m={railError:F5};hatch_open={hatchOpen};native_fire_count={fireCount};" +
                $"spawned_pilots={spawned.Length};second_rail_observed={secondObservation};disposable_pilot_removed={removed}");
            report(passed);
        }
    }
}
