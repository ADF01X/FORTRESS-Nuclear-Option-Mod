using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.SceneLoading;
using NuclearOption.UI;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private const float PilotReviewFuel = .35f;
        private const float TestControlDeadline = 70f;
        private static readonly System.Reflection.FieldInfo GearOwner = AccessTools.Field(typeof(LandingGear), "aircraft");
        private static readonly System.Reflection.FieldInfo NoseGear = AccessTools.Field(typeof(LandingGear), "steering");
        private static readonly System.Reflection.FieldInfo GearCompression = AccessTools.Field(typeof(LandingGear), "compressionDistance");
        private Aircraft takeoffFixture;
        private GlobalPosition takeoffOrigin;
        private Vector3 takeoffDirection, takeoffRight;
        private float runwayGradient;
        private bool takeoffBraking;

        private static bool IsPilotReviewScene()
        {
            var network = NetworkManagerNuclearOption.i;
            return MissionManager.CurrentMission?.Name == MissionName && GameManager.gameState == GameState.SinglePlayer &&
                   network != null && network.Server.Active && !network.Server.Listening;
        }

        private bool IsUnownedReviewAircraft(Aircraft fixture) =>
            fixture == aircraft && IsUnownedFortressReviewFixture(fixture);

        private static bool IsUnownedFortressReviewFixture(Aircraft fixture) =>
            fixture != null && fixture.IsServer && fixture.Player == null &&
            fixture.definition == AircraftRegistry.Definition && IsPilotReviewScene();

        private static bool KnownNativeFuelOverride()
        {
            var useFuel = AccessTools.Method(typeof(FuelTank), nameof(FuelTank.UseFuel), new[] { typeof(float) });
            return useFuel != null && Harmony.GetPatchInfo(useFuel)?.Prefixes.Any(patch => patch.owner == "com.WI.nofuel" &&
                patch.PatchMethod?.DeclaringType?.FullName == "FuelTankPatch" && patch.PatchMethod.Name == "Prefix") == true;
        }

        private bool StepTakeoffControls()
        {
            var fixture = takeoffFixture;
            if (!IsUnownedReviewAircraft(fixture) || fixture.disabled || fixture.rb == null) return false;
            var input = fixture.GetInputs();
            if (input == null) return false;

            var frame = fixture.transform;
            var delta = frame.GlobalPosition() - takeoffOrigin;
            var track = Vector3.Dot(delta, takeoffRight);
            var forward = Vector3.ProjectOnPlane(frame.forward, Vector3.up).normalized;
            var desired = (takeoffDirection - takeoffRight * Mathf.Clamp(track / 72f, -.20f, .20f)).normalized;
            var heading = Vector3.SignedAngle(forward, desired, Vector3.up);
            var velocity = fixture.rb.velocity;
            var groundSpeed = Vector3.ProjectOnPlane(velocity, Vector3.up).magnitude;
            input.customAxis1 = 0f;
            input.throttle = takeoffBraking ? 0f : 1f;
            input.brake = takeoffBraking ? 1f : 0f;
            input.yaw = Mathf.Clamp(heading * .035f, -.30f, .30f);
            input.roll = Mathf.Clamp(frame.right.y * 1.4f, -.22f, .22f);
            float noseUp = Mathf.Asin(Mathf.Clamp(frame.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
            float liftRequest = Mathf.InverseLerp(45f, 73f, groundSpeed);
            input.pitch = takeoffBraking ? 0f : -liftRequest * Mathf.Clamp01((10f - noseUp) / 6f);
            if (lateralReviewActive)
            {
                input.roll = lateralReviewInputs.x;
                input.yaw = lateralReviewInputs.y;
                input.pitch = Mathf.Clamp((noseUp - 7f) * .075f, -.40f, .40f);
            }
            fixture.FilterInputs();
            return true;
        }

        private string BeginTakeoffReview()
        {
            if (!IsUnownedReviewAircraft(aircraft) || aircraft.disabled || !aircraft.LocalSim || aircraft.rb == null ||
                plan.Runway == null || !plan.Runway.AircraftOnRunway(aircraft))
                return "offline unowned runway fixture unavailable";
            if (aircraft.GetControlsFilter() == null)
                return "native control filter unavailable";
            var masses = aircraft.GetAllParts();
            var bodies = masses.Select(part => part.rb).Append(aircraft.rb).Where(body => body != null).Distinct().ToArray();
            float grossMass = aircraft.GetMass();
            float uiMass = masses.Sum(part => part.mass);
            float fuelMass = aircraft.GetFuelQuantity();
            float fuelCapacity = aircraft.GetFuelTanks().Sum(tank => tank.FuelCapacity);
            if (!float.IsFinite(grossMass) || grossMass <= 0f || Mathf.Abs(uiMass - grossMass) > .1f ||
                grossMass > aircraft.definition.aircraftInfo.maxWeight ||
                (heavyReview && (fuelCapacity <= 0 || fuelMass < .97f * fuelCapacity)))
                return "native gross mass, takeoff limit or full-fuel test load did not match";
            aircraft.SetFlightAssistToDefault();

            takeoffOrigin = aircraft.transform.GlobalPosition();
            var runwayDirection = plan.Runway.GetDirection(plan.Reverse).normalized;
            var horizontal = Vector3.ProjectOnPlane(runwayDirection, Vector3.up);
            if (horizontal.sqrMagnitude < .5f) return "invalid runway heading";
            runwayGradient = runwayDirection.y / horizontal.magnitude;
            takeoffDirection = horizontal.normalized;
            takeoffRight = Vector3.Cross(Vector3.up, takeoffDirection);
            takeoffBraking = false;
            takeoffFixture = aircraft;
            Record("takeoff_start", $"mode=sandbox_native_sim;full_fuel_review={heavyReview};fuel={aircraft.NetworkfuelLevel:F2};" +
                $"fuel_kg={fuelMass:F0};fuel_capacity_kg={fuelCapacity:F0};total_aircraft_mass_kg={grossMass:F0};" +
                $"native_selection_gross_kg={uiMass:F0};root_rb_mass_kg={aircraft.rb.mass:F0};" +
                $"distinct_rigid_body_mass_kg={bodies.Sum(body => body.mass):F0};rigid_bodies={bodies.Length};" +
                $"native_payload_total_kg={aircraft.weaponManager.GetCurrentMass():F0};max_takeoff_kg={aircraft.definition.aircraftInfo.maxWeight:F0};" +
                $"runway_m={plan.Runway.Length:F1};heading={takeoffDirection};center_local={aircraft.transform.InverseTransformPoint(aircraft.GetCenterOfMass())}");
            return null;
        }

        private bool TryRemoveTakeoffFixture(Aircraft fixture, out string error)
        {
            error = null;
            if (fixture == null) return true;
            if (!IsUnownedReviewAircraft(fixture))
            {
                error = "offline unowned fixture identity changed";
                return false;
            }

            try
            {
                // Despawn only the test aircraft through the authoritative game object manager.
                NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(fixture.Identity);
                aircraft = null;
                return true;
            }
            catch (Exception exception)
            {
                error = "native fixture removal failed: " + exception.Message;
                return false;
            }
        }

        private bool TrySpawnPilotAircraft(Player pilot, out string error)
        {
            error = null;
            if (!IsPilotReviewScene() || pilot == null || !pilot.IsServer || !pilot.IsLocalPlayer ||
                pilot.Aircraft != null || plan.Airbase == null || plan.Airbase.CurrentHQ == null)
            {
                error = "the local pilot is unavailable, already flying, or assigned to another airfield";
                return false;
            }

            try
            {
                if (pilot.HQ != plan.Airbase.CurrentHQ) pilot.SetFaction(plan.Airbase.CurrentHQ);
                if (pilot.HQ != plan.Airbase.CurrentHQ)
                {
                    error = "the local pilot did not join the selected airfield faction";
                    return false;
                }

                var definition = AircraftRegistry.Definition;
                var preset = definition.aircraftParameters.StandardLoadouts.First(s => s.Name == PayloadRegistry.NuclearBayPreset);
                if (!pilot.OwnsAirframe(definition, true)) pilot.CreditAirframe(definition, 1, false);
                var spawned = plan.Airbase.TrySpawnAircraft(pilot, definition, default, preset.loadout, null, PilotReviewFuel);
                if (!spawned.Allowed || spawned.Hangar != null || spawned.DelayedSpawn)
                {
                    error = "native airbase declined the immediate pilot-owned runway spawn";
                    return false;
                }

                return true;
            }
            catch (Exception exception)
            {
                error = "pilot-owned spawn failed: " + exception.Message;
                return false;
            }
        }

        private IEnumerator VerifyTakeoffAndHandOff(bool framed)
        {
            RecordLoadedSystems();
            if (framed) yield return CaptureRunwayFrame();
            var unowned = aircraft;
            var failure = BeginTakeoffReview();
            bool lifted = false;
            bool rotorsVerified = false;
            bool firingVerified = false;
            bool lowVaporObserved = false, lowVaporClean = true;
            bool flaresVerified = false;
            bool bombVerified = false;
            bool ejectionVerified = !ejectionReview;
            bool opticalVerified = !opticalReview;
            bool maneuversVerified = false;
            bool fuelFlowChecked = false;
            bool fuelFlowVerified = false;
            bool flightGaugesVerified = false;
            GaugeSample runwayGauges = null;
            if (failure == null)
            {
                yield return new WaitForEndOfFrame();
                runwayGauges = CaptureFlightNeedles(unowned);
                StartCoroutine(VerifyRotorMotion(passed => rotorsVerified = passed));
                float started = Time.realtimeSinceStartup;
                float sampleAt = started;
                float airborneSince = -1f;
                float fullPowerSince = -1f, fuelAtFullPower = 0f;
                var fuelEngines = unowned.engineStates.OfType<Turbofan>().ToArray();
                var nose = Resources.FindObjectsOfTypeAll<LandingGear>().FirstOrDefault(gear =>
                    ReferenceEquals(GearOwner.GetValue(gear), unowned) && (bool)NoseGear.GetValue(gear));
                var strip = plan.Runway;
                var condensation = unowned.GetComponent<FortressCondensation>();
                var end = (plan.Reverse ? strip.Start : strip.End).GlobalPosition();
                float available = Vector3.Dot(end - takeoffOrigin, takeoffDirection);
                while (failure == null && (!lifted || !fuelFlowChecked))
                {
                    yield return null;
                    if (!IsUnownedReviewAircraft(unowned) || unowned.disabled || unowned.rb == null ||
                        !float.IsFinite(unowned.rb.velocity.sqrMagnitude))
                    {
                        failure = "native test aircraft stopped simulating";
                        break;
                    }

                    var now = Time.realtimeSinceStartup;
                    var delta = unowned.transform.GlobalPosition() - takeoffOrigin;
                    var along = Vector3.Dot(delta, takeoffDirection);
                    var across = Vector3.Dot(delta, takeoffRight);
                    var rise = delta.y - along * runwayGradient;
                    var velocity = unowned.rb.velocity;
                    var groundSpeed = Vector3.ProjectOnPlane(velocity, Vector3.up).magnitude;
                    var pitchAngle = Mathf.Asin(Mathf.Clamp(unowned.transform.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
                    var inputs = unowned.GetInputs();
                    if (!fuelFlowChecked && fuelEngines.Length == 2)
                    {
                        bool fullPower = inputs.throttle >= .99f && fuelEngines.All(engine => engine.GetRPMRatio() >= .99f);
                        if (!fullPower) fullPowerSince = -1f;
                        else if (fullPowerSince < 0f)
                        {
                            fullPowerSince = Time.fixedTime;
                            fuelAtFullPower = unowned.GetFuelQuantity();
                        }
                        else if (Time.fixedTime - fullPowerSince >= 8f)
                        {
                            float elapsed = Time.fixedTime - fullPowerSince;
                            float debit = fuelAtFullPower - unowned.GetFuelQuantity();
                            float actual = debit / elapsed;
                            float configured = NativeFlightBaseline.FullRpmFuelDraw(fuelEngines);
                            float multiplier = NativeFlightBaseline.AppliedFuelConsumptionMultiplier;
                            // Native engines charge whole fuel ticks roughly once per simulation second.
                            bool debitVerified = float.IsFinite(actual) && configured > 0f &&
                                                 actual >= .82f * configured && actual <= 1.18f * configured;
                            bool overridden = Mathf.Abs(debit) <= .02f && configured > 0f &&
                                              NativeFlightBaseline.HasConfiguredHalfRate(fuelEngines) && KnownNativeFuelOverride();
                            fuelFlowVerified = debitVerified || overridden;
                            fuelFlowChecked = true;
                            string debitStatus = debitVerified ? "PASS_NATIVE_TANK_DEBIT" : overridden
                                ? "OVERRIDDEN_BY_NO_FUEL_CONSUMPTION" : "FAIL_NATIVE_TANK_DEBIT";
                            string proof = overridden ? "PASS_CONFIGURED_HALF_RATE_EXTERNAL_NOFUEL" : debitStatus;
                            Record("native_tank_debit", $"{debitStatus};observed_kg={debit:F3};sim_seconds={elapsed:F2};" +
                                $"external_owner={(overridden ? "com.WI.nofuel" : "none_verified")}");
                            Record("fuel_flow", $"{proof};" +
                                $"sim_seconds={elapsed:F2};engine_rpm_min={fuelEngines.Min(engine => engine.GetRPMRatio()):F3};" +
                                $"fuel_before_kg={fuelAtFullPower:F3};debit_kg={debit:F3};measured_kg_per_sim_second={actual:F3};" +
                                $"configured_kg_per_native_tick={configured:F3};donor_kg_per_native_tick={configured/multiplier:F3};scale={multiplier:F2}");
                        }
                    }
                    float msl = unowned.transform.GlobalPosition().y;
                    if (condensation != null && condensation.FlightConditionsReady && msl < FortressCondensation.StartMsl)
                    {
                        bool clean = condensation.ActiveEmissionGroups == 0 && condensation.VisibleParticles == 0;
                        if (!lowVaporObserved || !clean && lowVaporClean)
                            Record("condensation_altitude", $"{(clean ? "PASS_LOW_ALTITUDE_OFF" : "FAIL")};stage=low;msl_m={msl:F0};" +
                                $"rpm={condensation.LowestRpm:F3};speed_m_s={unowned.speed:F1};active_outlets={condensation.ActiveEmissionGroups};particles={condensation.VisibleParticles}");
                        lowVaporObserved = true;
                        lowVaporClean &= clean;
                    }
                    if (now >= sampleAt)
                    {
                        Record("takeoff_sample", $"t_s={now-started:F1};airspeed_m_s={unowned.speed:F1};groundspeed_m_s={groundSpeed:F1};" +
                            $"along_m={along:F1};across_m={across:F1};rise_m={rise:F2};climb_m_s={velocity.y:F2};" +
                            $"pitch_deg={pitchAngle:F2};pitch_input={inputs.pitch:F2};throttle={inputs.throttle:F2};fuel_kg={unowned.GetFuelQuantity():F2};" +
                            $"attitude={unowned.transform.rotation};gear={unowned.gearState};" +
                            $"nose_compression_m={(nose != null ? (float)GearCompression.GetValue(nose) : -1f):F3};interpolation={unowned.rb.interpolation};" +
                            $"engine_rpm_ratio={string.Join(",", unowned.engineStates.Where(engine => engine != null).Select(engine => $"{engine.GetType().Name}:{engine.GetRPMRatio():F2}"))}");
                        sampleAt = now + 2f;
                    }

                    if (!lifted && rise > 10f && velocity.y > .75f && groundSpeed > 35f)
                    {
                        if (airborneSince < 0f) airborneSince = Time.time;
                        if (Time.time - airborneSince >= .9f)
                        {
                            Record("takeoff", $"PASS_NATIVE_RUNWAY_LIFTOFF;speed_m_s={groundSpeed:F1};along_m={along:F1};rise_m={rise:F2};climb_m_s={velocity.y:F2}");
                            lifted = true;
                        }
                    }
                    else airborneSince = -1f;

                    if (lifted && fuelFlowChecked) break;
                    if (now - started > TestControlDeadline) failure = "runway roll timed out without sustained liftoff";
                    else if (rise < 3f && Mathf.Abs(across) > strip.GetWidth() * .5f - 8f)
                        failure = "test aircraft approached the runway edge";
                    else if (rise < 3f && available - along < Mathf.Max(115f, groundSpeed * 3.5f))
                        failure = "test aircraft reached the runway stopping margin without liftoff";
                }

                if (!lifted && IsUnownedReviewAircraft(unowned) && !unowned.disabled && unowned.rb != null)
                {
                    takeoffBraking = true;
                    float stopAt = Time.realtimeSinceStartup + 3f;
                    while (IsUnownedReviewAircraft(unowned) && !unowned.disabled && unowned.rb != null &&
                           unowned.rb.velocity.sqrMagnitude > 4f && Time.realtimeSinceStartup < stopAt)
                        yield return null;
                }
            }

            bool vaporVerified = altitudeVaporVerified && lowVaporObserved && lowVaporClean;
            Record("condensation", $"{(vaporVerified ? "PASS_ALTITUDE_GATED_DENSE_SIX_OUTLET_CLOUD" : "FAIL")};" +
                $"low_checked={lowVaporObserved};low_white_cloud_off={lowVaporClean};two_native_cloud_altitudes={altitudeVaporVerified}");
            if (lifted)
            {
                yield return new WaitForEndOfFrame();
                flightGaugesVerified = VerifyFlightNeedles(runwayGauges, CaptureFlightNeedles(unowned));
                lateralReviewActive = true;
                try
                {
                    yield return VerifyNativeManeuvers(unowned, passed => maneuversVerified = passed);
                    yield return VerifyNativeFire(passed => firingVerified = passed);
                    yield return VerifyNativeFlares(passed => flaresVerified = passed);
                    yield return VerifyNativeBomb(unowned, passed => bombVerified = passed);
                    if (opticalReview)
                    {
                        yield return VerifyNativeOptical(unowned, passed => opticalVerified = passed);
                        yield return VerifyNativeOpticalPod(unowned, passed => opticalVerified &= passed);
                    }
                    if (ejectionReview) yield return VerifyNativeEjection(unowned, passed => ejectionVerified = passed);
                }
                finally
                {
                    lateralReviewActive = false;
                    lateralReviewInputs = Vector2.zero;
                }
            }
            takeoffFixture = null;
            if (!lifted) Record("takeoff", "FAIL: " + failure);
            if (!fuelFlowChecked)
            {
                Record("native_tank_debit", "FAIL: insufficient stable full-RPM native fuel samples");
                Record("fuel_flow", "FAIL: insufficient stable full-RPM native fuel samples");
            }
            if (regressionOnly)
            {
                bool removed = TryRemoveTakeoffFixture(unowned, out var cleanupError);
                Record("diagnostic_result", $"native_takeoff={lifted};maneuvers={maneuversVerified};fuel_flow={fuelFlowVerified};fire={firingVerified};flares={flaresVerified};bomb={bombVerified};optical={opticalVerified};ejection={ejectionVerified};deployments={deploymentsVerified};fixture_removed={removed};error={cleanupError}");
                yield break;
            }
            // Keep failed automated fixtures out of the local player's aircraft roster.
            // The real pilot and cockpit review start only after the unowned checks pass.
            bool preflightPassed = lifted && deploymentsVerified && maneuversVerified && fuelFlowVerified &&
                rotorsVerified && firingVerified && vaporVerified && flaresVerified && bombVerified &&
                opticalVerified && ejectionVerified && flightGaugesVerified;
            if (!preflightPassed)
            {
                bool removed = TryRemoveTakeoffFixture(unowned, out var cleanupError);
                Record("result", $"FAIL: automated preflight;takeoff={lifted};deployments={deploymentsVerified};maneuvers={maneuversVerified};" +
                    $"fuel={fuelFlowVerified};rotors={rotorsVerified};fire={firingVerified};cloud={vaporVerified};flares={flaresVerified};" +
                    $"bomb={bombVerified};optical={opticalVerified};ejection={ejectionVerified};gauges={flightGaugesVerified};" +
                    $"fixture_removed={removed};cleanup_error={cleanupError};pilot_handoff_started=False");
                yield break;
            }
            var pilotReviewResult = default(PilotReviewResult);
            yield return VerifyNativePilotAndCockpit(unowned, evidence => pilotReviewResult = evidence);
            if (lifted && deploymentsVerified && maneuversVerified && fuelFlowVerified && pilotReviewResult.SelectionVerified &&
                pilotReviewResult.HandedOff && rotorsVerified && firingVerified && vaporVerified && flaresVerified && bombVerified &&
                opticalVerified && ejectionVerified && pilotReviewResult.ThrottleVerified && pilotReviewResult.CockpitStable &&
                flightGaugesVerified)
                Record("result", "PASS_REAL_RUNWAY_SETTLED_AND_LIVERY; native liftoff, lateral stability and counter-rotation verified and local pilot left in cockpit");
            else
                Record("result", $"FAIL: native takeoff={lifted}; initial deployments={deploymentsVerified}; native lateral maneuvers={maneuversVerified}; native fuel flow={fuelFlowVerified}; native selection={pilotReviewResult.SelectionVerified}; native pilot handoff={pilotReviewResult.HandedOff}; native rotors={rotorsVerified}; native fire={firingVerified}; engine vapor={vaporVerified}; native flares={flaresVerified}; native bomb={bombVerified}; native optical={opticalVerified}; native ejection={ejectionVerified}; native throttle={pilotReviewResult.ThrottleVerified}; cockpit stable={pilotReviewResult.CockpitStable}; flight gauges={flightGaugesVerified}; see separate entries");
        }

        private struct PilotReviewResult
        {
            internal bool SelectionVerified, HandedOff, ThrottleVerified, CockpitStable;
        }

        private IEnumerator HandOffPlayerOnly()
        {
            var parked = aircraft;
            if (!IsUnownedReviewAircraft(parked) || parked.disabled)
            {
                Record("diagnostic_result", "NOT_TESTED;pilot_handoff=False;isolated unowned runway aircraft unavailable");
                yield break;
            }
            if (!GameManager.IsHeadless) yield return ReviewNoseDoorPocket(parked);
            bool reviewRevision = Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-finish-revision-review") >= 0;
            bool reviewCrashAndFlares = Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-crash-flare-review") >= 0;
            bool reviewWreckage = Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-wreckage-review") >= 0;
            bool reviewFlares = Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-flare-review") >= 0;
            bool reviewCondensation = Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-condensation-review") >= 0;
            bool reviewTurretAmmo = Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-turret-ammo-review") >= 0;
            if (!GameManager.IsHeadless)
            {
                if (reviewWreckage || reviewCrashAndFlares) yield return ReviewImpactWithHealthyCockpit(parked);
                if (reviewWreckage || reviewCrashAndFlares || reviewRevision) yield return ReviewRevisionWreck(parked);
                if (reviewCrashAndFlares) yield return VerifyNativeFlares(_ => { });
                if (reviewRevision || reviewCrashAndFlares || reviewCondensation)
                    yield return VerifyHighAltitudeCondensation(parked);
                if (reviewFlares && !reviewCrashAndFlares) yield return VerifyNativeFlares(_ => { });
            }
            if (plWingReview) yield return ReviewPlWingMounts(parked);
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-livery-review") >= 0 && !GameManager.IsHeadless)
                ReviewNativeLiveries(parked);
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-navigation-review") >= 0 && !GameManager.IsHeadless)
                yield return ReviewNavigationPhases(parked);
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-directional-ecm-review") >= 0)
                yield return ReviewAutomaticDirectionalEcm(parked);
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-turret-distribution-review") >= 0)
                yield return VerifyTurretDistribution(parked);
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-ciws-durability-review") >= 0)
                yield return ReviewCiwsDurability(parked);
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-bay-release-review") >= 0)
            {
                bool verified = false;
                yield return VerifyNativeBomb(parked, passed => verified = passed);
                Record("bay_release_before_handoff", verified ? "PASS" : "FAIL");
            }
            var evidence = default(PilotReviewResult);
            yield return VerifyNativePilotAndCockpit(parked, result => evidence = result);
            if (evidence.HandedOff)
            {
                RecordLoadedSystems();
                if (aircraft.GetComponent<FortressCockpitDisplays>() is FortressCockpitDisplays display)
                {
                    display.TryGetRadarTerrainEvidence(out var radarEvidence);
                    Record("loaded_radar_display", radarEvidence);
                    display.TryGetRadarZoomEvidence(out var zoomEvidence);
                    Record("loaded_radar_zoom", zoomEvidence);
                    display.TryGetStoreManifestEvidence(out var manifestEvidence);
                    Record("loaded_store_manifest", manifestEvidence);
                }
                if (Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-systems-smoke-only") >= 0)
                {
                    Record("systems_smoke", systemsSmokeVerified ? "PASS_NATIVE_FIELDS_OPTIONS_AND_FIXED_EQUIPMENT" : "FAIL");
                    yield return null;
                    Application.Quit(systemsSmokeVerified ? 0 : 1);
                    yield break;
                }
                if (!GameManager.IsHeadless && Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-cockpit-airframe-review") >= 0)
                    yield return ReviewCockpitAirframe(aircraft);
                if (!GameManager.IsHeadless && Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-cockpit-display-review") >= 0)
                {
                    yield return VerifyCockpitPose(passed => Record("cockpit_display_review", passed ? "PASS" : "FAIL"));
                    yield return CaptureRunwayFrame(cockpit: true);
                }
                if ((reviewRevision || reviewTurretAmmo) && !GameManager.IsHeadless)
                    yield return ReviewRevisionTurretPanel(aircraft);
                if (reviewRevision || Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-takeoff-music-review") >= 0)
                    yield return ReviewTakeoffMusic(aircraft);
                if (!GameManager.IsHeadless) ApplyReviewLivery(aircraft);
                var upper = aircraft.weaponStations.FirstOrDefault(station => station.WeaponInfo?.name == NativeBattery.UpperInfoKey);
                if (upper != null) aircraft.SetActiveStation((byte)upper.Number);
                if (enemyFlightsRequested) yield return SpawnPreviewEnemyFlights(aircraft);
            }
            Record("diagnostic_result", $"NOT_TESTED;pilot_handoff={evidence.HandedOff}");
        }

        private IEnumerator ReviewTakeoffMusic(Aircraft local)
        {
            var parameters = local.GetAircraftParameters();
            float deadline = Time.realtimeSinceStartup + 10f;
            while (parameters.takeoffMusic == null && Time.realtimeSinceStartup < deadline) yield return null;
            var cue = parameters.takeoffMusic;
            var music = MusicManager.i;
            if (cue == null || music == null)
            {
                Record("takeoff_music_return", "FAIL;Fortress cue or native MusicManager unavailable");
                yield break;
            }

            var source = AccessTools.FieldRefAccess<MusicManager, AudioSource>("currentSource");
            var played = AccessTools.FieldRefAccess<MusicManager, System.Collections.Generic.List<AudioClip>>("clipsPlayed");
            var menu = AccessTools.FieldRefAccess<MusicManager, AudioClip>("menuMusic");
            music.StopMusic();
            music.PlayMenuMusic();
            var previous = source(music).clip;
            try
            {
                music.CrossFadeMusic(cue, 2f, 0f, repeat: false, allowReplay: false, replacePlaying: true);
                deadline = Time.realtimeSinceStartup + 10f;
                while (source(music).clip != cue && Time.realtimeSinceStartup < deadline) yield return null;
                if (source(music).clip != cue || !music.IsPlaying() || source(music).loop || cue.length < 316.5f || cue.length >= 317f)
                {
                    Record("takeoff_music_return", $"FAIL;native first-movement cue unavailable;cue_length_s={cue.length:F2};loop={source(music).loop}");
                    yield break;
                }
                // Seek near the end, then let the actual native audio source finish the movement.
                source(music).time = cue.length - .7f;
                bool naturalEnd = false;
                float lastPlayed = 0f;
                deadline = Time.realtimeSinceStartup + 10f;
                while (source(music).clip == cue && Time.realtimeSinceStartup < deadline)
                {
                    if (music.IsPlaying()) lastPlayed = Mathf.Max(lastPlayed, source(music).time);
                    else naturalEnd |= lastPlayed >= cue.length - .25f;
                    yield return null;
                }
                var next = source(music).clip;
                bool passed = naturalEnd && next != null && next != cue && next != menu(music) && music.IsPlaying();
                Record("takeoff_music_return", $"{(passed ? "PASS_FIRST_MOVEMENT_ENDED_AND_MISSION_RESUMED" : "FAIL")};" +
                    $"cue_length_s={cue.length:F2};last_played_s={lastPlayed:F2};natural_end={naturalEnd};" +
                    $"restored={next?.name};previous={previous?.name}");
            }
            finally
            {
                // A parked review must leave the cue available for the player's actual takeoff.
                played(music).Remove(cue);
            }
        }

        private IEnumerator VerifyNativePilotAndCockpit(Aircraft unowned, Action<PilotReviewResult> completed)
        {
            bool handedOff = false;
            bool selectionVerified = false;
            string handoffError;
            if (TryRemoveTakeoffFixture(unowned, out handoffError))
            {
                // OnDestroy releases the previous runway queue entry before the next spawn.
                float readyBy = Time.realtimeSinceStartup + 12f;
                Player pilot = null;
                do
                {
                    yield return null;
                    if (!IsPilotReviewScene()) break;
                    if (GameManager.GetLocalPlayer<Player>(out pilot) && pilot.IsLocalPlayer && pilot.IsServer &&
                        pilot.Aircraft == null && RunwaySpawn.TryPlan(plan.Airbase, true, out var freshPlan))
                    {
                        plan = freshPlan;
                        break;
                    }
                    pilot = null;
                } while (Time.realtimeSinceStartup < readyBy);

                if (pilot == null || !IsPilotReviewScene())
                    handoffError = "offline local pilot or empty runway unavailable";
                else
                {
                    if (!playerHandoffOnly) yield return VerifyNativeSelection(pilot, passed => selectionVerified = passed);
                    if (TrySpawnPilotAircraft(pilot, out handoffError))
                    {
                        float possessedBy = Time.realtimeSinceStartup + 12f;
                        bool mapStatusReported = false;
                        do
                        {
                            yield return null;
                            if (!IsPilotReviewScene()) break;
                            if (GameManager.GetLocalAircraft(out var local) && local == pilot.Aircraft &&
                                local.Player == pilot && local.LocalSim && local.definition == AircraftRegistry.Definition &&
                                local.pilots?.FirstOrDefault()?.currentState is PilotPlayerState &&
                                local.gearState == LandingGear.GearState.LockedExtended &&
                                plan.Runway.AircraftOnRunway(local))
                            {
                                aircraft = local;
                                var camera = SceneSingleton<CameraStateManager>.i;
                                if (camera != null && camera.currentState != null)
                                {
                                    var menu = SceneSingleton<LeaderboardMenu>.i;
                                    if (menu != null && LeaderboardMenu.IsOpen() &&
                                        AccessTools.Field(typeof(LeaderboardMenu), "currentMode").GetValue(menu) is MenuMode mode &&
                                        mode == MenuMode.Join) menu.Close();
                                    // Direct handoff bypasses the selection review's finally
                                    // block, which normally returns the native gameplay canvas.
                                    var gui = SceneSingleton<GameplayUI>.i;
                                    if (gui != null) gui.SetActiveCanvas(GameplayUI.ActiveCanvas.Gameplay);
                                    if (camera.followingUnit != local) camera.SetFollowingUnit(local);
                                    if (camera.currentState != camera.cockpitState) camera.SwitchState(camera.cockpitState);
                                    if (!playerHandoffOnly)
                                    {
                                        var upperBattery = local.weaponStations.First(s => s.WeaponInfo?.name == NativeBattery.UpperInfoKey);
                                        local.SetActiveStation((byte)upperBattery.Number);
                                    }
                                    var map = SceneSingleton<DynamicMap>.i;
                                    // The isolated spawn bypasses the native faction join action,
                                    // which normally initializes the maximized map before docking it.
                                    bool initializeMapDock = map != null && map.hudMapAnchor != null &&
                                        map.transform.parent != map.hudMapAnchor;
                                    if (initializeMapDock) map.Maximize();
                                    if (map != null) map.Minimize();
                                    bool mapDocked = IsDockedCockpitMap(map);
                                    handedOff = camera.currentState == camera.cockpitState &&
                                                camera.followingUnit == local && GameManager.flightControlsEnabled &&
                                                gui != null && gui.gameplayCanvas.enabled && !gui.menuCanvas.enabled && mapDocked;
                                    if (!mapStatusReported || handedOff)
                                    {
                                        bool atAnchor = map != null && map.hudMapAnchor != null && map.transform.parent == map.hudMapAnchor;
                                        Record("cockpit_map_docking", $"at_hud_anchor={atAnchor};minimized={map != null && !DynamicMap.mapMaximized};" +
                                            $"fullscreen_canvas_active={map != null && map.maximizedMapCanvas != null && map.maximizedMapCanvas.gameObject.activeSelf};" +
                                            $"initialized_native_dock={initializeMapDock}");
                                        Record("pilot_handoff_gates", $"cockpit={camera.currentState == camera.cockpitState};" +
                                            $"following={camera.followingUnit == local};controls={GameManager.flightControlsEnabled};" +
                                            $"gameplay_canvas={gui != null && gui.gameplayCanvas.enabled};" +
                                            $"menu_canvas={gui != null && gui.menuCanvas.enabled};map_docked={mapDocked}");
                                        mapStatusReported = true;
                                    }
                                }
                                if (handedOff) break;
                            }
                        } while (Time.realtimeSinceStartup < possessedBy);
                        if (!handedOff) handoffError = "native pilot, gear, flight controls, cockpit or minimized map could not be confirmed";
                    }
                }
            }

            bool cockpitStable = false;
            bool throttleVerified = !throttleReview;
            if (handedOff && !playerHandoffOnly)
            {
                if (throttleReview) yield return VerifyPilotThrottle(passed => throttleVerified = passed);
                yield return VerifyCockpitPose(passed => cockpitStable = passed);
                yield return CaptureRunwayFrame(cockpit: true);
            }
            Record("pilot_handoff", handedOff
                ? $"PASS_NATIVE_LOCAL_PILOT_IN_COCKPIT;fuel={PilotReviewFuel:F2};gear={aircraft.gearState};controls=native"
                : "FAIL: " + handoffError);
            completed(new PilotReviewResult
            {
                SelectionVerified = selectionVerified, HandedOff = handedOff,
                ThrottleVerified = throttleVerified, CockpitStable = cockpitStable
            });
        }
    }
}
