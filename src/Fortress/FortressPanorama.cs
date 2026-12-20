using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Rendering;

namespace DFB.Fortress
{
    public sealed class FortressPanorama : MonoBehaviour
    {
        internal const float WorldNearClipMeters = .075f;
        [SerializeField] private Aircraft owner;
        [SerializeField] private Renderer[] airframe, gear, glazing, lowerCabin, seats, screens;
        [SerializeField] private Renderer[] windowFrame = Array.Empty<Renderer>();
        [SerializeField] private Renderer[] fuselage, mainWings;
        private static ConfigEntry<bool> showAirframe;
        private static bool RetainAirframe => showAirframe?.Value ?? true;
        private static readonly int OverlayLayers = LayerMask.GetMask("HUD", "UI");
        private readonly List<Renderer> candidates = new List<Renderer>();
        private readonly List<Renderer> muted = new List<Renderer>();
        private Camera activeCamera;
        private float previousNearClip;
        private bool restoreNearClip;
        private HashSet<Renderer> interior;
        private int lastWorldFrame = -1, lastOverlayFrame = -1;
        private ViewEvidence lastWorld, lastOverlay;
        private bool overlayExpected;

        internal struct ViewEvidence
        {
            internal int OwnHidden, GearHidden, UnparentedGearHidden, UpperGlazingHidden, InteriorRetained, SeatsRetained, ScreensRetained;
            internal int WindowFrameDrawn, FuselageRetained, MainWingsRetained;
            internal bool AirframeRequested;
            internal float RenderedWorldNearClip, PreviousWorldNearClip;
            internal bool GearAndGlazingClear, ExteriorRestored, WorldOnScreen, OverlayRendered, ClearWorld;
        }

        internal static void BindSettings(ConfigFile config)
        {
            showAirframe = config.Bind("Cockpit", "ShowAirframeInPanorama", true,
                "Show the exterior airframe around the cockpit windows. The obstructing canopy pieces and landing gear stay hidden from the pilot view.");
        }

        internal static void Configure(Aircraft aircraft, Transform[] nodes)
        {
            var panorama = aircraft.gameObject.AddComponent<FortressPanorama>();
            panorama.owner = aircraft;
            var authored = nodes.Select(node => node.GetComponent<Renderer>()).Where(renderer => renderer != null)
                .Concat(aircraft.GetComponentsInChildren<Renderer>(true).Where(renderer =>
                    Starts(renderer, "CockpitView_LowerCabin_Native_Controls_"))).Distinct().ToArray();
            panorama.airframe = authored;
            panorama.gear = authored.Where(renderer => Starts(renderer, "CockpitView_Gear_")).ToArray();
            panorama.glazing = authored.Where(renderer => Starts(renderer, "CockpitView_UpperGlazing_")).ToArray();
            panorama.windowFrame = authored.Where(renderer => Starts(renderer, "CockpitView_WindowFrame_")).ToArray();
            panorama.fuselage = authored.Where(renderer => Starts(renderer, "Fuselage_Revised_")).ToArray();
            panorama.mainWings = authored.Where(renderer => Starts(renderer, "MAINWING_FIXED_")).ToArray();
            foreach (var renderer in panorama.windowFrame) renderer.shadowCastingMode = ShadowCastingMode.Off;
            panorama.SetWindowFrameVisible(false);
            panorama.seats = authored.Where(renderer => Starts(renderer, "CockpitView_Seat_")).ToArray();
            panorama.screens = authored.Where(renderer => Starts(renderer, "CockpitView_Screen_")).ToArray();
            panorama.lowerCabin = authored.Where(renderer => Starts(renderer, "CockpitView_LowerCabin_"))
                .Concat(panorama.seats).Concat(panorama.screens).ToArray();
            Plugin.Log.LogInfo($"Fortress cockpit render batches: gear={panorama.gear.Length}, glazing={panorama.glazing.Length}, " +
                $"lower={panorama.lowerCabin.Length}, seats={panorama.seats.Length}, screens={panorama.screens.Length}, " +
                $"pilot window frame={panorama.windowFrame.Length}, fuselage={panorama.fuselage.Length}, " +
                $"main wings={panorama.mainWings.Length}, show airframe={RetainAirframe}");
        }

