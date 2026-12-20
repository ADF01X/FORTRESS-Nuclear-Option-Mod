using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using NuclearOption.SceneLoading;
using UnityEngine;

namespace DFB.Fortress
{
    // Explicit command-line check. Use the real airbase path and runway surface.
    // Leave the game visible with the prototype parked at the end of the check.
    public sealed partial class RunwayProbe : MonoBehaviour
    {
        private const string MissionName = "DFB offline runway inspection";
        private const string NorthBoscali = "airbase_boscali_north";
        private const string ScreenshotArgument = "-fortress-runway-screenshot";
        private const string ReportArgument = "-fortress-runway-report";
        private const string ExteriorArgument = "-fortress-runway-exterior-verify";
        private const string ReviewMapArgument = "-fortress-review-map";
        private const int FinishedStage = 5;
        private static readonly bool verifyExterior = Array.IndexOf(Environment.GetCommandLineArgs(), ExteriorArgument) >= 0;
        private static readonly bool pilotReview = Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-pilot-review") >= 0;
        private static readonly bool playerHandoffOnly = Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-player-handoff-only") >= 0;
        private static readonly bool regressionOnly = Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-regression-only") >= 0;
        private static readonly bool heavyReview = Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-heavy-review") >= 0;
        private readonly StringBuilder report = new StringBuilder();
        private string reportPath;
        private int stage;
        private float next, deadline;
        private Aircraft aircraft;
        private RunwaySpawn.Plan plan;
        private float exteriorEntryDistance;
        private bool runwayVerified, inspectionViewSet;
        private GlobalPosition inspectionViewPosition;
        private Quaternion inspectionViewRotation;

        internal static bool IsExteriorVerificationScene
        {
            get
            {
                var network = NetworkManagerNuclearOption.i;
                return verifyExterior && MissionManager.CurrentMission?.Name == MissionName &&
                       GameManager.gameState == GameState.SinglePlayer && network != null &&
                       network.Server.Active && !network.Server.Listening;
            }
        }

        private void Start()
        {
            string[] arguments = Environment.GetCommandLineArgs();
            int pathIndex = Array.IndexOf(arguments, ReportArgument);
            reportPath = pathIndex >= 0 && pathIndex + 1 < arguments.Length
                ? Path.GetFullPath(arguments[pathIndex + 1]) : Path.Combine(Plugin.DirectoryPath, "runway-probe.tsv");
            var time = Time.realtimeSinceStartup;
            next = time + 10;
            deadline = time + 240;
            Record("scope", playerHandoffOnly ? "offline native player handoff only" :
                "offline real airbase spawn, eight loaded central stores, native cannon, flight and cockpit review");
            if (AircraftRegistry.Definition != null) Record("model_asset_sha256", Plugin.AssetDigest());
            Record("plugin_sha256", Plugin.PluginDigest());
        }

        private void Record(string key, object value)
        {
            if (playerHandoffOnly && key == "result") key = "diagnostic_result";
            report.AppendLine(key + "\t" + value);
            File.WriteAllText(reportPath, report.ToString());
            Plugin.Log.LogInfo("Runway probe " + key + ": " + value);
        }

        private void Park()
        {
            if (aircraft == null || aircraft.Player != null) return;
            var input = aircraft.GetInputs();
            if (input == null) return;
            input.brake = 1f;
            input.throttle = input.yaw = input.roll = input.customAxis1 = 0f;
            if (!parkedCanardDemand.HasValue) input.pitch = 0f;
        }

        private void FixedUpdate()
        {
            if (StepTakeoffControls()) return;
            Park();
            if (parkedCanardDemand.HasValue && CanUseParkedFixture())
            {
                aircraft.GetInputs().pitch = parkedCanardDemand.Value;
                aircraft.FilterInputs();
            }
        }

        private void LateUpdate()
        {
            if (takeoffFixture == null) Park();
        }

        private bool FrameAircraft()
        {
            var camera = SceneSingleton<CameraStateManager>.i;
            if (!Application.isFocused || camera == null || camera.currentState == null || aircraft == null) return false;
            var frame = aircraft.transform;
            var center = frame.position;
            var offset = frame.forward * 54f + frame.right * 72f + Vector3.up * 36f;
            camera.FocusPosition(center, Quaternion.LookRotation(-offset, Vector3.up), offset.magnitude);
            camera.SetDesiredFoV(47f, 47f);
            SceneSingleton<DynamicMap>.i?.Minimize();
            inspectionViewPosition = camera.transform.position.ToGlobalPosition();
            inspectionViewRotation = camera.transform.rotation;
            inspectionViewSet = true;
            Record("camera", "external view framed on the parked Fortress");
            return true;
        }

        private bool HasInspectionView(CameraStateManager camera) =>
            inspectionViewSet && Application.isFocused && camera != null && camera.currentState == camera.freeState &&
            camera.followingUnit == null &&
            (camera.transform.position.ToGlobalPosition() - inspectionViewPosition).sqrMagnitude < 1f &&
            Quaternion.Angle(camera.transform.rotation, inspectionViewRotation) < 1f;

