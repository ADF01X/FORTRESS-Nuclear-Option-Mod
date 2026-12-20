using System;
using System.Collections;
using System.Linq;
using NuclearOption.Networking;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private static readonly string[] ReviewWreckWings =
        {
            "Wreck_Wing_Root_L", "Wreck_Wing_Root_R", "Wreck_Outer_Wing_L", "Wreck_Outer_Wing_R"
        };
        private static readonly string[] ReviewWreckNacelles =
        {
            "Wreck_Nacelle_L_1", "Wreck_Nacelle_L_2", "Wreck_Nacelle_L_3",
            "Wreck_Nacelle_R_1", "Wreck_Nacelle_R_2", "Wreck_Nacelle_R_3"
        };

        private IEnumerator ReviewOutboardTailYaw(Aircraft aircraft, Func<bool> live)
        {
            var pivots = aircraft.GetComponentsInChildren<Transform>(true).ToLookup(t => t.name);
            var left = pivots["Control_Rudder_L"].SingleOrDefault();
            var right = pivots["Control_Rudder_R"].SingleOrDefault();
            var outerLeft = pivots["Control_Tail_Tip_Rudder_L"].SingleOrDefault();
            var outerRight = pivots["Control_Tail_Tip_Rudder_R"].SingleOrDefault();
            var lowerLeft = pivots["Control_Tail_Tip_Rudder_L_Lower"].SingleOrDefault();
            var lowerRight = pivots["Control_Tail_Tip_Rudder_R_Lower"].SingleOrDefault();
            var body = aircraft.CockpitRB();
            var input = aircraft.GetInputs();
            if (left == null || right == null || outerLeft == null || outerRight == null || body == null ||
                (lowerLeft == null) != (lowerRight == null) || input == null ||
                aircraft.GetComponent<FortressOutboardTail>() == null)
            {
                Record("fortress_outboard_yaw", "FAIL;aircraft yaw controls unavailable");
                yield break;
            }

            var pairs = lowerLeft == null
                ? new[] { (Inboard: left, Outboard: outerLeft), (Inboard: right, Outboard: outerRight) }
                : new[] { (Inboard: left, Outboard: outerLeft), (Inboard: right, Outboard: outerRight),
                          (Inboard: left, Outboard: lowerLeft), (Inboard: right, Outboard: lowerRight) };
            var travel = new float[pairs.Length];
            float start = Time.fixedTime, deadline = Time.realtimeSinceStartup + 14f;
            float maxDifference = 0f, peakRate = 0f, finalRate = 0f, elapsed = 0f;
            try
            {
                while (live() && elapsed < 3.5f && Time.realtimeSinceStartup < deadline)
                {
                    input.yaw = elapsed < 1.25f ? .70f : 0f;
                    input.roll = 0f;
                    aircraft.FilterInputs();
                    yield return null;
                    if (!live()) break;
                    elapsed = Time.fixedTime - start;
                    float rate = body.transform.InverseTransformDirection(body.angularVelocity).y * Mathf.Rad2Deg;
                    if (elapsed <= 1.25f) peakRate = Mathf.Max(peakRate, rate);
                    finalRate = Mathf.Abs(rate);
                    for (int i = 0; i < pairs.Length; i++)
                    {
                        var (inboard, outboard) = pairs[i];
                        travel[i] = Mathf.Max(travel[i], Quaternion.Angle(Quaternion.identity, outboard.localRotation));
                        maxDifference = Mathf.Max(maxDifference, Quaternion.Angle(inboard.localRotation, outboard.localRotation));
                    }
                }
            }
            finally { if (live()) input.yaw = 0f; }
            bool pass = live() && elapsed >= 3.5f && travel.All(angle => angle > 3f) && maxDifference < 1f &&
                peakRate > .8f && finalRate < Mathf.Max(3.5f,peakRate*.7f);
            Record("fortress_outboard_yaw", $"{(pass ? "PASS_LINKED_RUDDERS_AND_NATIVE_YAW_RECOVERY" : "FAIL")};" +
                $"outboard_panels={pairs.Length};max_rudder_deg={travel.Max():F2};inner_outer_difference_deg={maxDifference:F3};" +
                $"peak_yaw_deg_s={peakRate:F2};recovered_yaw_deg_s={finalRate:F2};sim_seconds={elapsed:F2}");
        }

        private IEnumerator ReviewRevisionWreck(Aircraft parked)
        {
            yield return ReviewTerrainWreck(parked, ejectFirst: true);
            yield return ReviewTerrainWreck(parked, ejectFirst: false);
        }

        private IEnumerator ReviewTerrainWreck(Aircraft parked, bool ejectFirst)
        {
            string key = ejectFirst ? "fortress_wreckage" : "fortress_occupied_wreckage";
            if (!IsUnownedReviewAircraft(parked) || Spawner.i == null)
            {
                Record(key, "FAIL;isolated review unavailable");
                yield break;
            }

            var definition = AircraftRegistry.Definition;
            var preset = definition.aircraftParameters.StandardLoadouts.Single(item => item.Name == "Fortress flight check");
            var nearby = parked.transform.position + parked.transform.right * 350f;
            if (!TryReviewWreckGround(nearby, out var ground))
            {
                Record(key, "FAIL;dry impact site unavailable");
                yield break;
            }
            var location = (ground.point + Vector3.up * (ejectFirst ? 112f : 74f)).ToGlobalPosition();
            var velocity = parked.transform.forward * 53f - Vector3.up * 12f;
            var disposable = Spawner.i.SpawnAircraft(null, definition.unitPrefab, preset.loadout, .35f, default,
                location, Quaternion.LookRotation(velocity, Vector3.up), velocity, null, parked.NetworkHQ,
                ejectFirst ? "DFB post-ejection ground contact fixture" : "DFB occupied ground contact fixture", .35f, .5f);
            var wreck = disposable?.GetComponent<FortressCrashWreck>();
            var watchedParts = Array.Empty<AeroPart>();
            var sensors = Array.Empty<FortressReviewTerrainContact>();
            float nativeImpact = 0f;
            void ObserveNativeImpact(UnitPart.OnApplyDamage damage) => nativeImpact = Mathf.Max(nativeImpact, damage.impactDamage);
            try
            {
                if (!IsUnownedFortressReviewFixture(disposable) || wreck == null)
                {
                    Record(key, "FAIL;wreck fixture unavailable");
                    yield break;
                }
                yield return null;
                yield return new WaitForFixedUpdate();
                if (ejectFirst)
                {
                    bool ejected = false;
                    yield return VerifyNativeEjection(disposable, result => ejected = result);
                    float disableDeadline = Time.fixedTime + 1f;
                    while (ejected && disposable != null && !disposable.disabled && Time.fixedTime < disableDeadline)
                        yield return new WaitForFixedUpdate();
                    bool intactInAir = ejected && disposable != null && disposable.HasEjected() && disposable.disabled &&
                        disposable.radarAlt > 15f && wreck.PublishedPieces == 0 && wreck.IntactVisible;
                    Record("fortress_ejection_airframe", $"{(intactInAir ? "PASS_INTACT_AFTER_NATIVE_EJECTION" : "FAIL")};" +
                        $"disabled={disposable?.disabled};agl_m={disposable?.radarAlt:F2};pieces={wreck.PublishedPieces}");
                    if (!intactInAir)
                    {
                        Record(key, "FAIL;airframe did not survive native ejection intact");
                        yield break;
                    }
                }
                else if (disposable.disabled || disposable.HasEjected() || disposable.pilots?.Length != 1 ||
                    disposable.pilots[0] == null || disposable.pilots[0].dead || disposable.pilots[0].ejected || !wreck.IntactVisible)
                {
                    Record(key, "FAIL;no intact aircraft with a live native pilot aboard");
                    yield break;
                }

                var cockpit = disposable.CockpitRB();
                if (cockpit == null || !TryReviewWreckGround(cockpit.position, out ground))
                {
                    Record(key, "FAIL;no terrain below the airborne fixture");
                    yield break;
                }
                var plannedContact = ground.point;
                var startClearance = cockpit.position.y - plannedContact.y;
                if (startClearance < 25f || startClearance > 390f)
                {
                    Record(key, $"FAIL;descent start outside validated terrain margin;agl_m={startClearance:F2}");
                    yield break;
                }

                if (disposable.autopilot != null) disposable.autopilot.enabled = false;
                foreach (var pilot in disposable.pilots) if (pilot != null) pilot.SwitchState(null);
                watchedParts = disposable.GetAllParts().OfType<AeroPart>().Where(part => part != null && !part.IsDetached()).Distinct().ToArray();
                foreach (var part in watchedParts) part.onApplyDamage += ObserveNativeImpact;
                var bodies = watchedParts.Select(part => part.rb).Concat(new[] { cockpit, disposable.rb })
                    .Where(body => body != null && !body.isKinematic).Distinct().ToArray();
                var descentVelocity = Vector3.down * (ejectFirst ? 82f : 125f);
                sensors = bodies.Select(body => body.gameObject.AddComponent<FortressReviewTerrainContact>()).ToArray();
                // Start every linked body together. Ground contact, damage and the breakup are all native physics events.
                foreach (var body in bodies)
                {
                    body.velocity = descentVelocity;
                    body.angularVelocity = Vector3.zero;
                }

                float started = Time.fixedTime, deadline = started + 7f;
                float lowest = startClearance;
                while (disposable != null && wreck != null && wreck.PublishedPieces == 0 && Time.fixedTime < deadline)
                {
                    yield return new WaitForFixedUpdate();
                    if (cockpit != null && TryReviewWreckGround(cockpit.position, out var below))
                        lowest = Mathf.Min(lowest, cockpit.position.y - below.point.y);
                }
                var contact = sensors.Where(sensor => sensor != null && sensor.Hit)
                    .OrderBy(sensor => sensor.ContactTime).FirstOrDefault();
                float groundMargin = contact == null ? float.PositiveInfinity : Mathf.Abs(contact.Point.y - plannedContact.y);
                float drift = contact == null ? float.PositiveInfinity :
                    Vector3.ProjectOnPlane(contact.Point - plannedContact, Vector3.up).magnitude;
                bool hitGround = contact != null && groundMargin < 9f && drift < 150f && contact.Speed > 8f && nativeImpact > 0f;
                var pieces = wreck?.Published.Where(piece => piece != null).ToArray() ?? Array.Empty<GameObject>();
                bool IsDynamic(GameObject piece) => piece.TryGetComponent<Rigidbody>(out var body) && body.useGravity &&
                    !body.isKinematic && piece.GetComponent<Collider>() != null && piece.transform.parent == Datum.origin &&
                    piece.GetComponentInChildren<MeshRenderer>() != null && piece.GetComponentsInChildren<Joint>().Length == 0;
                var dynamicPieces = pieces.Where(IsDynamic).ToArray();
                var byName = dynamicPieces.ToLookup(piece => piece.name);
                var expectedNames = ReviewWreckWings.Concat(ReviewWreckNacelles).Concat(FortressCrashWreck.TailSections)
                    .Concat(new[] { "Wreck_Nose", "Wreck_Centre", "Wreck_Aft" }).ToArray();
                bool complete = pieces.Length == FortressCrashWreck.ExpectedPieceCount &&
                    expectedNames.All(name => byName[name].Count() == 1);
                bool replaced = wreck != null && !wreck.IntactVisible;
                bool moving = false;
                if (complete)
                {
                    var centre = byName["Wreck_Centre"].Single().transform;
                    var starts = dynamicPieces.ToDictionary(piece => piece.name, piece => piece.transform.position - centre.position);
                    float samplingDeadline = Time.fixedTime + .24f;
                    while (Time.fixedTime < samplingDeadline) yield return new WaitForFixedUpdate();
                    bool separated(string name)
                    {
                        var piece = byName[name].Single();
                        return piece != null && centre != null &&
                            Vector3.Distance(piece.transform.position - centre.position, starts[name]) > .04f;
                    }
                    moving = ReviewWreckWings.Any(separated) && ReviewWreckNacelles.Any(separated) &&
                        FortressCrashWreck.TailSections.Any(separated);
                }
                bool? ejectedAtEnd = disposable == null ? null : disposable.HasEjected();
                bool pass = hitGround && replaced && complete && moving && ejectedAtEnd == ejectFirst;
                Record(key, $"{(pass ? "PASS_AFTER_NATIVE_IMPACT_17_SECTIONS" : "FAIL")};" +
                    $"pieces={pieces.Length};dynamic={dynamicPieces.Length};tail_rigidbodies={FortressCrashWreck.TailSections.Count(name => byName.Contains(name))};" +
                    $"wing_rigidbodies={ReviewWreckWings.Count(name => byName.Contains(name))};nacelle_rigidbodies={ReviewWreckNacelles.Count(name => byName.Contains(name))};" +
                    $"separate={moving};intact_replaced={replaced};pilot_ejected={ejectedAtEnd};terrain_contact={hitGround};" +
                    $"contact_speed_m_s={contact?.Speed:F2};native_impact_damage={nativeImpact:F2};ground_margin_m={groundMargin:F2};" +
                    $"contact_drift_m={drift:F2};min_body_agl_m={lowest:F2};start_agl_m={startClearance:F2};sim_s={Time.fixedTime - started:F2}");
            }
            finally
            {
                foreach (var part in watchedParts) if (part != null) part.onApplyDamage -= ObserveNativeImpact;
                foreach (var sensor in sensors) if (sensor != null) Destroy(sensor);
                if (wreck != null) foreach (var part in wreck.Published) if (part != null) Destroy(part);
                if (disposable != null && disposable.Player == null && disposable.IsServer && disposable.Identity != null)
                    NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(disposable.Identity);
            }
        }

        private static bool TryReviewWreckGround(Vector3 position, out RaycastHit hit) =>
            Physics.Raycast(position + Vector3.up * 15f, Vector3.down, out hit, 460f,
                PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore) && hit.point.y > Datum.LocalSeaY && hit.normal.y > .75f;

        private IEnumerator ReviewImpactWithHealthyCockpit(Aircraft parked)
        {
            if (!IsUnownedReviewAircraft(parked) || Spawner.i == null)
            {
                Record("fortress_wreck_critical_detachment", "FAIL;isolated fixture unavailable");
                yield break;
            }
            var definition = AircraftRegistry.Definition;
            var preset = definition.aircraftParameters.StandardLoadouts.Single(item => item.Name == "Fortress flight check");
            var position = (parked.transform.position + parked.transform.right * 520f + Vector3.up * 160f).ToGlobalPosition();
            Vector3 velocity = parked.transform.forward * 72f;
            var fixture = Spawner.i.SpawnAircraft(null, definition.unitPrefab, preset.loadout, .35f, default, position,
                parked.transform.rotation, velocity, null, parked.NetworkHQ, "DFB isolated critical attachment fixture", .35f, .5f);
            var wreck = fixture?.GetComponent<FortressCrashWreck>();
            try
            {
                if (!IsUnownedFortressReviewFixture(fixture) || wreck == null)
                {
                    Record("fortress_wreck_critical_detachment", "FAIL;no native aircraft or wreck binding");
                    yield break;
                }
                yield return null;
                yield return new WaitForFixedUpdate();
                var cockpit = fixture.cockpit;
                var wing = fixture.GetAllParts().First(part => part.name == "wing2_L");
                wing.TakeDamage(0f, 0f, 1f, 0f, 42f, PersistentID.None);
                bool attached = cockpit != null && !cockpit.IsDetached() && cockpit.hitPoints > 99f &&
                    !fixture.disabled && wreck.PublishedPieces == 0;
                if (attached)
                    cockpit.Break(velocity, cockpit.transform.position - fixture.transform.position);
                float deadline = Time.realtimeSinceStartup + 5f;
                while (attached && fixture != null && wreck.PublishedPieces == 0 && Time.realtimeSinceStartup < deadline)
                    yield return null;
                bool passed = attached && fixture != null && fixture.disabled && !fixture.HasEjected() && cockpit.IsDetached() &&
                    cockpit.hitPoints > 99f && !wreck.IntactVisible && wreck.PublishedPieces == FortressCrashWreck.ExpectedPieceCount;
                Record("fortress_wreck_critical_detachment", $"{(passed ? "PASS_IMPACT_THEN_HEALTHY_COCKPIT_SEPARATION" : "FAIL")};" +
                    $"cockpit_hp={cockpit?.hitPoints:F1};disabled={fixture?.disabled};pieces={wreck.PublishedPieces};" +
                    $"pilot_ejected={fixture?.HasEjected()}");
            }
            finally
            {
                if (wreck != null) foreach (var piece in wreck.Published) if (piece != null) Destroy(piece);
                if (fixture != null && fixture.Player == null && fixture.IsServer && fixture.Identity != null)
                    NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(fixture.Identity);
            }
        }

        private IEnumerator ReviewRevisionTurretPanel(Aircraft local)
        {
            var orders = local.GetComponent<FortressTurretOrders>();
            var guns = local.weaponStations.Where(station => station.WeaponInfo?.gun == true)
                .SelectMany(station => station.Weapons.OfType<Gun>()).ToArray();
            var upper = guns.FirstOrDefault(gun => gun.info.name == NativeBattery.UpperInfoKey);
            var lower = guns.FirstOrDefault(gun => gun.info.name == NativeBattery.LowerInfoKey);
            if (orders == null || upper == null || lower == null)
            {
                Record("fortress_turret_controls", "FAIL;native gun groups unavailable");
                yield break;
            }
            var camera = SceneSingleton<CameraStateManager>.i;
            if (!orders.TryGetReviewLook(camera, out var look))
            {
                Record("fortress_turret_controls", "FAIL;cockpit display is outside the downward look range");
                yield break;
            }
            var reviewLook = camera.gameObject.AddComponent<RunwayCockpitReviewLook>();
            bool InCabin() => Application.isFocused && local != null && !local.disabled && local.speed < 2f &&
                FortressCockpit.IsCabinView(camera, local);
            reviewLook.Begin(InCabin, look);
            try
            {
                var limit = upper.info.targetRequirements.maxRange;
                orders.SetBank(0, FortressTurretOrders.TargetTypes.Missile, 4500f);
                orders.SetBank(1, FortressTurretOrders.TargetTypes.Aircraft, 7000f);
                bool matches = !orders.Allows(upper, local) && orders.Allows(lower, local) &&
                    Mathf.Approximately(orders.RangeFor(upper), 4500f) && Mathf.Approximately(orders.RangeFor(lower), 7000f) &&
                    Mathf.Approximately(upper.info.targetRequirements.maxRange, limit);
                yield return null;
                yield return new WaitForEndOfFrame();
                bool allRows = Enumerable.Range(0,4).All(i => orders.TryReviewClick(i,i));
                matches &= allRows && orders.IsOpen && CursorManager.Visible &&
                    Mathf.Approximately(orders.RangeFor(upper), 4500f) && Mathf.Approximately(orders.RangeFor(lower), 7000f);
                Record("fortress_turret_controls", $"{(matches ? "PASS_COCKPIT_DISPLAY_CLICK_AND_BANK_FILTER" : "FAIL")};" +
                    $"rows=4;range_buttons={allRows};focused={Application.isFocused};in_cabin={InCabin()};" +
                    $"cursor_key={FortressTurretOrders.ShortcutLabel};" +
                    $"thunder_m={orders.RangeFor(upper):F0};blizzard_m={orders.RangeFor(lower):F0};manual_m={limit:F0}");
                if (Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-turret-ammo-review") >= 0)
                    yield return ReviewRevisionTurretAmmo(local, orders, camera.mainCamera, InCabin);
                if (matches)
                    yield return CaptureRunwayFrame(cockpit: true, cockpitView: InCabin, viewSuffix: "turret_controls");
            }
            finally
            {
                orders.SetBank(0, FortressTurretOrders.TargetTypes.All, 0f);
                orders.SetBank(1, FortressTurretOrders.TargetTypes.All, 0f);
                orders.Close();
                if (reviewLook != null) reviewLook.End();
            }
        }

        private IEnumerator ReviewRevisionTurretAmmo(Aircraft local, FortressTurretOrders orders, Camera camera, Func<bool> inCabin)
        {
            var keys = new[] { NativeBattery.UpperInfoKey, NativeBattery.LowerInfoKey, NativeBattery.NoseInfoKey, NativeBattery.RearInfoKey };
            var banks = keys.Select(key => local.weaponStations.FirstOrDefault(bank => bank.WeaponInfo?.name == key)).ToArray();
            var gun = banks[0]?.Weapons.OfType<Gun>().FirstOrDefault();
            bool SafeFixture() => IsPilotReviewScene() && inCabin() && local.IsServer && local.LocalSim &&
                GameManager.IsLocalAircraft(local) && GameManager.flightControlsEnabled && orders.IsOpen &&
                plan.Runway != null && plan.Runway.AircraftOnRunway(local);
            if (!SafeFixture() || banks.Any(bank => bank == null || bank.Weapons.Count != 4) || gun == null || gun.GetAmmoTotal() < 2)
            {
                Record("fortress_turret_ammo", "FAIL;isolated parked cockpit with four native banks unavailable");
                yield break;
            }

            var baseline = banks.Select(bank => bank.GetAmmoTotal()).ToArray();
            int[] shownBefore = new int[banks.Length], shownDebit = new int[banks.Length], shownRestored = new int[banks.Length];
            bool baselineMatches = orders.TryReviewAmmo(camera, shownBefore) && shownBefore.SequenceEqual(baseline);
            bool debitMatches = false, restoredMatches = false;
            int initialAmmo = gun.GetAmmoTotal();
            if (baselineMatches)
            {
                // Exercise native inventory bookkeeping here without firing. Restore the borrowed round even on interruption.
                bool borrowed = false;
                try
                {
                    gun.Rearm(-1, banks[0]);
                    borrowed = true;
                    banks[0].AccountAmmo();
                    yield return new WaitForSecondsRealtime(.16f);
                    yield return new WaitForEndOfFrame();
                    debitMatches = SafeFixture() && gun != null && gun.GetAmmoTotal() == initialAmmo - 1 &&
                        orders.TryReviewAmmo(camera, shownDebit) && shownDebit[0] == baseline[0] - 1 &&
                        shownDebit.Skip(1).SequenceEqual(baseline.Skip(1));
                }
                finally
                {
                    if (borrowed && gun != null && gun.attachedUnit == local && banks[0].Weapons.Contains(gun) &&
                        gun.GetAmmoTotal() < gun.GetFullAmmo())
                    {
                        gun.Rearm(1, banks[0]);
                        banks[0].AccountAmmo();
                    }
                }
                yield return new WaitForSecondsRealtime(.16f);
                yield return new WaitForEndOfFrame();
                restoredMatches = SafeFixture() && gun != null && gun.GetAmmoTotal() == initialAmmo &&
                    orders.TryReviewAmmo(camera, shownRestored) && shownRestored.SequenceEqual(baseline);
            }

            bool passed = baselineMatches && debitMatches && restoredMatches;
            Record("fortress_turret_ammo", $"{(passed ? "PASS_LIVE_FOUR_BANK_TOTALS_REARM_DEBIT_AND_RESTORE" : "FAIL")};" +
                $"before={string.Join(",", shownBefore)};debit={string.Join(",", shownDebit)};restored={string.Join(",", shownRestored)};" +
                $"initial_match={baselineMatches};native_debit_match={debitMatches};restoration_match={restoredMatches}");
        }
    }

    public sealed class FortressReviewTerrainContact : MonoBehaviour
    {
        internal bool Hit { get; private set; }
        internal float ContactTime { get; private set; }
        internal float Speed { get; private set; }
        internal Vector3 Point { get; private set; }

        private void OnCollisionEnter(Collision collision)
        {
            if (Hit || collision.contactCount == 0 || collision.collider == null ||
                collision.collider.gameObject.layer != PhysicsLayers.Statics || collision.rigidbody != null) return;
            Hit = true;
            ContactTime = Time.fixedTime;
            Speed = collision.relativeVelocity.magnitude;
            Point = collision.GetContact(0).point;
        }
    }
}