        private static bool Starts(Renderer renderer, string prefix) => renderer.name.StartsWith(prefix, StringComparison.Ordinal);

        private void OnEnable()
        {
            SetWindowFrameVisible(false);
            RenderPipelineManager.beginCameraRendering += BeforeSrp;
            RenderPipelineManager.endCameraRendering += AfterSrp;
            Camera.onPreCull += Begin;
            Camera.onPostRender += End;
        }

        private void OnDisable()
        {
            Camera.onPreCull -= Begin;
            Camera.onPostRender -= End;
            RenderPipelineManager.beginCameraRendering -= BeforeSrp;
            RenderPipelineManager.endCameraRendering -= AfterSrp;
            Restore();
        }

        // Scope pilot-view visibility to the two cockpit cameras. Outside cameras
        // continue to draw the standard exterior and canopy.
        private void Begin(Camera camera)
        {
            if (camera == activeCamera) return;
            Restore();
            var manager = SceneSingleton<CameraStateManager>.i;
            if (!FortressCockpit.IsCabinView(manager, owner) ||
                (camera != manager.mainCamera && camera != manager.cockpitCamRender) ||
                !GameManager.GetLocalAircraft(out var local) || local != owner) return;

            activeCamera = camera;
            // The authored cabin and world-space screens share the world camera's
            // Default layer. Native selection teardown can leave that camera at
            // a 1 m near plane, cutting close cabin geometry during free look.
            if (camera == manager.mainCamera && camera.nearClipPlane > WorldNearClipMeters)
            {
                previousNearClip = camera.nearClipPlane;
                restoreNearClip = true;
                camera.nearClipPlane = WorldNearClipMeters;
            }
            if (interior == null) interior = new HashSet<Renderer>(lowerCabin.Concat(windowFrame));
            SetWindowFrameVisible(true);
            if (RetainAirframe)
            {
                Mute(gear);
                Mute(glazing);
                return;
            }

            // Complex physics removes aero-part transforms from the aircraft tree.
            // Keep authored references and follow the native ownership list for live parts.
            Mute(airframe);
            MuteChildren(owner);
            var parts = owner.GetAllParts();
            if (parts == null) return;
            foreach (var part in parts)
            {
                if (part == null || part.parentUnit != owner || part.IsDetached() || part.transform.IsChildOf(owner.transform)) continue;
                MuteChildren(part);
            }
        }

        private void MuteChildren(Component root)
        {
            root.GetComponentsInChildren<Renderer>(false, candidates);
            Mute(candidates);
            candidates.Clear();
        }

        private void Mute(IEnumerable<Renderer> renderers)
        {
            foreach (var renderer in renderers)
            {
                if (!ActiveRenderer(renderer) || ((1 << renderer.gameObject.layer) & OverlayLayers) != 0 ||
                    renderer.forceRenderingOff || interior.Contains(renderer)) continue;
                renderer.forceRenderingOff = true;
                muted.Add(renderer);
            }
        }

        private static bool ActiveRenderer(Renderer renderer) => renderer != null && renderer.enabled && renderer.gameObject.activeInHierarchy;

        private static int VisibleIn(Camera camera, Renderer[] renderers) => renderers.Count(renderer =>
            ActiveRenderer(renderer) && !renderer.forceRenderingOff && ((1 << renderer.gameObject.layer) & camera.cullingMask) != 0);

