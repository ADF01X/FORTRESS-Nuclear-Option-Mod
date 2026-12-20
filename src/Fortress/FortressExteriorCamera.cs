using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class FortressExteriorCamera
    {
        private const string Section = "Exterior camera";
        private const float DefaultOrbitMeters = 137f;
        private const float DefaultChaseMeters = 116f;
        private const float ScreenFill = .87f;
        private const float ChaseElevationSine = .14f;

        private static ConfigEntry<bool> enabled;
        private static ConfigEntry<bool> keepManualLook;
        private static ConfigEntry<float> orbitMeters;
        private static ConfigEntry<float> chaseMeters;
        private static EntryFixture runwayEntry;

        private sealed class EntryFixture
        {
            internal CameraStateManager Camera;
            internal CameraBaseState State;
            internal Aircraft Aircraft;
            internal bool Applied;
        }

        internal static void Install(Harmony harmony, ConfigFile config)
        {
            enabled = config.Bind(Section, "Enabled", true,
                "Initialize wider exterior framing for the local Fortress. Stock camera controls remain available.");
            keepManualLook = config.Bind(Section, "KeepManualLook", true,
                "Keep the local Fortress exterior view at its manually selected angle until moved or explicitly centered.");
            orbitMeters = config.Bind(Section, "OrbitDistanceMeters", DefaultOrbitMeters,
                new ConfigDescription("Normal initial distance for orbit view. Narrow FOVs can require more distance.",
                    new AcceptableValueRange<float>(102f, 400f)));
            chaseMeters = config.Bind(Section, "ChaseDistanceMeters", DefaultChaseMeters,
                new ConfigDescription("Normal initial distance for aft chase view. Narrow FOVs can require more distance.",
                    new AcceptableValueRange<float>(90f, 400f)));

            TryPatchEntry(harmony, typeof(CameraOrbitState), nameof(EnterOrbit),
                ("viewDistAdjust", typeof(float)));
            TryPatchEntry(harmony, typeof(CameraChaseState), nameof(EnterChase),
                ("posVector", typeof(Vector3)), ("targetVector", typeof(Vector3)));
            var orbitMotion = AccessTools.Method(typeof(CameraOrbitState), "CameraMotion");
            var chaseInput = AccessTools.Method(typeof(CameraChaseState), nameof(CameraChaseState.CheckInput));
            if (orbitMotion != null && AccessTools.Field(typeof(CameraOrbitState), "followVector")?.FieldType == typeof(Vector3))
                harmony.Patch(orbitMotion, transpiler: new HarmonyMethod(typeof(FortressExteriorCamera), nameof(KeepOrbitBearing)));
            if (chaseInput != null && AccessTools.Field(typeof(CameraChaseState), "cameraCustomRotation")?.FieldType == typeof(Quaternion))
                harmony.Patch(chaseInput, postfix: new HarmonyMethod(typeof(FortressExteriorCamera), nameof(KeepChaseLook)));
        }

        private static IEnumerable<CodeInstruction> KeepOrbitBearing(IEnumerable<CodeInstruction> instructions)
        {
            var reference = AccessTools.Field(typeof(CameraOrbitState), "followVector");
            var choose = AccessTools.Method(typeof(FortressExteriorCamera), nameof(ChooseOrbitBearing));
            foreach (var instruction in instructions)
            {
                if (instruction.StoresField(reference))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_1).MoveLabelsFrom(instruction);
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Ldfld, reference);
                    yield return new CodeInstruction(OpCodes.Call, choose);
                }
                yield return instruction;
            }
        }

        private static Vector3 ChooseOrbitBearing(Vector3 native, CameraStateManager cam, Vector3 held) =>
            keepManualLook.Value && TryGetOwner(cam, cam?.orbitState, out _) && held.sqrMagnitude > .001f
                ? held : native;

        private static void KeepChaseLook(CameraStateManager cam, ref Quaternion ___cameraCustomRotation)
        {
            if (!keepManualLook.Value || !TryGetOwner(cam, cam?.chaseState, out _) || !GameManager.flightControlsEnabled)
                return;
            if (GameManager.playerInput.GetButtonDown("Center"))
            {
                ___cameraCustomRotation = Quaternion.identity;
                return;
            }
            if (Cursor.visible) return;

            float pan = GameManager.playerInput.GetAxis("Pan View");
            float tilt = GameManager.playerInput.GetAxis("Tilt View");
            if (Mathf.Approximately(pan, 0f) && Mathf.Approximately(tilt, 0f)) return;
            float gain = Mathf.Min(cam.mainCamera.fieldOfView / 20f, 1f) * 90f *
                PlayerSettings.viewSensitivity * Time.unscaledDeltaTime;
            var angles = ___cameraCustomRotation.eulerAngles;
            float pitch = Mathf.DeltaAngle(0f, angles.x) + gain * tilt * (PlayerSettings.viewInvertPitch ? -1f : 1f);
            ___cameraCustomRotation = Quaternion.Euler(Mathf.Clamp(pitch, -89f, 89f), angles.y + gain * pan, 0f);
        }

        private static void TryPatchEntry(Harmony harmony, Type state, string postfix,
            params (string Name, Type FieldType)[] fields)
        {
            var method = AccessTools.Method(state, "EnterState", new[] { typeof(CameraStateManager) });
            if (method == null || Array.Exists(fields, field => AccessTools.Field(state, field.Name)?.FieldType != field.FieldType))
            {
                Plugin.Log.LogWarning($"Fortress exterior camera retained stock {state.Name}: game API changed.");
                return;
            }

            try
            {
                harmony.Patch(method, postfix: new HarmonyMethod(typeof(FortressExteriorCamera), postfix));
            }
            catch (Exception error)
            {
                Plugin.Log.LogWarning($"Fortress exterior camera retained stock {state.Name}: {error.Message}");
            }
        }

        private static bool TryGetOwner(CameraStateManager cam, CameraBaseState expected, out Aircraft owner)
        {
            owner = cam?.followingUnit as Aircraft;
            return enabled.Value && owner != null && cam.mainCamera != null && cam.currentState == expected &&
                   (GameManager.gameState == GameState.SinglePlayer || GameManager.gameState == GameState.Multiplayer) &&
                   AircraftRegistry.Definition != null && owner.definition == AircraftRegistry.Definition &&
                   (GameManager.IsLocalAircraft(owner) || IsRunwayFixture(cam, expected, owner)) &&
                   !owner.HasEjected() && owner.cockpit != null && !owner.cockpit.IsDetached();
        }

        private static bool IsRunwayFixture(CameraStateManager cam, CameraBaseState state, Aircraft aircraft) =>
            runwayEntry != null && runwayEntry.Camera == cam && runwayEntry.State == state && runwayEntry.Aircraft == aircraft;

        internal static float ObserveRunwayEntry(CameraStateManager cam, Aircraft aircraft, bool chase)
        {
            // Exercise the native state without transferring aircraft ownership
            // to an offline inspector. The fixture exists only during this call.
            if (!RunwayProbe.IsExteriorVerificationScene || cam == null || aircraft == null ||
                aircraft.definition != AircraftRegistry.Definition || runwayEntry != null)
                throw new InvalidOperationException("Exterior entry requires the isolated runway camera fixture.");

            CameraBaseState state = chase ? (CameraBaseState)cam.chaseState : cam.orbitState;
            if (chase && cam.followingUnit != aircraft)
                throw new InvalidOperationException("Chase entry must follow the settled Fortress fixture.");
            runwayEntry = new EntryFixture { Camera = cam, State = state, Aircraft = aircraft };
            try
            {
                if (chase) cam.SwitchState(state);
                else cam.SetFollowingUnit(aircraft);
                if (!runwayEntry.Applied || cam.currentState != state || cam.followingUnit != aircraft)
                    throw new InvalidOperationException("Native exterior entry did not initialize the Fortress camera.");

                if (chase)
                    return ((Vector3)AccessTools.Field(typeof(CameraChaseState), "posVector").GetValue(state)).magnitude;
                var zoom = (float)AccessTools.Field(typeof(CameraOrbitState), "viewDistAdjust").GetValue(state);
                return 2f * (1f + aircraft.maxRadius * (1f + zoom));
            }
            finally { runwayEntry = null; }
        }

        private static Vector2 ViewSlopes(CameraStateManager cam)
        {
            var fov = cam.desiredFOV > 0f ? cam.desiredFOV : PlayerSettings.defaultExternalFoV;
            var vertical = Mathf.Tan(.5f * Mathf.Clamp(fov, 20f, 120f) * Mathf.Deg2Rad) * ScreenFill;
            return new Vector2(vertical * Mathf.Max(cam.mainCamera.aspect, .4f), vertical);
        }

        private static void EnterOrbit(CameraStateManager cam, ref float ___viewDistAdjust)
        {
            if (!TryGetOwner(cam, cam?.orbitState, out var owner) || owner.maxRadius <= 0f) return;

            // Orbit keeps the horizon level while the airplane can roll. Use
            // its 100 m wing envelope plus headroom for the moving tip parts.
            var envelopeRadius = owner.definition.width * .525f;
            var slopes = ViewSlopes(cam);
            var limitingSlope = Mathf.Min(slopes.x, slopes.y);
            var framingDistance = envelopeRadius * Mathf.Sqrt(1f + limitingSlope * limitingSlope) / limitingSlope;
            var startDistance = Mathf.Max(orbitMeters.Value, framingDistance);

            // The native orbit distance is 2*(1+maxRadius*(1+viewDistAdjust)).
            // Initialize instead of clamping later input or touching maxRadius.
            ___viewDistAdjust = Mathf.Clamp((.5f * startDistance - 1f) / owner.maxRadius - 1f, 0f, 10f);
            if (IsRunwayFixture(cam, cam.orbitState, owner)) runwayEntry.Applied = true;
            Plugin.Log.LogInfo($"Fortress orbit entry distance: {2f * (1f + owner.maxRadius * (1f + ___viewDistAdjust)):F1} m");
        }

        private static void EnterChase(CameraStateManager cam, ref Vector3 ___posVector, ref Vector3 ___targetVector)
        {
            if (!TryGetOwner(cam, cam?.chaseState, out var owner)) return;

            // Chase rolls with the aircraft, so width and height can be fit
            // independently. Use the near depth of the airframe for padding.
            var cosine = Mathf.Sqrt(1f - ChaseElevationSine * ChaseElevationSine);
            var slopes = ViewSlopes(cam);
            var halfLength = owner.definition.length * .5f;
            var halfHeight = owner.definition.height * .5f;
            var halfDepth = halfLength * cosine + halfHeight * ChaseElevationSine;
            var verticalExtent = halfHeight * cosine + halfLength * ChaseElevationSine;
            var frameDistance = halfDepth + Mathf.Max(owner.definition.width * .5f / slopes.x, verticalExtent / slopes.y);
            var distance = Mathf.Max(chaseMeters.Value, frameDistance);
            ___posVector = new Vector3(0f, distance * ChaseElevationSine, -distance * cosine);
            ___targetVector = new Vector3(0f, -ChaseElevationSine, cosine);
            if (IsRunwayFixture(cam, cam.chaseState, owner)) runwayEntry.Applied = true;
            Plugin.Log.LogInfo($"Fortress chase entry distance: {distance:F1} m");
        }
    }
}
