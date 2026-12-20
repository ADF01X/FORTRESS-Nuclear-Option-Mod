using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Rewired;
using Rewired.Data;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private static readonly bool throttleReview = Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-throttle-review") >= 0;
        private static readonly System.Reflection.FieldInfo SimulatedThrottle = AccessTools.Field(typeof(PilotPlayerState), "simulatedThrottle");

        private bool CanReviewThrottle(Aircraft fixture) => IsPilotReviewScene() && fixture != null && fixture == aircraft &&
            !fixture.disabled && fixture.Player != null && fixture.LocalSim && GameManager.IsLocalAircraft(fixture) &&
            GameManager.flightControlsEnabled && Application.isFocused && plan.Runway != null && plan.Runway.AircraftOnRunway(fixture) &&
            fixture.speed < 2f;

        private struct PropellerReview
        {
            internal int Stages, AuthoredBladeStages, SolidStages, LowDiskStages, HighDiskStages, HubStages, UnexpectedMeshes;
            internal float MinimumRpm;
        }

        private static PropellerReview ReadPropellerSpeed(Aircraft fixture)
        {
            var motion = fixture.GetComponent<FortressPropellerMotion>();
            var visual = fixture.GetComponent<FortressPropellerDisplay>();
            var nodes = AircraftRegistry.Model?.Nodes;
            if (motion == null || visual == null || nodes == null) return default;

            var transforms = fixture.GetComponentsInChildren<Transform>(true).ToLookup(transform => transform.name);
            var geometry = nodes.Where(node => node.Mesh != null).ToLookup(node => node.Parent);
            var result = new PropellerReview { MinimumRpm = float.PositiveInfinity };
            for (int i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                if (node.Kind != 1 || transforms[node.Name].Count() != 1) continue;
                var pivot = transforms[node.Name].Single();
                var renderers = pivot.GetComponentsInChildren<MeshRenderer>(true);
                var blades = geometry[i].Where(mesh => mesh.Name.StartsWith("RotorBlade_", StringComparison.Ordinal) ||
                    mesh.Name == "Detail_Carbon_Blades").ToArray();
                var hubs = geometry[i].Except(blades).ToArray();
                bool IsAuthored(MeshRenderer renderer, ModelAsset.Node mesh) => renderer.name == mesh.Name &&
                    renderer.sharedMaterial == mesh.Material && renderer.GetComponent<MeshFilter>()?.sharedMesh == mesh.Mesh;
                bool Visible(ModelAsset.Node mesh) => renderers.Count(renderer => IsAuthored(renderer, mesh) &&
                    renderer.enabled && renderer.gameObject.activeInHierarchy) == 1;
                bool bladesRetained = blades.Length > 0 && blades.All(mesh => renderers.Count(renderer => IsAuthored(renderer, mesh)) == 1);
                bool stageValid = visual.TryReadStage(pivot, out int level, out var nativeRenderer);
                if (bladesRetained) result.AuthoredBladeStages++;
                if (stageValid && level == 0 && blades.All(Visible)) result.SolidStages++;
                if (stageValid && level == 1) result.LowDiskStages++;
                if (stageValid && level == 2) result.HighDiskStages++;
                if (hubs.Length > 0 && hubs.All(Visible)) result.HubStages++;
                result.UnexpectedMeshes += renderers.Count(renderer => renderer != nativeRenderer && !geometry[i].Any(mesh => IsAuthored(renderer, mesh)));
                result.MinimumRpm = Mathf.Min(result.MinimumRpm, motion.VisualRpmAt(pivot));
                result.Stages++;
            }

            if (result.Stages == 0) result.MinimumRpm = 0f;
            return result;
        }

        private IEnumerator VerifyPilotThrottle(Action<bool> report)
        {
            var fixture = aircraft;
            var input = fixture?.GetInputs();
            float readinessDeadline = Time.realtimeSinceStartup + 4f;
            while (fixture != null && fixture == aircraft && IsPilotReviewScene() &&
                Time.realtimeSinceStartup < readinessDeadline &&
                (!CanReviewThrottle(fixture) || input == null || input.throttle > .05f))
            {
                yield return null;
                input = fixture != null ? fixture.GetInputs() : null;
            }
            var state = fixture?.pilots.Select(pilot => pilot?.currentState).OfType<PilotPlayerState>().FirstOrDefault();
            var player = ReInput.isReady ? ReInput.players.GetPlayer(0) : null;
            var userData = AccessTools.Property(typeof(ReInput), "UserData")?.GetValue(null) as UserData;
            var definitions = userData == null ? null :
                AccessTools.Field(typeof(UserData), "customControllers")?.GetValue(userData) as List<CustomController_Editor>;
            var engines = fixture?.engineStates.OfType<Turbofan>().ToArray();
            if (!CanReviewThrottle(fixture) || state == null || player == null || userData == null || definitions == null ||
                SimulatedThrottle?.FieldType != typeof(float) || engines == null || engines.Length != 2 || input == null || input.throttle > .05f)
            {
                Record("native_throttle", "FAIL: parked local pilot, idle controls or native Rewired review source unavailable;" +
                    $"pilot_state={state != null};same_aircraft={fixture != null && fixture == aircraft};" +
                    $"local_aircraft={fixture != null && GameManager.IsLocalAircraft(fixture)};local_sim={fixture?.LocalSim};" +
                    $"on_runway={fixture != null && plan.Runway != null && plan.Runway.AircraftOnRunway(fixture)};" +
                    $"speed_m_s={fixture?.speed:F3};focused={Application.isFocused};controls_enabled={GameManager.flightControlsEnabled};" +
                    $"native_demand={input?.throttle:F3};native_engines={engines?.Length};rewired_player={player != null};" +
                    $"rewired_source={userData != null && definitions != null};native_throttle_field={SimulatedThrottle?.FieldType == typeof(float)}");
                report(false);
                yield break;
            }

            const string tag = "DFB offline throttle review";
            const string brake = "Brake";
            int oldSourceCount = definitions.Count;
            int restoredBefore = FortressThrottle.RestoredEdges;
            bool relative = PlayerSettings.throttleUseRelative;
            bool signedAxis = PlayerSettings.throttleUseNegative;
            float oldThrottle = input.throttle, oldBrake = input.brake;
            float oldSimulated = (float)SimulatedThrottle.GetValue(state);
            float idleWarmupAxis = signedAxis ? -.95f : .025f;
            float virtualAxis = idleWarmupAxis;
            float highRpm = 0f, reducedRpm = 0f;
            float idlePitch = 0f, highPitch = 0f;
            var audio = fixture.GetComponent<FortressPropellerAudio>();
            PropellerReview lowPropellers = default, midPropellers = default, highPropellers = default;
            string idleAudio = "unobserved", highAudio = "unobserved";
            bool idleAudioVerified = false, highAudioVerified = false;
            int samples = 0;
            string failure = null;
            CustomController device = null;
            CustomController_Editor definition = null;
            ControllerMap map = null;
            var suspendedThrottleBindings = new List<ActionElementMap>();
            try
            {
                try
                {
                    var throttleAction = ReInput.mapping.GetAction(FortressThrottle.ActionName);
                    var brakeAction = ReInput.mapping.GetAction(brake);
                    player.controllers.maps.GetElementMapsWithAction(FortressThrottle.ActionName, true, suspendedThrottleBindings);
                    suspendedThrottleBindings.RemoveAll(binding => !binding.enabled);
                    int category = suspendedThrottleBindings.FirstOrDefault()?.controllerMap.categoryId ?? 0;
                    userData.AddCustomController(Guid.NewGuid());
                    definition = userData.GetCustomController(oldSourceCount);
                    definition.AddAxis();
                    definition.AddButton();
                    device = ReInput.controllers.CreateCustomController(definition.id, tag);
                    map = ControllerMap.Create(device, category, 0);
                    if (device == null || map == null || throttleAction == null || brakeAction == null ||
                        !map.CreateElementMap(throttleAction.id, Pole.Positive, definition.axes[0].elementIdentifierId,
                            ControllerElementType.Axis, AxisRange.Full, false) ||
                        !map.CreateElementMap(brakeAction.id, Pole.Positive, definition.buttons[0].elementIdentifierId,
                            ControllerElementType.Button, AxisRange.Positive, false))
                        throw new InvalidOperationException("temporary Rewired throttle/brake map could not be created");
                    foreach (var binding in suspendedThrottleBindings) binding.enabled = false;
                    PlayerSettings.throttleUseRelative = false;
                    player.controllers.AddController(device, false);
                    player.controllers.maps.AddMap(device, map, true);
                    device.SetAxisUpdateCallback(_ => virtualAxis);
                    device.SetButtonUpdateCallback(_ => true);
                }
                catch (Exception exception) { failure = "temporary Rewired source: " + exception.Message; }

                if (failure == null)
                {
                    const float idleReadyRatio = .99f;
                    float began = Time.fixedTime;
                    float by = Time.realtimeSinceStartup + 20f;
                    float initialRpm = engines.Min(engine => engine.GetRPM());
                    bool IdleReady() => fixture.Ignition && input.brake >= .95f && input.throttle <= .08f &&
                        engines.All(engine => engine.GetRPM() >= idleReadyRatio * engine.GetMinRPM());
                    while (CanReviewThrottle(fixture) && Time.fixedTime - began < 10f && Time.realtimeSinceStartup < by && !IdleReady())
                        yield return new WaitForEndOfFrame();
                    bool ready = CanReviewThrottle(fixture) && IdleReady();
                    Record("native_throttle_warmup", $"{(ready ? "PASS_NATIVE_ENGINES_AT_IDLE" : "FAIL")};" +
                        $"ignition={fixture != null && fixture.Ignition};initial_rpm_min={initialRpm:F1};" +
                        $"actual_rpm_min={engines.Min(engine => engine.GetRPM()):F1};native_idle_rpm={engines.Min(engine => engine.GetMinRPM()):F1};" +
                        $"idle_ready_ratio={idleReadyRatio:F2};warmup_sim_seconds={Time.fixedTime - began:F2};" +
                        $"demand={input.throttle:F3};brake={input.brake:F2}");
                    idleAudioVerified = ready && audio != null && audio.TryReadLiveAudio(true, out idlePitch, out idleAudio);
                    if (ready) lowPropellers = ReadPropellerSpeed(fixture);
                    if (!ready) failure = "native engine cold start did not reach idle at the runway";
                }

                foreach (float position in new[] { .95f, .28f, .95f, 0f })
                {
                    if (failure != null) break;
                    bool high = position > .5f;
                    int edgesAtStart = FortressThrottle.RestoredEdges;
                    float raw = 0f, native = 0f, rpm = 0f;
                    float deadline = Time.realtimeSinceStartup + 4f;
                    float started = Time.fixedTime;
                    virtualAxis = position;
                    while (CanReviewThrottle(fixture) && Time.realtimeSinceStartup < deadline)
                    {
                        yield return new WaitForEndOfFrame();
                        raw = player.GetAxisRaw(FortressThrottle.ActionName);
                        native = input.throttle;
                        rpm = engines.Min(engine => engine.GetRPMRatio());
                        if (high && midPropellers.LowDiskStages != 12 && rpm >= .48f && rpm <= .58f)
                            midPropellers = ReadPropellerSpeed(fixture);
                        float expected = Mathf.Clamp01(signedAxis ? .5f * (raw + 1f) : raw);
                        if (Mathf.Abs(raw - position) <= .08f && Mathf.Abs(native - expected) <= .025f &&
                            input.brake >= .95f && (high ? rpm >= .93f : FortressThrottle.RestoredEdges > edgesAtStart && highRpm - rpm >= .08f))
                            break;
                    }
                    float target = Mathf.Clamp01(signedAxis ? .5f * (raw + 1f) : raw);
                    bool passed = CanReviewThrottle(fixture) && Mathf.Abs(raw - position) <= .08f &&
                        Mathf.Abs(native - target) <= .025f && input.brake >= .95f &&
                        (high ? rpm >= .93f : FortressThrottle.RestoredEdges > edgesAtStart && highRpm - rpm >= .08f);
                    Record("native_throttle_sample", $"position={position:F2};raw={raw:F3};demand={native:F3};rpm={rpm:F3};" +
                        $"brake={input.brake:F2};restored_edges={FortressThrottle.RestoredEdges - edgesAtStart};" +
                        $"phase_sim_seconds={Time.fixedTime - started:F2};passed={passed}");
                    if (!passed) failure = "native pilot, Rewired axis, brake or engine response differs from the commanded step";
                    else samples++;
                    if (high)
                    {
                        highRpm = rpm;
                        if (passed && audio != null)
                            highAudioVerified = audio.TryReadLiveAudio(true, out highPitch, out highAudio);
                        if (passed) highPropellers = ReadPropellerSpeed(fixture);
                    }
                    else reducedRpm = rpm;
                }

                if (failure == null)
                {
                    virtualAxis = signedAxis ? -1f : 0f;
                    float started = Time.fixedTime;
                    float by = Time.realtimeSinceStartup + 6f;
                    bool QuietIdle() => input.throttle <= .02f && input.brake >= .95f &&
                        engines.All(engine => engine.GetRPM() <= engine.GetMinRPM() * 1.10f);
                    while (CanReviewThrottle(fixture) && Time.realtimeSinceStartup < by && !QuietIdle())
                        yield return new WaitForEndOfFrame();
                    bool idle = CanReviewThrottle(fixture) && QuietIdle();
                    Record("native_throttle_idle_restore", $"{(idle ? "PASS_NATIVE_IDLE" : "FAIL")};demand={input.throttle:F3};" +
                        $"rpm_max={engines.Max(engine => engine.GetRPM()):F1};sim_seconds={Time.fixedTime - started:F2}");
                    if (!idle) failure = "native idle was not restored before the controller was removed";
                }
            }
            finally
            {
                try
                {
                    if (device != null)
                    {
                        device.SetAxisUpdateCallback(null);
                        device.SetButtonUpdateCallback(null);
                        if (map != null) player.controllers.maps.RemoveMap(device.type, device.id, map.id);
                    }
                }
                catch (Exception exception) { failure = "temporary Rewired map cleanup: " + exception.Message; }
                try
                {
                    if (device != null && !ReInput.controllers.DestroyCustomController(device))
                        failure = "temporary Rewired controller was not removed";
                }
                catch (Exception exception) { failure = "temporary Rewired controller cleanup: " + exception.Message; }
                try
                {
                    foreach (var binding in suspendedThrottleBindings) binding.enabled = true;
                    if (definition != null)
                    {
                        int index = definitions.IndexOf(definition);
                        if (index >= 0) userData.DeleteCustomController(index);
                    }
                }
                catch (Exception exception) { failure = "Rewired binding restoration: " + exception.Message; }
                finally
                {
                    PlayerSettings.throttleUseRelative = relative;
                    if (fixture != null && fixture == aircraft && fixture.Player != null && GameManager.IsLocalAircraft(fixture))
                    {
                        SimulatedThrottle.SetValue(state, oldSimulated);
                        input.throttle = oldThrottle;
                        input.brake = oldBrake;
                    }
                }
            }

            int restored = FortressThrottle.RestoredEdges - restoredBefore;
            bool cleaned = definitions.Count == oldSourceCount && ReInput.controllers.GetFirstCustomControllerWithTag(tag) == null &&
                suspendedThrottleBindings.All(binding => binding.enabled) && PlayerSettings.throttleUseRelative == relative &&
                Mathf.Abs(input.throttle - oldThrottle) <= .001f;
            bool complete = failure == null && cleaned && samples == 4 && restored >= 2;
            Record("native_throttle", $"{(complete ? "PASS_NATIVE_REWIRED_THROTTLE_AND_ENGINE_RESPONSE" : "FAIL")};" +
                $"native_samples={samples};restored_edges={restored};rpm_high={highRpm:F3};rpm_reduced={reducedRpm:F3};" +
                $"temporary_controller_removed={cleaned};signed_axis={signedAxis};error={failure}");
            bool response = idleAudioVerified && highAudioVerified && highPitch > idlePitch + .12f;
            Record("native_propeller_audio_response", $"{(response ? "PASS_A19_CABIN_PITCH_FOLLOWS_NATIVE_RPM" : "FAIL")};" +
                $"idle_pitch={idlePitch:F3};high_pitch={highPitch:F3};idle=[{idleAudio}];high=[{highAudio}]");
            float fullVisualRpm = fixture.GetComponent<FortressPropellerMotion>()?.MaximumVisualRpm ?? 0f;
            bool AllAuthoredRetained(PropellerReview sample) => sample.Stages == 12 && sample.AuthoredBladeStages == 12 &&
                sample.HubStages == 12 && sample.UnexpectedMeshes == 0;
            bool speedVerified = AllAuthoredRetained(lowPropellers) && AllAuthoredRetained(highPropellers) &&
                lowPropellers.MinimumRpm > 0f && lowPropellers.MinimumRpm <= .55f * fullVisualRpm &&
                highPropellers.MinimumRpm >= .90f * fullVisualRpm && highPropellers.MinimumRpm <= fullVisualRpm + .001f;
            Record("native_propeller_speed", $"{(speedVerified ? "PASS_TWELVE_NATIVE_RPM_STAGES" : "FAIL")};" +
                $"idle_stages={lowPropellers.Stages};high_stages={highPropellers.Stages};" +
                $"min_idle_visual_rpm={lowPropellers.MinimumRpm:F1};min_high_visual_rpm={highPropellers.MinimumRpm:F1};" +
                $"full_visual_rpm={fullVisualRpm:F1};visual_multiplier={FortressPropellerMotion.VisualMultiplier:F2}");
            bool displayVerified = AllAuthoredRetained(lowPropellers) && AllAuthoredRetained(midPropellers) && AllAuthoredRetained(highPropellers) &&
                lowPropellers.SolidStages == 12 && midPropellers.LowDiskStages == 12 && highPropellers.HighDiskStages == 12;
            Record("native_propeller_visual", $"{(displayVerified ? "PASS_NATIVE_A19_LOD_AND_RETAINED_HUBS" : "FAIL")};" +
                $"idle_solid_stages={lowPropellers.SolidStages};middle_native_disks={midPropellers.LowDiskStages};" +
                $"high_native_disks={highPropellers.HighDiskStages};hub_stages={lowPropellers.HubStages}/{midPropellers.HubStages}/{highPropellers.HubStages};" +
                $"authored_blade_meshes_retained={lowPropellers.AuthoredBladeStages}/{midPropellers.AuthoredBladeStages}/{highPropellers.AuthoredBladeStages};" +
                $"unexpected_meshes={lowPropellers.UnexpectedMeshes}/{midPropellers.UnexpectedMeshes}/{highPropellers.UnexpectedMeshes}");
            report(complete);
        }
    }
}