        private void StartScene(float now)
        {
            if (playerHandoffOnly && regressionOnly)
                throw new InvalidOperationException("Player handoff-only mode cannot be combined with regression-only mode.");
            if (AircraftRegistry.Definition == null)
                throw new InvalidOperationException("Fortress failed to register; see BepInEx log.");
            if (!CompositeWingRack.CatalogRegistrationFinished) { next = now + .25f; return; }
            if (CompositeWingRack.CatalogRegistrationFailure != null)
                throw new InvalidOperationException("Fortress wing rack catalog: " + CompositeWingRack.CatalogRegistrationFailure);
            var network = NetworkManagerNuclearOption.i;
            if (network == null) { next = now + 1; return; }
            if (network.Server.Active) throw new InvalidOperationException("Probe requires a fresh offline launch.");
            var args = Environment.GetCommandLineArgs();
            int mapIndex = Array.IndexOf(args, ReviewMapArgument);
            string mapKey = mapIndex < 0 ? "Terrain1" : args.ElementAtOrDefault(mapIndex + 1);
            if (mapKey != "Terrain1" && mapKey != "Terrain_naval")
                throw new ArgumentException($"{ReviewMapArgument} requires the native key Terrain1 or Terrain_naval.");
            Record("review_map", mapKey);
            var map = MapKey.GameWorldPrefab(mapKey);
            MissionManager.NewMission(new NewMissionConfig(MissionName, map, PlayerMode.SingleAndMultiplayer, null));
            // A pilot leaving or crashing a separately spawned aircraft should
            // not finish this otherwise empty inspection mission.
            MissionManager.CurrentMission.missionSettings.allowRespawn = true;
            network.StartHost(new HostOptions(SocketType.Offline, GameState.SinglePlayer, map) { MaxConnections = 1 });
            Record("offline_scene", $"{mapKey} loading; respawn enabled in this review mission");
            stage = 1;
            next = now + 1;
        }

        private void AssignUnownedTestAirfield(Airbase airbase, string faction)
        {
            if (airbase == null || airbase.disabled || MissionManager.CurrentMission?.Name != MissionName) return;
            var saved = airbase.SavedAirbase;
            var hq = FactionRegistry.HqFromName(faction);
            Record("test_airfield_original", $"{airbase.name};owner={airbase.CurrentHQ?.name ?? "none"};mission_faction={saved?.faction ?? "none"}");
            if (airbase.CurrentHQ != null || hq == null || saved == null) return;
            var assigned = SavedAirbase.CreateOverride(saved);
            assigned.faction = faction;
            assigned.SavedInMission = true;
            airbase.LinkSavedAirbase(assigned, customAirbase: false);
            if (airbase.CurrentHQ != hq)
                throw new InvalidOperationException($"Native airfield link did not apply {faction} ownership in the isolated test mission.");
            Record("test_airfield_setup", $"{airbase.name};owner={faction};native runway in offline mission");
        }

        private Airbase ConfigureTestAirfields(Airbase[] bases)
        {
            var suitable = bases.Where(b => b.IsServer && b.BuiltIn && !b.AttachedAirbase && !b.disabled && b.center != null)
                .Select(b => (Airbase: b, LongestRunway: (b.runways ?? Array.Empty<Airbase.Runway>())
                    .Where(runway => runway != null && runway.Takeoff && runway.Start != null && runway.End != null &&
                        runway.GetWidth() >= 28f && runway.Length >= 1000f)
                    .Select(runway => runway.Length).DefaultIfEmpty(0f).Max()))
                .Where(entry => entry.LongestRunway >= 1000f).ToArray();
            var ownHq = FactionRegistry.HqFromName("Boscali");
            Airbase runwayBase = null;
            RunwaySpawn.Plan homePlan = default;
            foreach (var entry in suitable.OrderBy(entry => entry.Airbase.name == NorthBoscali ? 0 : 1)
                .ThenByDescending(entry => entry.LongestRunway).ThenBy(entry => entry.Airbase.name, StringComparer.Ordinal))
            {
                var candidate = entry.Airbase;
                if (candidate.CurrentHQ != null && candidate.CurrentHQ != ownHq) continue;
                AssignUnownedTestAirfield(candidate, "Boscali");
                if (!RunwaySpawn.TryPlan(candidate, true, out homePlan)) continue;
                runwayBase = candidate;
                break;
            }
            if (runwayBase == null) return null;
            // The disposable user inspection mission should expose both custom bay stores.
            // Normal missions retain their native escalation, player rank and warhead-supply rules.
            if (MissionManager.CurrentMission?.Name == MissionName && playerHandoffOnly)
            {
                var reviewMission = NetworkSceneSingleton<MissionManager>.i;
                reviewMission.NetworkcurrentEscalation = Mathf.Max(reviewMission.currentEscalation,
                    Mathf.Max(reviewMission.tacticalThreshold, reviewMission.strategicThreshold));
                reviewMission.NetworktacticalMinRank = 0f;
                reviewMission.NetworkstrategicMinRank = 0f;
                foreach (var storageBase in bases.Where(b => b != null && b.IsServer && !b.disabled &&
                    b.CurrentHQ == ownHq && b.HasStorage() && !b.AttachedAirbase))
                    if (storageBase.GetWarheads() < 64) storageBase.AddWarheads(64 - storageBase.GetWarheads());
                Record("preview_bay_permissions", "native strategic escalation and rank enabled;own_land_storage_warheads_at_least=64;normal_missions_unchanged=True");
            }
            // This blank mission otherwise starts with only one controlled
            // airbase. Keep the opposing HQ at a separate native land base.
            var hostileHq = FactionRegistry.HqFromName("Primeva");
            foreach (var candidate in suitable.Select(entry => entry.Airbase)
                .Where(b => b != runwayBase && (b.CurrentHQ == null || b.CurrentHQ == hostileHq))
                .OrderByDescending(b => (b.center.position - runwayBase.center.position).sqrMagnitude))
            {
                AssignUnownedTestAirfield(candidate, "Primeva");
                if (RunwaySpawn.TryPlan(candidate, true, out var alternative) &&
                    Vector3.Angle(homePlan.Rotation * Vector3.forward, alternative.Rotation * Vector3.forward) >= 12f)
                    break;
            }
            return runwayBase;
        }

