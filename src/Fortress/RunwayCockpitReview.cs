using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private const float CockpitSampleSeconds = 1f;
        private const float CockpitEyeToleranceM = .004f;
        private const float CockpitFrameDriftToleranceM = .006f;

        private static bool IsDockedCockpitMap(DynamicMap map) => map != null && map.hudMapAnchor != null &&
            map.transform.parent == map.hudMapAnchor && !DynamicMap.mapMaximized &&
            map.maximizedMapCanvas != null && !map.maximizedMapCanvas.gameObject.activeSelf;

        private static bool MatchesSingleActivePilot(Aircraft aircraft, out int count)
        {
            count = 0;
            var listed = aircraft.pilots?.Length == 1 ? aircraft.pilots[0] : null;
            bool foundListed = false;
            // The native cockpit AeroPart becomes a scene-root rigid body at spawn.
            foreach (var pilot in Resources.FindObjectsOfTypeAll<Pilot>())
            {
                if (pilot == null || !pilot.isActiveAndEnabled || pilot.aircraft != aircraft) continue;
                count++;
                foundListed |= pilot == listed;
            }
            return count == 1 && foundListed;
        }

        private IEnumerator ReviewCockpitAirframe(Aircraft fixture)
        {
            var manager = SceneSingleton<CameraStateManager>.i;
            var panorama = fixture.GetComponent<FortressPanorama>();
            bool ParkedView() => Application.isFocused && fixture != null && !fixture.disabled && fixture.speed < 2f &&
                FortressCockpit.IsCabinView(manager, fixture) && GameManager.GetLocalAircraft(out var local) && local == fixture;

            yield return new WaitForEndOfFrame();
            if (panorama == null || !panorama.TryGetViewEvidence(Time.frameCount, out var view))
            {
                Record("cockpit_airframe_render", "NOT_SAMPLED;native cockpit view was unavailable");
                yield break;
            }

            bool passed = view.ClearWorld && view.AirframeRequested && view.FuselageRetained > 0 && view.MainWingsRetained > 0;
            Record("cockpit_airframe_render", $"{(passed ? "PASS" : "FAIL")};visible_fuselage={view.FuselageRetained};" +
                $"visible_wings={view.MainWingsRetained};visible_window_frame={view.WindowFrameDrawn};" +
                $"gear_hidden={view.GearHidden};upper_glazing_hidden={view.UpperGlazingHidden};" +
                $"clear_view={view.GearAndGlazingClear};exterior_restored={view.ExteriorRestored}");
            if (!passed || !ParkedView()) yield break;

            var look = Quaternion.Euler(7f, 58f, 0f);
            var reviewLook = manager.gameObject.AddComponent<RunwayCockpitReviewLook>();
            reviewLook.Begin(ParkedView, look);
            try
            {
                yield return CaptureRunwayFrame(cockpit: true,
                    cockpitView: () => ParkedView() && Quaternion.Angle(manager.transform.localRotation, look) < .1f,
                    viewSuffix: "airframe");
            }
            finally { if (reviewLook != null) reviewLook.End(); }
        }

        private IEnumerator VerifyCockpitPose(Action<bool> finished)
        {
            var fixture = aircraft;
            var pilot = fixture?.Player;
            var manager = SceneSingleton<CameraStateManager>.i;
            var main = manager?.mainCamera;
            var pivot = manager?.cameraPivot;
            var eye = fixture?.cockpitViewPoint;
            var map = SceneSingleton<DynamicMap>.i;
            var cabin = fixture == null ? null : fixture.GetComponent<FortressCockpit>();
            var panorama = fixture == null ? null : fixture.GetComponent<FortressPanorama>();
            var displays = fixture == null ? null : fixture.GetComponent<FortressCockpitDisplays>();

            bool IsSameOwnedCockpit() => this != null && IsPilotReviewScene() && fixture != null && aircraft == fixture &&
                fixture.definition == AircraftRegistry.Definition && fixture.LocalSim && !fixture.disabled &&
                pilot != null && pilot.IsLocalPlayer && pilot.Aircraft == fixture && fixture.Player == pilot &&
                GameManager.GetLocalAircraft(out var local) && local == fixture && GameManager.flightControlsEnabled &&
                manager != null && SceneSingleton<CameraStateManager>.i == manager && FortressCockpit.IsCabinView(manager, fixture) &&
                eye != null && eye.name == "Cockpit_View_00" && fixture.cockpitViewPoint == eye &&
                cabin != null && cabin.IsConfiguredEye(eye) && panorama != null && displays != null &&
                pivot != null && manager.cameraPivot == pivot && main != null && manager.mainCamera == main;

            if (!IsSameOwnedCockpit())
            {
                Record("cockpit_stability", "ABORT: owned Fortress model-eye cockpit unavailable");
                finished(false);
                yield break;
            }

            int lastFrame = -1, lastEvidenceFrame = -1, samples = 0, clearWorldSamples = 0, dockedMapSamples = 0;
            int evidenceSamples = 0, worldScreenSamples = 0, overlaySamples = 0, clearGeometrySamples = 0;
            int minOwnRenderers = int.MaxValue, minGlazing = int.MaxValue, minGear = int.MaxValue, maxUnparentedGear = 0;
            int minLowerCabin = int.MaxValue, minSeats = int.MaxValue, minScreens = int.MaxValue, restoredSamples = 0;
            int minWindowFrame = int.MaxValue;
            int forwardDisplayFrames = 0, forwardMinHeadings = int.MaxValue, firstForwardRefresh = -1, lastForwardRefresh = 0;
            int indexedStations = 0, mappedParts = 0, maxContacts = 0;
            float firstAt = 0f, elapsed = 0f;
            float entryFov = 0f;
            float largestNativeNearClip = 0f, largestRenderedNearClip = 0f;
            Vector3? sampledEyeOffset = null;
            float maxAnchorError = 0f, maxFrameDrift = 0f, maxSeatDisplacement = 0f, maxLookChange = 0f;
            Vector3 firstSeat = default, lastSeat = default;
            Quaternion firstLook = Quaternion.identity;
            string abort = null;

            void Sample(Camera rendered)
            {
                if (rendered != main || lastFrame == Time.frameCount || abort != null) return;
                if (!IsSameOwnedCockpit())
                {
                    abort = "scene, ownership or camera changed";
                    Camera.onPostRender -= Sample;
                    RenderPipelineManager.endCameraRendering -= SampleSrp;
                    return;
                }

                lastFrame = Time.frameCount;
                float now = Time.realtimeSinceStartup;
                var seat = eye.InverseTransformPoint(main.transform.position);
                var look = Quaternion.Inverse(eye.rotation) * main.transform.rotation;
                if (samples == 0)
                {
                    firstAt = now;
                    firstSeat = lastSeat = seat;
                    firstLook = look;
                    entryFov = main.fieldOfView;
                    sampledEyeOffset = cabin.EyeOffsetInAircraft();
                }
                elapsed = now - firstAt;
                samples++;
                if (SceneSingleton<DynamicMap>.i == map && IsDockedCockpitMap(map)) dockedMapSamples++;
                maxAnchorError = Mathf.Max(maxAnchorError, Vector3.Distance(pivot.position, eye.position));
                maxFrameDrift = Mathf.Max(maxFrameDrift, Vector3.Distance(seat, lastSeat));
                maxSeatDisplacement = Mathf.Max(maxSeatDisplacement, Vector3.Distance(seat, firstSeat));
                maxLookChange = Mathf.Max(maxLookChange, Quaternion.Angle(firstLook, look));
                lastSeat = seat;
            }

            void CollectViewEvidence()
            {
                // The main render callback supplies the pose. The next update
                // can check both the world camera and the native cockpit overlay.
                if (lastFrame == lastEvidenceFrame) return;
                lastEvidenceFrame = lastFrame;
                if (!panorama.TryGetViewEvidence(lastFrame, out var view)) return;
                evidenceSamples++;
                minOwnRenderers = Math.Min(minOwnRenderers, view.OwnHidden);
                minGlazing = Math.Min(minGlazing, view.UpperGlazingHidden);
                minGear = Math.Min(minGear, view.GearHidden);
                maxUnparentedGear = Math.Max(maxUnparentedGear, view.UnparentedGearHidden);
                minLowerCabin = Math.Min(minLowerCabin, view.InteriorRetained);
                minSeats = Math.Min(minSeats, view.SeatsRetained);
                minScreens = Math.Min(minScreens, view.ScreensRetained);
                minWindowFrame = Math.Min(minWindowFrame, view.WindowFrameDrawn);
                if (view.WorldOnScreen) worldScreenSamples++;
                if (view.OverlayRendered) overlaySamples++;
                if (view.GearAndGlazingClear) clearGeometrySamples++;
                if (view.ExteriorRestored) restoredSamples++;
                if (view.ClearWorld) clearWorldSamples++;
                largestNativeNearClip = Mathf.Max(largestNativeNearClip, view.PreviousWorldNearClip);
                largestRenderedNearClip = Mathf.Max(largestRenderedNearClip, view.RenderedWorldNearClip);
                if (displays.TryGetReviewEvidence(main, view.RenderedWorldNearClip, out _, out int headings,
                    out int updates, out indexedStations, out mappedParts, out int contacts))
                {
                    if (firstForwardRefresh < 0) firstForwardRefresh = updates;
                    lastForwardRefresh = updates;
                    maxContacts = Math.Max(maxContacts, contacts);
                    if (headings == 3) forwardDisplayFrames++;
                }
                forwardMinHeadings = Math.Min(forwardMinHeadings, headings);
            }

            void SampleSrp(ScriptableRenderContext context, Camera rendered) => Sample(rendered);

            Camera.onPostRender += Sample;
            RenderPipelineManager.endCameraRendering += SampleSrp;
            try
            {
                float deadline = Time.realtimeSinceStartup + 3f;
                while (elapsed < CockpitSampleSeconds && Time.realtimeSinceStartup < deadline)
                {
                    yield return null;
                    if (abort != null || !IsSameOwnedCockpit())
                    {
                        abort = "scene, ownership or camera changed";
                        break;
                    }
                    CollectViewEvidence();
                }
            }
            finally
            {
                Camera.onPostRender -= Sample;
                RenderPipelineManager.endCameraRendering -= SampleSrp;
            }

            bool stable = abort == null && IsSameOwnedCockpit() && elapsed >= CockpitSampleSeconds && samples >= 6 &&
                maxAnchorError <= CockpitEyeToleranceM && maxFrameDrift <= CockpitFrameDriftToleranceM &&
                maxSeatDisplacement <= .012f && maxLookChange <= .4f &&
                dockedMapSamples == samples && IsDockedCockpitMap(map) && clearWorldSamples == samples;
            var nativeStatusAnchor = SceneSingleton<FlightHud>.i?.statusAnchor;
            var hudStatus = nativeStatusAnchor != null ? nativeStatusAnchor.GetComponentInChildren<StatusDisplay>(true) : null;
            bool nativeHudRetained = hudStatus != null && hudStatus.GetComponentsInChildren<UnityEngine.UI.Image>(true)
                .Any(image => image.sprite?.name == "Fortress plan view");
            int forwardUpdates = firstForwardRefresh < 0 ? 0 : lastForwardRefresh - firstForwardRefresh;
            bool forwardDisplays = stable && forwardDisplayFrames >= samples - 2 && forwardUpdates >= 4 && nativeHudRetained;
            int displaySamples = 0, displayFrames = 0, minDisplays = int.MaxValue, firstRefresh = -1, lastRefresh = 0;
            float displayLookDegrees = 0f;
            bool displayPass = false, terrainAligned = false, defaultLookRestored = false;
            bool terrainPixels = false;
            string terrainEvidence = "terrain_alignment_not_sampled=True";
            string terrainPixelsEvidence = "comparison_not_run=True";
            bool ParkedInSameCockpit() => IsSameOwnedCockpit() && Application.isFocused && manager.transform.parent == pivot &&
                fixture.speed < 2f && plan.Runway != null && plan.Runway.AircraftOnRunway(fixture);
            if (forwardDisplays && ParkedInSameCockpit() && displays.TryGetReviewLook(main, manager.transform, out var lowerLook))
            {
                var defaultLook = manager.transform.localRotation;
                displayLookDegrees = Quaternion.Angle(defaultLook, lowerLook);
                var reviewLook = manager.gameObject.AddComponent<RunwayCockpitReviewLook>();
                reviewLook.Begin(ParkedInSameCockpit, lowerLook);
                try
                {
                    yield return null;
                    float until = Time.realtimeSinceStartup + CockpitSampleSeconds;
                    do
                    {
                        yield return new WaitForEndOfFrame();
                        if (!InspectingDisplays()) break;
                        displaySamples++;
                        if (displays.TryGetReviewEvidence(main, largestRenderedNearClip, out int shown, out _,
                            out int updates, out indexedStations, out mappedParts, out int contacts) && shown == 3)
                        {
                            if (firstRefresh < 0) firstRefresh = updates;
                            lastRefresh = updates;
                            maxContacts = Math.Max(maxContacts, contacts);
                            displayFrames++;
                        }
                        minDisplays = Math.Min(minDisplays, shown);
                    } while (Time.realtimeSinceStartup < until);

                    displayPass = InspectingDisplays() && displayFrames >= 6 && displayFrames == displaySamples && lastRefresh - firstRefresh >= 4;
                    terrainAligned = displays.TryGetRadarTerrainEvidence(out terrainEvidence);
                    if (displayPass && terrainAligned)
                        yield return VerifyRadarPixels(displays, main, largestRenderedNearClip, InspectingDisplays, (success, summary) =>
                        {
                            terrainPixels = success;
                            terrainPixelsEvidence = summary;
                        });
                    if (displayPass && InspectingDisplays())
                        yield return CaptureRunwayFrame(cockpit: true, cockpitView: InspectingDisplays);
                }
                finally { if (reviewLook != null) reviewLook.End(); }
                yield return new WaitForEndOfFrame();
                defaultLookRestored = ParkedInSameCockpit() && Quaternion.Angle(manager.transform.localRotation, defaultLook) <= .4f;

                bool InspectingDisplays() => ParkedInSameCockpit() && reviewLook != null && reviewLook.isActiveAndEnabled &&
                    Quaternion.Angle(manager.transform.localRotation, lowerLook) <= .05f;
            }
            displayPass &= forwardDisplays && defaultLookRestored;
            int updatesInView = firstRefresh < 0 ? 0 : lastRefresh - firstRefresh;
            Record("cockpit_mfd", $"{(displayPass ? "PASS_THREE_LIVE_DISPLAYS_AND_NATIVE_HUD" : "FAIL: three live screens not confirmed")};" +
                $"visible_samples={displayFrames}/{displaySamples};on_screen_min={(displaySamples > 0 ? minDisplays : 0)};" +
                $"data_refreshes={updatesInView};look_down_deg={displayLookDegrees:F2};entry_view_restored={defaultLookRestored};" +
                $"forward_title_samples={forwardDisplayFrames}/{samples};forward_titles_min={Measured(forwardMinHeadings)};forward_data_refreshes={forwardUpdates};" +
                $"native_stations={indexedStations};observed_damage_parts={mappedParts};max_radar_contacts={maxContacts};" +
                $"external_hud_diagram_retained={nativeHudRetained};{displays.StoresReviewEvidence()}");
            bool terrainPass = displayPass && terrainAligned && terrainPixels;
            Record("cockpit_radar_terrain", $"{(terrainPass ? "PASS_NATIVE_TERRAIN_CENTERED_ON_AIRCRAFT" : "FAIL: native terrain pixels and alignment not confirmed")};" +
                $"{terrainEvidence};{terrainPixelsEvidence}");
            bool centered = cabin.TryGetCenteredCrew(out var lateral, out float nativeOriginError);
            bool ownerRoster = MatchesSingleActivePilot(fixture, out int nativePilots);
            bool ejectionAnchored = centered && ownerRoster && cabin.TryGetEjectionAnchor(0, out _) &&
                !cabin.TryGetEjectionAnchor(1, out _) && FortressCockpit.NativeEjectionSetupHooked;
            Record("cockpit_ejection_anchors", $"{(ejectionAnchored ? "PASS_ONE_CENTERED_NATIVE_SEAT_AND_ORIGIN" : "FAIL: single centered crew not confirmed")};" +
                $"native_pilots={nativePilots};pilot_array={fixture.pilots.Length};owner_roster_matches={ownerRoster};" +
                $"seat_eye_exit_lateral_m={lateral.x:F5},{lateral.y:F5},{lateral.z:F5};" +
                $"native_pilot_to_exit_m={nativeOriginError:F5};native_ejection_exercised=False");
            string outcome = stable ? "PASS_MODEL_EYE_ANCHORED" : abort != null ? "ABORT: " + abort : "FAIL: nominal rendered cockpit pose not confirmed";
            Record("cockpit_stability", $"{outcome};frames={samples};t_s={elapsed:F2};eye_error_m={maxAnchorError:F5};" +
                $"seat_frame_drift_m={maxFrameDrift:F5};seat_displacement_m={maxSeatDisplacement:F5};local_view_change_deg={maxLookChange:F3};" +
                $"direct_world_samples={clearWorldSamples};docked_map_samples={dockedMapSamples};render_evidence_samples={evidenceSamples};" +
                $"screen_world_samples={worldScreenSamples};cockpit_overlay_samples={overlaySamples};clear_geometry_samples={clearGeometrySamples};" +
                $"own_renderers_hidden_min={Measured(minOwnRenderers)};upper_glazing_hidden_min={Measured(minGlazing)};" +
                $"gear_hidden_min={Measured(minGear)};unparented_gear_hidden_max={maxUnparentedGear};" +
                $"lower_interior_retained_min={Measured(minLowerCabin)};seats_retained_min={Measured(minSeats)};" +
                $"screens_retained_min={Measured(minScreens)};window_frame_renderers_min={Measured(minWindowFrame)};" +
                $"exterior_restored_samples={restoredSamples};" +
                $"native_near_clip_max_m={largestNativeNearClip:F3};rendered_near_clip_max_m={largestRenderedNearClip:F3};" +
                $"entry_fov_deg={entryFov:F1};eye_offset_aircraft_m={sampledEyeOffset?.ToString("F3") ?? "unavailable"}");
            finished(stable && displayPass && terrainPass && ejectionAnchored);

            int Measured(int minimum) => evidenceSamples > 0 ? minimum : 0;
        }

        private static IEnumerator VerifyRadarPixels(FortressCockpitDisplays displays, Camera main, float renderedNearClip,
            Func<bool> sameOwner, Action<bool,string> complete)
        {
            try
            {
                displays.HideRadarTerrainForReview(true);
                yield return new WaitForEndOfFrame();
                if (!sameOwner() || !Capture(out var plain))
                {
                    complete(false,"unpainted_capture=False");
                    yield break;
                }
                displays.HideRadarTerrainForReview(false);
                yield return new WaitForEndOfFrame();
                if (!sameOwner() || !Capture(out var geographic) || geographic.Count!=plain.Count)
                {
                    complete(false,"terrain_capture=False");
                    yield break;
                }
                var differences = geographic.Zip(plain,(withTerrain,without) => withTerrain-without).OrderBy(value => value).ToArray();
                float coverage = differences.Count(value => value>.054f)/(float)differences.Length;
                float mean = differences.Average();
                float tonalSpread = differences[(int)(differences.Length*.88f)]-differences[(int)(differences.Length*.12f)];
                bool visibleTerrain = coverage>=.30f && mean>=.045f && tonalSpread>=.030f;
                complete(visibleTerrain,$"terrain_pixels_visible={visibleTerrain};actual_frame_samples={differences.Length};" +
                    $"illuminated_area_fraction={coverage:F3};terrain_luma_gain={mean:F4};terrain_tonal_spread={tonalSpread:F4}");
            }
            finally { displays.HideRadarTerrainForReview(false); }

            bool Capture(out List<float> pixels)
            {
                var frame = ScreenCapture.CaptureScreenshotAsTexture();
                try { return displays.TryGetRadarPixelSamples(main,renderedNearClip,frame,out pixels); }
                finally { if (frame != null) UnityEngine.Object.Destroy(frame); }
            }
        }
    }

    // Run a short actual cockpit-camera inspection after the native order-2 camera update.
    [DefaultExecutionOrder(3)]
    internal sealed class RunwayCockpitReviewLook : MonoBehaviour
    {
        private Func<bool> valid;
        private Transform pivot;
        private Quaternion entryLook, reviewLook;

        internal void Begin(Func<bool> canInspect, Quaternion look)
        {
            valid = canInspect;
            pivot = transform.parent;
            entryLook = transform.localRotation;
            reviewLook = look;
        }

        private void LateUpdate()
        {
            if (valid?.Invoke() == true && transform.parent == pivot) transform.localRotation = reviewLook;
            else End();
        }

        internal void End()
        {
            Restore();
            enabled = false;
            Destroy(this);
        }

        private void OnDisable() => Restore();

        private void Restore()
        {
            if (valid == null) return;
            if (transform.parent == pivot) transform.localRotation = entryLook;
            valid = null;
        }
    }
}