        private void End(Camera camera)
        {
            if (camera != activeCamera) return;
            var manager = SceneSingleton<CameraStateManager>.i;
            bool isWorld = manager != null && camera == manager.mainCamera;
            if (!isWorld && (manager == null || camera != manager.cockpitCamRender))
            {
                Restore();
                return;
            }
            var view = new ViewEvidence
            {
                OwnHidden = muted.Count,
                GearHidden = gear.Count(renderer => ActiveRenderer(renderer) && renderer.forceRenderingOff),
                UnparentedGearHidden = gear.Count(renderer => ActiveRenderer(renderer) && renderer.forceRenderingOff &&
                    !renderer.transform.IsChildOf(owner.transform)),
                UpperGlazingHidden = glazing.Count(renderer => ActiveRenderer(renderer) && renderer.forceRenderingOff),
                InteriorRetained = VisibleIn(camera, lowerCabin), SeatsRetained = VisibleIn(camera, seats), ScreensRetained = VisibleIn(camera, screens),
                WindowFrameDrawn = VisibleIn(camera, windowFrame),
                AirframeRequested = RetainAirframe,
                FuselageRetained = VisibleIn(camera, fuselage),
                MainWingsRetained = VisibleIn(camera, mainWings),
                GearAndGlazingClear = VisibleIn(camera, gear) == 0 && VisibleIn(camera, glazing) == 0,
                WorldOnScreen = isWorld && camera.targetTexture == null,
                RenderedWorldNearClip = isWorld ? camera.nearClipPlane : 0f,
                PreviousWorldNearClip = isWorld ? restoreNearClip ? previousNearClip : camera.nearClipPlane : 0f
            };
            view.ExteriorRestored = Restore();
            if (isWorld)
            {
                lastWorldFrame = Time.frameCount;
                lastWorld = view;
                overlayExpected = manager.cockpitCamRender != null && manager.cockpitCamRender != camera &&
                    manager.cockpitCamRender.isActiveAndEnabled;
            }
            else
            {
                lastOverlayFrame = Time.frameCount;
                lastOverlay = view;
            }
        }

        internal bool TryGetViewEvidence(int frame, out ViewEvidence evidence)
        {
            evidence = default;
            if (lastWorldFrame != frame) return false;
            evidence = lastWorld;
            if (lastOverlayFrame == frame)
            {
                evidence.OverlayRendered = true;
                evidence.GearAndGlazingClear &= lastOverlay.GearAndGlazingClear;
                evidence.ExteriorRestored &= lastOverlay.ExteriorRestored;
                evidence.InteriorRetained = Math.Max(evidence.InteriorRetained, lastOverlay.InteriorRetained);
                evidence.SeatsRetained = Math.Max(evidence.SeatsRetained, lastOverlay.SeatsRetained);
                evidence.ScreensRetained = Math.Max(evidence.ScreensRetained, lastOverlay.ScreensRetained);
                evidence.WindowFrameDrawn = Math.Max(evidence.WindowFrameDrawn, lastOverlay.WindowFrameDrawn);
            }
            evidence.ClearWorld = evidence.WorldOnScreen && activeCamera == null && evidence.OwnHidden > 0 && evidence.GearHidden > 0 &&
                evidence.UpperGlazingHidden > 0 && evidence.InteriorRetained > 0 && evidence.SeatsRetained > 0 && evidence.ScreensRetained > 0 &&
                evidence.RenderedWorldNearClip > 0f && evidence.RenderedWorldNearClip <= WorldNearClipMeters + .001f &&
                evidence.GearAndGlazingClear && evidence.ExteriorRestored &&
                (!evidence.AirframeRequested || (evidence.FuselageRetained > 0 && evidence.MainWingsRetained > 0)) &&
                (windowFrame.Length == 0 || evidence.WindowFrameDrawn == windowFrame.Length) &&
                (!overlayExpected || evidence.OverlayRendered);
            return true;
        }

        private void SetWindowFrameVisible(bool visible)
        {
            foreach (var renderer in windowFrame)
                if (renderer != null) renderer.forceRenderingOff = !visible;
        }

        private bool Restore()
        {
            if (activeCamera != null) SetWindowFrameVisible(false);
            foreach (var renderer in muted)
                if (renderer != null) renderer.forceRenderingOff = false;
            bool restored = muted.All(renderer => renderer == null || !renderer.forceRenderingOff) &&
                windowFrame.All(renderer => renderer == null || renderer.forceRenderingOff);
            if (restoreNearClip && activeCamera != null)
            {
                activeCamera.nearClipPlane = previousNearClip;
                restored &= Mathf.Approximately(activeCamera.nearClipPlane, previousNearClip);
            }
            restoreNearClip = false;
            muted.Clear();
            activeCamera = null;
            return restored;
        }

        private void BeforeSrp(ScriptableRenderContext context, Camera camera) => Begin(camera);
        private void AfterSrp(ScriptableRenderContext context, Camera camera) => End(camera);
    }
}