        private void InspectRunways(Airbase airbase)
        {
            foreach (var runway in airbase.runways ?? Array.Empty<Airbase.Runway>())
            {
                if (runway?.Start == null || runway.End == null) continue;
                var rayPoint = runway.Start.position + runway.GetDirection(false).normalized * 35f;
                var hasSurface = Physics.Raycast(rayPoint + Vector3.up * 100, Vector3.down, out var hit, 250,
                    (int)PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore);
                Record("runway_candidate", $"base={airbase.name};name={runway.GetName(false)};takeoff={runway.Takeoff};length_m={runway.Length:F1};width_m={runway.GetWidth():F1};grade={runway.GetDirection(false).normalized.y:F4};occupied={runway.occupied};surface={(hasSurface ? hit.collider.name : "none")}");
            }
        }

        private static int SupplyCount(FactionHQ hq, AircraftDefinition definition) =>
            hq.AircraftSupply.TryGetValue(definition, out var supply) ? supply.Count : 0;

        private void SpawnOnRunway(float now)
        {
            if (!MissionManager.IsRunning || NetworkSceneSingleton<Spawner>.i == null ||
                NetworkSceneSingleton<LevelInfo>.i?.LoadedMapSettings == null) { next = now + 1; return; }
            if (NetworkManagerNuclearOption.i.Server.Listening)
                throw new InvalidOperationException("Probe must remain offline.");
            var definition = AircraftRegistry.Definition;
            Airbase selected = null;
            var bases = FindObjectsOfType<Airbase>();
            var preferredBase = ConfigureTestAirfields(bases);
            var testHq = FactionRegistry.HqFromName("Boscali");
            foreach (var airbase in bases.Where(b => b.IsServer).OrderBy(b => b.name, StringComparer.Ordinal))
            {
                bool listed = airbase.CanSpawnAircraft(definition);
                bool possible = RunwaySpawn.TryPlan(airbase, true, out var candidate);
                Record("airbase", $"{airbase.name};owner={airbase.CurrentHQ?.name ?? "none"};disabled={airbase.disabled};allowed={listed};free_plan={possible};geometric_plan={RunwaySpawn.TryPlan(airbase, false, out _)}");
                InspectRunways(airbase);
                bool preferred = possible && (selected == null || airbase == preferredBase ||
                    (selected != preferredBase && candidate.Runway.Length > plan.Runway.Length));
                if (listed && possible && preferred && airbase.CurrentHQ == testHq)
                {
                    selected = airbase;
                    plan = candidate;
                }
            }
            if (selected == null) throw new InvalidOperationException("No empty compatible runway in the test scene.");
            var start = plan.Position.ToLocalPosition();
            if (!Physics.Raycast(start + Vector3.up * 50f, Vector3.down, out var pavement, 100f,
                (int)PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore))
                throw new InvalidOperationException("The selected spawn point has no static runway surface.");
            Record("runway", $"airbase={selected.name};strip={plan.Runway.GetName(plan.Reverse)};length_m={plan.Runway.Length:F2};width_m={plan.Runway.GetWidth():F2};surface={pavement.collider.name};centre_height_m={start.y-pavement.point.y:F3}");
            var preset = definition.aircraftParameters.StandardLoadouts.FirstOrDefault(s => s.Name == PayloadRegistry.NuclearBayPreset);
            var configuredSets = definition.unitPrefab.GetComponent<Aircraft>().weaponManager.hardpointSets;
            var bayGroup = configuredSets.FirstOrDefault();
            var layout = bayGroup?.hardpoints.Select(point => point.HardpointIndex).ToArray() ?? Array.Empty<int>();
            var options = preset.loadout?.mounts;
            var central = options == null || options.Count == 0 ? null : options[0].WeaponMount;
            bool wingsEmpty = options != null && options.Skip(1).Take(PayloadRegistry.WingMountCount).Count(mount => mount.MountType == MountType.Empty) == PayloadRegistry.WingMountCount;
            bool bayValid = options?.Count == PayloadRegistry.LoadoutSetCount && configuredSets.Length == PayloadRegistry.LoadoutSetCount &&
                bayGroup?.name == PayloadRegistry.CentralBayName &&
                layout.SequenceEqual(Enumerable.Range(0, PayloadRegistry.BayMountCount).Select(PayloadRegistry.BayStation)) &&
                PayloadRegistry.IsOneTonNuclearMount(central) && wingsEmpty;
            Record("central_bay_preset", $"{(bayValid ? "PASS_1_GROUP_8_PHYSICAL_STORES" : "FAIL")};groups={configuredSets.Length};" +
                $"choices={options?.Count ?? 0};keys={string.Join(",", options?.Select(mount => mount.WeaponMount?.jsonKey ?? "empty") ?? Array.Empty<string>())};" +
                $"bay_ids={string.Join(",", layout)};each_kg={central?.mass:F0};total_kg={(central?.mass ?? 0f) * layout.Length:F0};empty_wings={wingsEmpty}");
            if (!bayValid)
                throw new InvalidOperationException("The eight-store central nuclear preset is missing.");
            var supplyBefore = SupplyCount(selected.CurrentHQ, definition);
            if (supplyBefore < 1)
            {
                selected.CurrentHQ.AddSupplyUnit(definition, 1);
                supplyBefore = SupplyCount(selected.CurrentHQ, definition);
            }
            if (supplyBefore < 1) throw new InvalidOperationException("Could not stage one test airframe in the isolated HQ supply.");
            var existing = FindObjectsOfType<Aircraft>().Select(a => a.GetInstanceID()).ToHashSet();
            float fuel = heavyReview ? 1f : pilotReview ? PilotReviewFuel : preset.FuelRatio;
            var result = selected.TrySpawnAircraft(null, definition, default, preset.loadout, null, fuel);
            if (!result.Allowed || result.Hangar != null || result.DelayedSpawn)
                throw new InvalidOperationException("Airbase did not grant immediate runway spawn.");
            var supplyAfter = SupplyCount(selected.CurrentHQ, definition);
            Record("supply", $"before={supplyBefore};after={supplyAfter}");
            if (supplyAfter != supplyBefore - 1) throw new InvalidOperationException("Direct runway path did not consume the test airframe.");
            aircraft = FindObjectsOfType<Aircraft>().SingleOrDefault(a => a.definition == definition && !existing.Contains(a.GetInstanceID()));
            if (aircraft == null) throw new InvalidOperationException("No active aircraft resulted from the airbase call.");
            if (playerHandoffOnly)
            {
                stage = FinishedStage;
                StartCoroutine(HandOffPlayerOnly());
                return;
            }
            var nuclearStores = aircraft.GetComponentsInChildren<MountedMissile>(true)
                .Where(store => store.info != null && store.info.name == PayloadRegistry.NuclearBombKey + "_Info" && store.GetAmmoLoaded() == 1).ToArray();
            if (nuclearStores.Length != PayloadRegistry.BayMountCount)
                throw new InvalidOperationException("The eight central game nuclear stores did not mount correctly.");
            var projectile = nuclearStores[0].info.weaponPrefab;
            var bomb = projectile != null ? projectile.GetComponent<Missile>() : null;
            var bombDefinition = bomb != null ? ((Unit)bomb).definition as MissileDefinition : null;
            if (bombDefinition == null)
                throw new InvalidOperationException("The central game stores have no native projectile definition.");
            float yieldKilotons = (float)AccessTools.Field(typeof(Missile), "blastYield").GetValue(bomb) / 1_000_000f;
            if (nuclearStores.Any(store => !store.info.nuclear || store.info.weaponPrefab != projectile) ||
                Mathf.Abs(yieldKilotons - PayloadRegistry.NuclearBombYieldKilotons) > .01f)
                throw new InvalidOperationException("The central game nuclear stores did not mount correctly.");
            bool ExpectedMass(float value) => Mathf.Abs(value - PayloadRegistry.NuclearBombMassKg) <= .01f;
            var bombBody = projectile.GetComponent<Rigidbody>();
            if (nuclearStores.Any(store => !ExpectedMass(store.info.massPerRound)) || !ExpectedMass(bomb.GetMass()) ||
                !ExpectedMass(((UnitDefinition)bombDefinition).mass) || !ExpectedMass(bombDefinition.GetMass()) ||
                (bombBody != null && !ExpectedMass(bombBody.mass)))
                throw new InvalidOperationException("The prototype review's mounted and released bomb masses differ.");
            var bay = aircraft.weaponManager.hardpointSets[0];
            if (bay.hardpoints.Count != PayloadRegistry.BayMountCount || !PayloadRegistry.IsOneTonNuclearMount(bay.mount.WeaponMount) ||
                bay.hardpoints.Any(point => point.GetMount().WeaponMount != bay.mount.WeaponMount))
                throw new InvalidOperationException("Native bay mount registrations do not agree with the projectile mass.");
            float bayMass = bay.hardpoints.Sum(point => point.GetMount().WeaponMount.mass);
            float payloadMass = aircraft.weaponManager.GetCurrentMass();
            if (!float.IsFinite(payloadMass) || payloadMass < bayMass - .1f)
                throw new InvalidOperationException("Native aggregate payload is lower than the eight mounted bombs.");
            Record("mounted_nuclear", $"PASS_EIGHT_CENTRAL_STORES;count={nuclearStores.Length};yield_kt_each={yieldKilotons:F0};" +
                $"mass_kg_each={bomb.GetMass():F0};bay_total_kg={bayMass:F0};native_payload_total_kg={payloadMass:F0};" +
                $"other_native_load_kg={payloadMass-bayMass:F0};central_bay_groups=1;label={bay.mount.WeaponMount.mountName}");
            int nacelleHulls = Resources.FindObjectsOfTypeAll<UnitPart>().Where(part => part.parentUnit == aircraft)
                .SelectMany(part => part.GetComponents<MeshCollider>()).Count(collider =>
                collider.enabled && collider.convex && collider.sharedMesh != null && collider.sharedMesh.name.EndsWith("_Nacelle_Hull", StringComparison.Ordinal));
            if (nacelleHulls != 6) throw new InvalidOperationException("Expected six model-aligned engine collision hulls.");
            Record("engine_hulls", "PASS_SIX_MODEL_NACELLES;count=" + nacelleHulls);
            if (aircraft.autopilot != null) aircraft.autopilot.enabled = false;
            foreach (var pilot in aircraft.pilots) if (pilot != null) pilot.SwitchState(null);
            Park();

            var startError = (aircraft.transform.GlobalPosition() - plan.Position).magnitude;
            var recordedVelocity = aircraft.NetworkstartingVelocity.magnitude;
            var headingError = Quaternion.Angle(aircraft.transform.rotation, plan.Rotation);
            Record("spawn", $"call=Airbase.TrySpawnAircraft;hangar={aircraft.NetworkspawningHangar != null};fuel={fuel:F2};position_error_m={startError:F4};heading_error_deg={headingError:F3};initial_speed_m_s={recordedVelocity:F3};gear={aircraft.gearState}");
            if (startError > .05f || headingError > .25f || recordedVelocity > .05f ||
                aircraft.NetworkspawningHangar != null || !plan.Runway.AircraftOnRunway(aircraft))
                throw new InvalidOperationException("Spawn did not match the selected runway position, heading or zero speed.");
            FrameAircraft();
            stage = 2;
            next = now + 9;
        }

