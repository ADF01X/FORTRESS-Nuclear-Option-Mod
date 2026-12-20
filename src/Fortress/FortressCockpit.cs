using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    // Bind visual anchors without relocating the donor physics AeroPart.
    public sealed class FortressCockpit : MonoBehaviour
    {
        private const float EntryFov = 56f;
        private const float EntryDownLook = 2f;
        private static readonly FieldInfo DismountedPilot = AccessTools.Field(typeof(EjectionSeat), "pilotDismounted");
        private readonly Dictionary<int, (PilotDismounted pilot, float error, bool hatchOpen)> railObservations =
            new Dictionary<int, (PilotDismounted, float, bool)>();
        internal static bool NativeEjectionSetupHooked { get; private set; }
        [SerializeField] private Aircraft owner;
        [SerializeField] private Transform[] exits;
        [SerializeField] private Transform eye, crewSeat, hatch;
        [SerializeField] private Vector3 authoredEye, framedEye;
        [SerializeField] private Quaternion hatchClosed;
        [SerializeField] private Vector3 hatchAxis;
        internal static void Configure(Aircraft aircraft, Transform[] nodes)
        {
            var eye = nodes.FirstOrDefault(t => t.name == "Cockpit_View_00");
            if (eye == null) return;
            var exits = nodes.Where(t => t.name.StartsWith("Cockpit_Eject_Origin_", StringComparison.Ordinal)).ToArray();
            var seats = nodes.Where(t => t.name.StartsWith("Cockpit_Crew_Seat_", StringComparison.Ordinal)).ToArray();
            var views = nodes.Where(t => t.name.StartsWith("Cockpit_View_", StringComparison.Ordinal)).ToArray();
            if (exits.Length != 1 || seats.Length != 1 || views.Length != 1 ||
                new[] { eye, seats[0], exits[0] }.Any(anchor => Mathf.Abs(aircraft.transform.InverseTransformPoint(anchor.position).x) > .001f))
                throw new InvalidOperationException("Fortress requires one centered seat, eye and ejection origin.");
            ConfigureNativePilot(aircraft, exits[0]);
            aircraft.cockpitViewPoint = eye;
            var cabin = aircraft.gameObject.AddComponent<FortressCockpit>();
            cabin.owner = aircraft;
            cabin.eye = eye;
            cabin.crewSeat = seats[0];
            cabin.authoredEye = eye.localPosition;
            var eyeInAircraft = aircraft.transform.InverseTransformPoint(eye.position);
            eyeInAircraft.y += .06f;
            eyeInAircraft.z += .30f;
            cabin.framedEye = eye.parent.InverseTransformPoint(aircraft.transform.TransformPoint(eyeInAircraft));
            cabin.exits = exits;
            cabin.hatch = nodes.FirstOrDefault(t => t.name == "Cockpit_Ejection_Hatch");
            if (cabin.hatch != null)
            {
                cabin.hatchClosed = cabin.hatch.localRotation;
                cabin.hatchAxis = AircraftRegistry.Model.Nodes.First(n => n.Name == cabin.hatch.name).Axis;
            }
            // Darkreach's detachable whole cockpit is incompatible with this fixed
            // recessed cabin. Only this owned prototype component is removed.
            var capsule = aircraft.cockpit.GetComponent<EscapeCapsule>();
            if (capsule != null) UnityEngine.Object.DestroyImmediate(capsule);
            FortressOptical.Configure(aircraft, nodes);
            FortressCockpitDisplays.Configure(aircraft, nodes);
        }

        private static void ConfigureNativePilot(Aircraft aircraft, Transform origin)
        {
            if (aircraft.gameObject.activeInHierarchy || aircraft.pilots == null || aircraft.pilots.Length != 2 ||
                aircraft.pilots[0] == null || aircraft.pilots[1] == null)
                throw new InvalidOperationException("The Fortress prototype requires the inactive Darkreach crew template.");

            var lead = aircraft.pilots[0];
            var unused = aircraft.pilots[1];
            if (lead.transform.parent != unused.transform.parent || unused.name != "WSO" ||
                !unused.transform.IsChildOf(aircraft.transform) || unused.GetComponentInChildren<UnitPart>(true) != null ||
                !lead.HasEjectionSeat())
                throw new InvalidOperationException("The Darkreach crew template no longer has its separate WSO branch and pilot seat.");

            unused.gameObject.SetActive(false);
            UnityEngine.Object.DestroyImmediate(unused);
            aircraft.pilots = new[] { lead };
            lead.transform.SetPositionAndRotation(origin.position, aircraft.transform.rotation);
            if (aircraft.GetComponentsInChildren<Pilot>(true).Length != 1)
                throw new InvalidOperationException("The Fortress prototype still contains more than one native Pilot component.");
            Plugin.Log.LogInfo("Fortress cockpit uses one native pilot at the centered modeled seat and ejection rail.");
        }
        private void LateUpdate()
        {
            // Keep the fixed camera eye interpolated between physics ticks.
            if (owner != null && owner.LocalSim && owner.rb != null && owner.rb.interpolation != RigidbodyInterpolation.Interpolate)
                owner.rb.interpolation = RigidbodyInterpolation.Interpolate;
        }
        internal static bool IsCabinView(CameraStateManager camera, Aircraft aircraft) =>
            camera != null && aircraft != null && camera.followingUnit == aircraft &&
            camera.currentState == camera.cockpitState && !aircraft.HasEjected();

        private static bool UsesHeadTracking =>
            PlayerSettings.useTrackIR && PlayerSettings.headTrackerType != HeadTrackerType.None;

        internal bool IsConfiguredEye(Transform anchor) => anchor == eye && eye != null &&
            (eye.localPosition - (UsesHeadTracking ? authoredEye : framedEye)).sqrMagnitude < .000001f;

        internal Vector3 EyeOffsetInAircraft() => owner.transform.InverseTransformVector(
            eye.parent.TransformVector(eye.localPosition - authoredEye));

        internal bool TryGetCenteredCrew(out Vector3 lateralOffsets, out float nativeOriginError)
        {
            lateralOffsets = Vector3.zero;
            nativeOriginError = float.PositiveInfinity;
            if (owner == null || eye == null || crewSeat == null || exits == null || exits.Length != 1 || exits[0] == null ||
                owner.pilots.Length != 1 || owner.pilots[0] == null || !owner.pilots[0].isActiveAndEnabled ||
                !owner.pilots[0].HasEjectionSeat()) return false;

            lateralOffsets = new Vector3(owner.transform.InverseTransformPoint(crewSeat.position).x,
                owner.transform.InverseTransformPoint(eye.position).x, owner.transform.InverseTransformPoint(exits[0].position).x);
            nativeOriginError = Vector3.Distance(owner.pilots[0].transform.position, exits[0].position);
            return Mathf.Max(Mathf.Abs(lateralOffsets.x), Mathf.Abs(lateralOffsets.y), Mathf.Abs(lateralOffsets.z)) <= .002f &&
                nativeOriginError <= .01f;
        }

        private void OpenRoof()
        {
            if (hatch != null) hatch.localRotation = hatchClosed * Quaternion.AngleAxis(110f, hatchAxis);
        }

        internal static void InstallEjection(Harmony harmony)
        {
            var type = typeof(FortressCockpit);
            var setup = AccessTools.DeclaredMethod(typeof(PilotDismounted), "Setup")
                ?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
            var moveNext = setup == null ? null : AccessTools.DeclaredMethod(setup, "MoveNext");
            harmony.Patch(AccessTools.Method(typeof(Aircraft), nameof(Aircraft.SpawnEjectingPilot)),
                prefix: new HarmonyMethod(type, nameof(BeforeEject)), finalizer: new HarmonyMethod(type, nameof(RestoreEjectPose)));
            try
            {
                if (moveNext == null)
                    throw new InvalidOperationException("The native ejection setup state machine is unavailable.");
                harmony.Patch(moveNext, transpiler: new HarmonyMethod(type, nameof(KeepAuthoredEjectionPose)));
                harmony.Patch(AccessTools.Method(typeof(PilotDismounted), "FindDismountSpot"),
                    prefix: new HarmonyMethod(type, nameof(FindCabinDismountSpot)));
                harmony.Patch(AccessTools.Method(typeof(EjectionSeat), nameof(EjectionSeat.Fire)),
                    prefix: new HarmonyMethod(type, nameof(ObserveRailOrigin)));
                NativeEjectionSetupHooked = true;
            }
            catch (Exception error)
            {
                Plugin.Log.LogWarning("Fortress ejection anchor hooks unavailable: " + error.Message);
            }
        }

        internal bool TryGetEjectionAnchor(int pilotNumber, out Transform origin)
        {
            origin = exits != null && (uint)pilotNumber < exits.Length ? exits[pilotNumber] : null;
            return origin != null;
        }

        internal bool TryGetRailObservation(int pilotNumber, out PilotDismounted pilot, out float error, out bool hatchOpen)
        {
            railObservations.TryGetValue(pilotNumber, out var observation);
            (pilot, error, hatchOpen) = observation;
            return pilot != null;
        }

        private static Transform AirborneSeatAnchor(Transform nativePilot, out Aircraft aircraft)
        {
            aircraft = null;
            if (!nativePilot.TryGetComponent<Pilot>(out var pilot) || !pilot.HasEjectionSeat()) return null;
            aircraft = pilot.aircraft;
            if (aircraft == null || aircraft.speed < 10f || !aircraft.TryGetComponent<FortressCockpit>(out var cabin) ||
                !cabin.TryGetEjectionAnchor(Array.IndexOf(aircraft.pilots, pilot), out var origin)) return null;
            cabin.OpenRoof();
            return origin;
        }

        private static Vector3 AuthoredPilotPosition(Transform nativePilot)
        {
            var origin = AirborneSeatAnchor(nativePilot, out _);
            return origin != null ? origin.position : nativePilot.position;
        }

        private static Quaternion AuthoredPilotRotation(Transform nativePilot)
        {
            var origin = AirborneSeatAnchor(nativePilot, out var aircraft);
            return origin != null ? aircraft.transform.rotation : nativePilot.rotation;
        }

        internal static IEnumerable<CodeInstruction> KeepAuthoredEjectionPose(IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod)
        {
            var position = AccessTools.PropertyGetter(typeof(Transform), nameof(Transform.position));
            var rotation = AccessTools.PropertyGetter(typeof(Transform), nameof(Transform.rotation));
            var transform = AccessTools.PropertyGetter(typeof(Component), nameof(Component.transform));
            var authoredPosition = AccessTools.DeclaredMethod(typeof(FortressCockpit), nameof(AuthoredPilotPosition));
            var authoredRotation = AccessTools.DeclaredMethod(typeof(FortressCockpit), nameof(AuthoredPilotRotation));
            var pilotLocals = __originalMethod.GetMethodBody().LocalVariables
                .Where(local => local.LocalType == typeof(Pilot)).Select(local => local.LocalIndex).ToHashSet();
            var result = instructions.ToArray();
            int positions = 0, rotations = 0;
            for (int i = 2; i < result.Length; i++)
            {
                // The updated dismount code also reads the dismounted body's position.
                // Only the original seated pilot's transform supplies the authored launch pose.
                if (!result[i - 1].Calls(transform) || !pilotLocals.Contains(LoadedLocal(result[i - 2]))) continue;
                var instruction = result[i];
                if (instruction.Calls(position))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = authoredPosition;
                    positions++;
                }
                else if (instruction.Calls(rotation))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = authoredRotation;
                    rotations++;
                }
            }
            if (positions == 0 || rotations == 0)
                throw new InvalidOperationException($"Native ejection pose reads changed (positions={positions}, rotations={rotations}).");
            return result;
        }

        private static int LoadedLocal(CodeInstruction instruction)
        {
            if (instruction.opcode == OpCodes.Ldloc_0) return 0;
            if (instruction.opcode == OpCodes.Ldloc_1) return 1;
            if (instruction.opcode == OpCodes.Ldloc_2) return 2;
            if (instruction.opcode == OpCodes.Ldloc_3) return 3;
            if (instruction.opcode != OpCodes.Ldloc && instruction.opcode != OpCodes.Ldloc_S) return -1;
            return instruction.operand switch
            {
                LocalVariableInfo local => local.LocalIndex,
                byte index => index,
                short index => index,
                int index => index,
                _ => -1
            };
        }

        private static bool FindCabinDismountSpot(PilotDismounted __instance, Aircraft aircraft, ref Vector3 __result)
        {
            if (!aircraft.TryGetComponent<FortressCockpit>(out var cabin) ||
                !cabin.TryGetEjectionAnchor(__instance.pilotNumber.Index, out var origin)) return true;

            int side = aircraft.pilots[__instance.pilotNumber.Index].exitDirection == Pilot.ExitDirection.Left ? -1 : 1;
            var right = aircraft.transform.right;
            for (int step = 1; step < 10; step++, side = -side)
            {
                __result = origin.position + right * ((step + 1) * side);
                if (!Physics.Linecast(__result + Vector3.up * 10f, __result, ~(int)PhysicsLayers.ExclusionZonesMask))
                    break;
            }
            return false;
        }

        private static void ObserveRailOrigin(EjectionSeat __instance, UnitPart unitPart)
        {
            if (unitPart?.parentUnit is not Aircraft aircraft || !aircraft.IsServer ||
                !aircraft.TryGetComponent<FortressCockpit>(out var cabin) ||
                DismountedPilot?.GetValue(__instance) is not PilotDismounted pilot ||
                !cabin.TryGetEjectionAnchor(pilot.pilotNumber.Index, out var origin)) return;

            float error = Vector3.Distance(pilot.transform.position, origin.position);
            bool hatchOpen = cabin.hatch != null && Quaternion.Angle(cabin.hatch.localRotation, cabin.hatchClosed) > 90f;
            cabin.railObservations[pilot.pilotNumber.Index] = (pilot, error, hatchOpen);
            Plugin.Log.LogInfo($"Fortress ejection rail: {(error <= .01f && hatchOpen ? "PASS_AUTHORED_CABIN_ORIGIN" : "unexpected native pose")};" +
                $"seat={pilot.pilotNumber};position_error_m={error:F4};hatch_open={hatchOpen}");
        }

        internal struct EjectPose
        {
            internal Transform Pilot;
            internal Vector3 Position;
            internal Quaternion Rotation;
        }
        internal static void BeforeEject(Aircraft __instance, PilotIndex pilotNumber, out EjectPose __state)
        {
            __state = default;
            var cabin = __instance.GetComponent<FortressCockpit>();
            if (cabin == null || cabin.exits == null || !pilotNumber.InRange(cabin.exits.Length) ||
                !pilotNumber.InRange(__instance.pilots.Length)) return;
            cabin.OpenRoof(); // Also guarantees a clear hatch if a low frame rate skipped animation.
            int index = pilotNumber.Index;
            var pilot = __instance.pilots[index].transform;
            __state = new EjectPose { Pilot = pilot, Position = pilot.position, Rotation = pilot.rotation };
            pilot.SetPositionAndRotation(cabin.exits[index].position, __instance.transform.rotation);
        }
        internal static Exception RestoreEjectPose(Exception __exception, EjectPose __state)
        {
            if (__state.Pilot != null) __state.Pilot.SetPositionAndRotation(__state.Position, __state.Rotation);
            return __exception;
        }
        internal static void EnterView(CameraStateManager cam)
        {
            var cabin = cam.followingUnit != null ? cam.followingUnit.GetComponent<FortressCockpit>() : null;
            if (cabin != null && cabin.eye != null)
            {
                bool tracked = UsesHeadTracking;
                cabin.eye.localPosition = tracked ? cabin.authoredEye : cabin.framedEye;
                cam.cameraPivot.localRotation = Quaternion.Euler(tracked ? 0f : EntryDownLook, 0f, 0f);
                float aspect = Mathf.Max(.8f, cam.mainCamera.aspect);
                float fov = Mathf.Max(EntryFov,
                    2f * Mathf.Atan(Mathf.Tan(EntryFov * .5f * Mathf.Deg2Rad) * 1.6f / aspect) * Mathf.Rad2Deg);
                cam.SetDesiredFoV(fov, fov);
                cam.cockpitCamRender.fieldOfView = fov;
            }
        }
        internal static float DownLookLimit()
        {
            var cam = SceneSingleton<CameraStateManager>.i;
            return cam != null && cam.followingUnit != null && cam.followingUnit.GetComponent<FortressCockpit>() != null ? 88f : 65f;
        }
        private static void PlaceCockpitPivot(Transform pivot, Vector3 nativePosition)
        {
            var camera = SceneSingleton<CameraStateManager>.i;
            var aircraft = camera?.followingUnit as Aircraft;
            if (IsCabinView(camera, aircraft) && pivot == camera.cameraPivot &&
                aircraft.cockpitViewPoint != null && aircraft.GetComponent<FortressCockpit>() != null)
            {
                // Keep the settled eye steady while the native look controls rotate the view.
                pivot.position = aircraft.cockpitViewPoint.position;
                return;
            }
            pivot.position = nativePosition;
        }
        internal static IEnumerable<CodeInstruction> AllowDownwardObservation(IEnumerable<CodeInstruction> instructions)
        {
            var positionSetter = AccessTools.PropertySetter(typeof(Transform), nameof(Transform.position));
            var setPivot = AccessTools.Method(typeof(FortressCockpit), nameof(PlaceCockpitPivot));
            foreach (var instruction in instructions)
            {
                if (instruction.opcode == OpCodes.Ldc_R4 && instruction.operand is float value && value == 65f)
                { instruction.opcode = OpCodes.Call; instruction.operand = AccessTools.Method(typeof(FortressCockpit), nameof(DownLookLimit)); }
                else if (instruction.Calls(positionSetter))
                { instruction.opcode = OpCodes.Call; instruction.operand = setPivot; }
                yield return instruction;
            }
        }
    }
}