        private static T Read<T>(LandingGear gear, string field) => (T)AccessTools.Field(typeof(LandingGear), field).GetValue(gear);

        private void VerifySettled()
        {
            if (aircraft == null || aircraft.disabled || aircraft.rb == null)
                throw new InvalidOperationException("Aircraft absent or disabled after settling.");
            var gears = Resources.FindObjectsOfTypeAll<LandingGear>()
                .Where(g => ReferenceEquals(Read<Aircraft>(g, "aircraft"), aircraft)).ToArray();
            int contacts = 0, wheelCount = 0;
            float minClearance = float.PositiveInfinity, maxClearance = float.NegativeInfinity;
            foreach (var gear in gears)
            {
                float compression = Read<float>(gear, "compressionDistance");
                float force = Read<float>(gear, "compressionForce");
                if (gear.enabled && compression > .01f && force > 100f) contacts++;
                var wheels = Read<Transform[]>(gear, "wheels");
                float radius = Read<float>(gear, "wheelRadius");
                Record("gear", $"{gear.name};compression_m={compression:F3};force_N={force:F1};wheel_count={wheels.Length}");
                foreach (var wheel in wheels)
                {
                    if (!Physics.Raycast(wheel.position + Vector3.up * 2f, Vector3.down, out var surface, 10f,
                        (int)PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore))
                        throw new InvalidOperationException("No runway surface below " + wheel.name);
                    var clearance = wheel.position.y - radius - surface.point.y;
                    minClearance = Mathf.Min(minClearance, clearance);
                    maxClearance = Mathf.Max(maxClearance, clearance);
                    wheelCount++;
                    Record("wheel", $"{wheel.name};ground={surface.collider.name};tyre_clearance_m={clearance:F3}");
                }
            }
            var paints = aircraft.GetComponentsInChildren<MeshRenderer>(false).Where(r => r.enabled)
                .SelectMany(r => r.sharedMaterials).Where(m => m != null && m.name.StartsWith("DFB_Livery_", StringComparison.Ordinal))
                .Select(m => m.name).Distinct().OrderBy(n => n).ToArray();
            Record("livery_materials", string.Join(", ", paints));
            var livery = aircraft.GetComponent<FortressLiveries>();
            int palette = aircraft.NetworkLiveryKey.Index;
            bool paintMatches = livery != null && livery.VerifyPaint(palette, out int recolored) && recolored > 0;
            Record("parked_livery", $"palette={palette};materials_match={paintMatches}");
            var settledSpeed = aircraft.rb.velocity.magnitude;
            var up = aircraft.transform.up.y;
            var onRunway = plan.Runway.AircraftOnRunway(aircraft);
            Record("settled", $"on_runway={onRunway};speed_m_s={settledSpeed:F3};upright={up:F4};gear={aircraft.gearState};contacts={contacts};wheels={wheelCount};min_clearance_m={minClearance:F3};max_clearance_m={maxClearance:F3}");
            if (!onRunway || !float.IsFinite(settledSpeed) || settledSpeed > 1.5f || up < .98f ||
                aircraft.gearState != LandingGear.GearState.LockedExtended || gears.Length != 3 || contacts != 3 ||
                wheelCount != 18 || minClearance < -.25f || maxClearance > .6f || !paintMatches)
                throw new InvalidOperationException("Parked runway, gear, tyre clearance or live paint checks did not pass.");
            runwayVerified = true;
            Record("runway_result", "PASS_REAL_RUNWAY_SETTLED_AND_LIVERY");
            var camera = SceneSingleton<CameraStateManager>.i;
            bool framed = HasInspectionView(camera);
            if (verifyExterior)
            {
                if (!framed || !IsExteriorVerificationScene)
                    throw new InvalidOperationException("The isolated parked scene is unavailable for exterior verification.");
                camera.SetDesiredFoV(50f, 50f);
                BeginExteriorPose(camera, chase: false);
            }
            else Complete(framed);
        }

        private void BeginExteriorPose(CameraStateManager camera, bool chase)
        {
            stage = chase ? 4 : 3;
            exteriorEntryDistance = FortressExteriorCamera.ObserveRunwayEntry(camera, aircraft, chase);
            if (!float.IsFinite(exteriorEntryDistance) || exteriorEntryDistance < 50f)
                throw new InvalidOperationException("The native exterior entry distance is invalid.");
            next = Time.realtimeSinceStartup + Mathf.Clamp(2f * PlayerSettings.viewSmoothing, 1.25f, 5f);
        }

        private void VerifyExteriorPose(bool chase)
        {
            var camera = SceneSingleton<CameraStateManager>.i;
            var mode = chase ? CameraMode.chase : CameraMode.orbit;
            var expectedState = chase ? (CameraBaseState)camera?.chaseState : camera?.orbitState;
            if (!Application.isFocused || !IsExteriorVerificationScene || camera == null || camera.mainCamera == null ||
                camera.followingUnit != aircraft || camera.currentState != expectedState ||
                CameraStateManager.cameraMode != mode || aircraft == null || aircraft.disabled)
                throw new InvalidOperationException("The native exterior camera left the planned fixture view.");
            var center = aircraft.transform.position;
            var offset = camera.mainCamera.transform.position - center;
            var actual = offset.magnitude;
            var position = camera.mainCamera.WorldToViewportPoint(center);
            var terrainIntercept = Physics.Linecast(center, center + offset.normalized * exteriorEntryDistance,
                out _, (int)PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore);
            var distanceMatches = Mathf.Abs(actual - exteriorEntryDistance) <= 3f;
            Record(chase ? "exterior_chase" : "exterior_orbit",
                $"native_mode={mode};entry_distance_m={exteriorEntryDistance:F2};measured_distance_m={actual:F2};" +
                $"fov_deg={camera.mainCamera.fieldOfView:F1};aspect={camera.mainCamera.aspect:F3};" +
                $"center_viewport={position.x:F3},{position.y:F3};terrain_intercept={terrainIntercept};native_pose_matches={distanceMatches}");
            if (!float.IsFinite(actual) || actual <= 1f || position.z <= 0f ||
                Mathf.Abs(position.x - .5f) > .15f || Mathf.Abs(position.y - .5f) > .15f ||
                (!distanceMatches && !terrainIntercept))
                throw new InvalidOperationException("The exterior camera did not settle on its initialized native view.");

            if (!chase) BeginExteriorPose(camera, chase: true);
            else
            {
                bool framed = FrameAircraft();
                if (!framed || camera.currentState != camera.freeState || camera.followingUnit != null)
                    throw new InvalidOperationException("Could not restore the free runway inspection camera.");
                Record("exterior_camera_probe", "PASS_NATIVE_ORBIT_AND_CHASE; inspection camera restored");
                Complete(framed);
            }
        }

        private void Complete(bool framed)
        {
            stage = FinishedStage;
            bool hasVisualFixture = verifyExterior && AircraftRegistry.Model.Nodes.Any(n => n.Kind == 18 || n.Kind == 19);
            if (hasVisualFixture && CanUseParkedFixture())
                StartCoroutine(VerifyRackAndLights(framed));
            else
            {
                if (hasVisualFixture)
                    Record("exterior_visual_fixture", "skipped: isolated parked aircraft unavailable");
                RecordPass(framed);
            }
        }

        private bool CanUseParkedFixture() => IsExteriorVerificationScene && aircraft != null &&
            aircraft.IsServer && aircraft.Player == null && !aircraft.disabled && plan.Runway != null &&
            plan.Runway.AircraftOnRunway(aircraft);

        private void RecordPass(bool framed)
        {
            if (plWingReview)
            {
                StartCoroutine(ReviewPlWingMounts(aircraft));
                return;
            }
            if (pilotReview)
            {
                if (IsPilotReviewScene()) StartCoroutine(VerifyDeploymentsThenContinue(framed));
                else Record("result", "FAIL: isolated pilot review scene is unavailable");
                return;
            }
            Record("result", "PASS_REAL_RUNWAY_SETTLED_AND_LIVERY; game left open for inspection");
            if (framed) StartCoroutine(CaptureRunwayFrame());
        }

        private bool TryLoadout(Loadout loadout)
        {
            if (!CanUseParkedFixture()) return false;
            try
            {
                aircraft.Networkloadout = loadout;
                return true;
            }
            catch (Exception error)
            {
                Record("exterior_rack_probe", "FAIL: could not apply the isolated visual fixture: " + error.Message);
                return false;
            }
        }

        private static bool RackVisible(Transform rack) => rack != null && rack.gameObject.activeInHierarchy &&
            rack.GetComponentsInChildren<Renderer>(false).Any(r => r.enabled);

        private bool TestStationHasStore(int index)
        {
            var hardpoints = aircraft.weaponManager.hardpointSets[index].hardpoints;
            var spawnedPrefab = AccessTools.Field(typeof(Hardpoint), "spawnedPrefab");
            return spawnedPrefab != null && hardpoints != null && hardpoints.Any(point =>
                spawnedPrefab.GetValue(point) is GameObject mount && mount != null && mount.activeInHierarchy &&
                mount.GetComponentsInChildren<MountedMissile>(false).Any(m => m.GetAmmoLoaded() > 0));
        }

        private IEnumerator VerifyRackAndLights(bool framed)
        {
            var model = AircraftRegistry.Model;
            var transforms = aircraft.GetComponentsInChildren<Transform>(true).ToLookup(t => t.name);
            var racks = model.Nodes.Where(n => n.Kind == 18).OrderBy(n => n.Parameter)
                .Select(n => transforms[n.Name].FirstOrDefault()).ToArray();
            var lighting = model.Nodes.Where(n => n.Kind == 19).ToArray();
            var lights = lighting.Select(n => transforms[n.Name].FirstOrDefault()?.GetComponent<Renderer>()).ToArray();
            var empty = aircraft.loadout;
            int testIndex = PayloadRegistry.WingSetIndex(PayloadRegistry.FirstWingStation);
            var store = aircraft.weaponManager.hardpointSets[testIndex].weaponOptions
                .FirstOrDefault(m => m?.prefab != null && m.prefab.GetComponentInChildren<MountedMissile>(true) != null);
            if (racks.Length != 8 || racks.Any(t => t == null || t.gameObject.activeInHierarchy) ||
                lights.Length < 16 || lights.Any(lens => lens == null) || empty?.mounts == null || store == null)
            {
                Record("result", "FAIL: initial empty rack state or navigation lenses are incomplete.");
                yield break;
            }

            var testLoadout = new Loadout();
            testLoadout.mounts.AddRange(empty.mounts);
            testLoadout.SetWeapon(testIndex, store);
            bool fitted = false;
            try
            {
                if (TryLoadout(testLoadout))
                {
                    var mountDeadline = Time.realtimeSinceStartup + 1.5f;
                    do
                    {
                        yield return new WaitForEndOfFrame();
                        if (!CanUseParkedFixture()) break;
                        fitted = TestStationHasStore(testIndex) && RackVisible(racks[0]) &&
                            racks.Skip(1).All(t => t != null && !t.gameObject.activeInHierarchy);
                    } while (!fitted && Time.realtimeSinceStartup < mountDeadline);
                }
            }
            finally { TryLoadout(empty); }
            bool emptyAgain = false;
            var restoreDeadline = Time.realtimeSinceStartup + 1.5f;
            do
            {
                yield return new WaitForEndOfFrame();
                if (!CanUseParkedFixture()) break;
                emptyAgain = !TestStationHasStore(testIndex) && racks.All(t => t != null && !t.gameObject.activeInHierarchy);
            } while (!emptyAgain && Time.realtimeSinceStartup < restoreDeadline);
            Record("exterior_racks", $"empty_initial=8;single_rack_fitted={fitted};all_empty_again={emptyAgain}");

            bool navigationVerified = false;
            yield return VerifyNavigationLights(lighting, lights, result => navigationVerified = result);
            if (!fitted || !emptyAgain || !navigationVerified)
            {
                Record("result", "FAIL: rack visibility or navigation flash verification failed.");
                yield break;
            }
            bool aftPass = true;
            if (model.Nodes.Any(node => node.Kind == NativeBattery.RearYawKind))
                yield return VerifyAftTurretStations(result => aftPass = result);
            if (!aftPass)
            {
                Record("result", "FAIL: the shared aft station did not retain independent native turret movement.");
                yield break;
            }
            bool foreplanesVerified = false;
            yield return VerifyNativeForeplaneMotion(result => foreplanesVerified = result);
            if (!foreplanesVerified)
            {
                Record("result", "FAIL: the cloned front all-moving surfaces did not follow the native pitch input.");
                yield break;
            }
            RecordPass(framed);
        }

        private IEnumerator VerifyAftTurretStations(Action<bool> completed)
        {
            var stations = aircraft.weaponStations.Where(station => station.WeaponInfo != null &&
                station.WeaponInfo.name == NativeBattery.RearInfoKey).ToArray();
            if (stations.Length != 1 || stations[0].Turrets.Count != 4 || stations[0].Weapons.Count != 4)
            {
                Record("aft_turrets", $"stations={stations.Length};shared_bank_valid=False");
                completed(false);
                yield break;
            }

            var turret = stations[0].Turrets.ToArray();
            var yaw = turret.Select(part => part.transform).ToArray();
            var pitch = yaw.Select(part => part.Find(part.name.Replace("_Yaw", "_Pitch"))).ToArray();
            if (pitch.Any(part => part == null))
            {
                Record("aft_turrets", "missing a pitch transform");
                completed(false);
                yield break;
            }

            int passed = 0;
            for (int i = 0; i < turret.Length && CanUseParkedFixture(); i++)
            {
                var oldYaw = yaw.Select(part => part.localRotation).ToArray();
                var oldPitch = pitch.Select(part => part.localRotation).ToArray();
                var basis = yaw[i].parent;
                var native = turret[i];
                try
                {
                    var command = Quaternion.Euler(-9f, i % 2 == 0 ? 13f : -13f, 0f) * Vector3.forward;
                    native.SetVector(basis.TransformDirection(command));
                    native.SetManual(true);
                    float deadline = Time.realtimeSinceStartup + 1.5f;
                    while (CanUseParkedFixture() && Time.realtimeSinceStartup < deadline &&
                        (Quaternion.Angle(oldYaw[i], yaw[i].localRotation) < 7f ||
                         Quaternion.Angle(oldPitch[i], pitch[i].localRotation) < 4f))
                        yield return null;
                    float y = Quaternion.Angle(oldYaw[i], yaw[i].localRotation);
                    float p = Quaternion.Angle(oldPitch[i], pitch[i].localRotation);
                    bool othersStationary = Enumerable.Range(0, turret.Length).Where(j => j != i).All(j =>
                        Quaternion.Angle(oldYaw[j], yaw[j].localRotation) < .5f &&
                        Quaternion.Angle(oldPitch[j], pitch[j].localRotation) < .5f);
                    Record("aft_turret_motion", $"turret={native.name};station={stations[0].WeaponInfo.weaponName};yaw_deg={y:F1};pitch_deg={p:F1};others_stationary={othersStationary}");
                    if (y >= 7f && p >= 4f && othersStationary) passed++;
                    native.SetVector(basis.forward);
                    deadline = Time.realtimeSinceStartup + 1.5f;
                    while (CanUseParkedFixture() && Time.realtimeSinceStartup < deadline &&
                        (Quaternion.Angle(Quaternion.identity, yaw[i].localRotation) > .5f ||
                         Quaternion.Angle(Quaternion.identity, pitch[i].localRotation) > .5f))
                        yield return null;
                }
                finally { if (native != null) native.SetManual(false); }
            }
            Record("aft_turrets", $"stations={stations.Length};independent_native_motion_passed={passed}");
            completed(passed == turret.Length);
        }

        private IEnumerator CaptureRunwayFrame(bool cockpit = false, Aircraft cloudFixture = null,
            Func<bool> cockpitView = null, string viewSuffix = "instruments")
        {
            var arguments = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(arguments, ScreenshotArgument);
            if (index < 0 || index + 1 >= arguments.Length) yield break;
            string captureKey = cockpitView != null ? $"cockpit_{viewSuffix}_screenshot" : "screenshot";

            yield return null;
            yield return new WaitForEndOfFrame();
            try
            {
                var camera = SceneSingleton<CameraStateManager>.i;
                bool cloud = !ReferenceEquals(cloudFixture, null);
                var pictured = cloud ? cloudFixture : aircraft;
                bool reviewView = cloud
                    ? Application.isFocused && IsPilotReviewScene() && pictured != null && pictured.IsServer && pictured.Player == null &&
                      pictured.definition == AircraftRegistry.Definition && camera != null && camera.currentState == camera.freeState && camera.followingUnit == null
                    : cockpit
                    ? Application.isFocused && camera != null && camera.currentState == camera.cockpitState &&
                      camera.followingUnit == aircraft && aircraft != null && aircraft.Player != null &&
                      IsPilotReviewScene() && GameManager.flightControlsEnabled
                    : HasInspectionView(camera);
                if (Application.isBatchMode || pictured == null || pictured.disabled ||
                    !reviewView || camera.mainCamera == null || (cockpitView != null && !cockpitView()))
                {
                    Record(captureKey, "skipped: foreground game camera view unavailable");
                    yield break;
                }
                var viewport = camera.mainCamera.WorldToViewportPoint(pictured.transform.position);
                if (!camera.mainCamera.isActiveAndEnabled || (!cockpit && (viewport.z <= 0 || viewport.x < .2f || viewport.x > .8f ||
                    viewport.y < .2f || viewport.y > .8f)))
                {
                    Record(captureKey, "skipped: parked aircraft not framed by active game camera");
                    yield break;
                }
                var path = Path.GetFullPath(arguments[index + 1]);
                if (cockpit) path = Path.Combine(Path.GetDirectoryName(path), Path.GetFileNameWithoutExtension(path) +
                    (cockpitView != null ? $"_cockpit_{viewSuffix}.png" : "_cockpit.png"));
                if (cloud) path = Path.Combine(Path.GetDirectoryName(path), Path.GetFileNameWithoutExtension(path) + "_high_altitude.png");
                if (!string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase) ||
                    !Directory.Exists(Path.GetDirectoryName(path)))
                {
                    Record(captureKey, "skipped: request must point to an existing report directory and .png filename");
                    yield break;
                }
                var frame = ScreenCapture.CaptureScreenshotAsTexture();
                if (frame == null) throw new InvalidOperationException("The game did not return a rendered frame.");
                try
                {
                    var png = frame.EncodeToPNG();
                    if (png == null || png.Length < 1024) throw new InvalidOperationException("The rendered frame did not encode to a usable PNG.");
                    File.WriteAllBytes(path, png);
                    Record(captureKey, $"{path};resolution={frame.width}x{frame.height}");
                }
                finally { Destroy(frame); }
            }
            catch (Exception exception)
            {
                Record(captureKey, "not saved: " + exception.Message);
            }
        }

        private void Update()
        {
            var now = Time.realtimeSinceStartup;
            if (stage >= FinishedStage || now < next) return;
            try
            {
                if (now > deadline) throw new TimeoutException("Runway test did not complete before its offline deadline.");
                if (stage == 0) StartScene(now);
                else if (stage == 1) SpawnOnRunway(now);
                else if (stage == 2) VerifySettled();
                else VerifyExteriorPose(chase: stage == 4);
            }
            catch (Exception exception)
            {
                if (verifyExterior && runwayVerified && stage < FinishedStage)
                {
                    var camera = SceneSingleton<CameraStateManager>.i;
                    Record("exterior_camera_state", $"stage={stage};focused={Application.isFocused};time_scale={Time.timeScale:F2};" +
                        $"mode={CameraStateManager.cameraMode};state={camera?.currentState?.GetType().Name ?? "none"};" +
                        $"following_fixture={camera != null && aircraft != null && camera.followingUnit == aircraft};offline_fixture={IsExteriorVerificationScene}");
                    Record("exterior_camera_probe", "FAIL: " + exception.Message);
                    // Preserve the user's current view. The parked fixture can
                    // verify racks and lenses without an owned camera.
                    Complete(HasInspectionView(camera));
                    return;
                }
                Record("result", "FAIL: " + exception);
                stage = FinishedStage;
            }
        }
    }
}
