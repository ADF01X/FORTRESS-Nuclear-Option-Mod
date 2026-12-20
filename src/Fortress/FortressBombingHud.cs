using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using NuclearOption.Networking;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace DFB.Fortress
{
    internal static class FortressBombingHud
    {
        private const float RefreshSeconds = .15f, CoastAfterSeconds = 12f, CoastStepSeconds = .08f;
        private const float NearTraceSeconds = .16f, CoastTraceDistanceSquared = 48f * 48f;
        private const float ForecastLimitSeconds = 720f;
        private const int MaximumIntegrationSteps = 12000, MaximumSurfaceQueries = 640;
        private static readonly AccessTools.FieldRef<WeaponStation, int> NextWeapon =
            AccessTools.FieldRefAccess<WeaponStation, int>("weaponIndex");
        private static readonly AccessTools.FieldRef<HUDBombingState, WeaponStation> DisplayStation =
            AccessTools.FieldRefAccess<HUDBombingState, WeaponStation>("weaponStation");
        private static readonly AccessTools.FieldRef<HUDBombingState, GlobalPosition> DisplayTarget =
            AccessTools.FieldRefAccess<HUDBombingState, GlobalPosition>("averageTargetPosition");
        private static readonly ConditionalWeakTable<HUDBombingState, CcrpSolution> Ccrp =
            new ConditionalWeakTable<HUDBombingState, CcrpSolution>();

        internal readonly struct Release
        {
            internal readonly GlobalPosition Position;
            internal readonly Vector3 Velocity;
            internal readonly float Delay;

            internal Release(GlobalPosition position, Vector3 velocity, float delay)
            { Position = position; Velocity = velocity; Delay = delay; }
        }

        private readonly struct Impact
        {
            internal readonly GlobalPosition Position;
            internal readonly float Seconds;

            internal Impact(GlobalPosition position, float seconds)
            { Position = position; Seconds = seconds; }
        }

        private sealed class CcrpSolution
        {
            internal MountedMissile Mount;
            internal float SolveTime = -1f, Floor;
            internal Vector3 Travel;
            internal bool Available, Active;
            internal float FlightTime, Countdown;
        }

        private struct PipperState
        {
            internal bool Restore;
            internal GlobalPosition Impact;
        }

        internal static void Install(Harmony harmony)
        {
            HarmonyMethod Method(string name) => new HarmonyMethod(typeof(FortressBombingHud), name);
            harmony.Patch(AccessTools.Method(typeof(HUDBombingState), nameof(HUDBombingState.CCIPTrajectory)),
                prefix: Method(nameof(UpdateCcip)));
            harmony.Patch(AccessTools.Method(typeof(HUDBombingState), "UpdatePipperPosition"),
                prefix: Method(nameof(RemoveNativeDisplayLead)), finalizer: Method(nameof(RestoreImpactPoint)));
            harmony.Patch(AccessTools.Method(typeof(HUDBombingState), nameof(HUDBombingState.UpdateWeaponDisplay)),
                prefix: Method(nameof(GuardDisplayTransition)), transpiler: Method(nameof(UseRetardedCcrpSolution)));
        }

        internal static bool TryNextStore(Aircraft aircraft, WeaponStation station, out MountedMissile mount,
            out FortressBombDynamics settings)
        {
            mount = null;
            settings = null;
            if (aircraft == null || aircraft.disabled || aircraft.definition != AircraftRegistry.Definition || aircraft.rb == null ||
                station == null || station.Reloading || station.Ammo <= 0 || station.Weapons == null ||
                station.WeaponInfo?.weaponPrefab == null) return false;
            settings = station.WeaponInfo.weaponPrefab.GetComponent<FortressBombDynamics>();
            if (settings == null) return false;
            int index = NextWeapon(station);
            if (index < 0 || index >= station.Weapons.Count) return false;
            mount = station.Weapons[index] as MountedMissile;
            return mount != null && mount.gameObject.activeInHierarchy && mount.info == station.WeaponInfo && mount.GetAmmoLoaded() == 1 && mount.IsAttached();
        }

        private static bool GuardDisplayTransition(HUDBombingState __instance, Aircraft aircraft, WeaponStation ___weaponStation,
            Image ___ccipPipper, Image ___ccipLine, TMP_Text ___ccipFallTime, Image ___alignmentBar, TMP_Text ___dropCountdown,
            TMP_Text ___ccrpFallTime, Image ___ccrpCircle)
        {
            if (aircraft == null || aircraft.definition != AircraftRegistry.Definition) return true;
            if (!aircraft.disabled && aircraft.rb != null && aircraft.NetworkHQ != null && ___weaponStation?.WeaponInfo != null &&
                ___weaponStation == aircraft.weaponManager?.currentWeaponStation &&
                ___weaponStation.WeaponInfo.weaponPrefab != null &&
                (___weaponStation.WeaponInfo.weaponPrefab.GetComponent<FortressBombDynamics>() == null ||
                 TryNextStore(aircraft, ___weaponStation, out _, out _))) return true;
            if (Ccrp.TryGetValue(__instance, out var solution)) solution.Active = false;
            ___ccipPipper.enabled = ___ccipLine.enabled = ___ccipFallTime.enabled = false;
            ___dropCountdown.enabled = ___ccrpFallTime.enabled = ___ccrpCircle.enabled = false;
            ___alignmentBar.gameObject.SetActive(false);
            return false;
        }

        internal static Release PredictRailRelease(Rigidbody body, MountedMissile mount)
        {
            float delay = FortressBombDynamics.RailLength / FortressBombDynamics.RailSpeed;
            var rotation = body.angularVelocity;
            var turn = rotation.sqrMagnitude > .000001f
                ? Quaternion.AngleAxis(rotation.magnitude * delay * Mathf.Rad2Deg, rotation.normalized) : Quaternion.identity;
            var down = turn * -mount.transform.up;
            var offset = turn * (mount.transform.position - body.worldCenterOfMass) + down * FortressBombDynamics.RailLength;
            var launch = body.worldCenterOfMass + body.velocity * delay + offset;
            var velocity = body.GetPointVelocity(body.worldCenterOfMass + offset) + down * FortressBombDynamics.RailSpeed;
            return new Release(launch.ToGlobalPosition(), velocity, delay);
        }

        private static bool UpdateCcip(Aircraft aircraft, WeaponStation ___weaponStation, ref float ___lastCCIPCheck,
            ref GlobalPosition ___ccipImpactPoint, Image ___ccipPipper, Image ___ccipLine, TMP_Text ___ccipFallTime)
        {
            if (!GameManager.IsLocalAircraft(aircraft) || !TryNextStore(aircraft, ___weaponStation, out var mount, out var settings)) return true;
            if (Time.timeSinceLevelLoad - ___lastCCIPCheck < RefreshSeconds) return false;
            ___lastCCIPCheck = Time.timeSinceLevelLoad;
            var release = PredictRailRelease(aircraft.rb, mount);
            bool found = PredictImpact(aircraft, settings, release, null, out var impact);
            ___ccipPipper.enabled = ___ccipLine.enabled = ___ccipFallTime.enabled = found;
            if (found)
            {
                ___ccipImpactPoint = impact.Position;
                ___ccipFallTime.text = $"ToF {impact.Seconds:F1}";
            }
            return false;
        }

        private static void RemoveNativeDisplayLead(Aircraft aircraft, WeaponStation ___weaponStation,
            ref GlobalPosition ___ccipImpactPoint, ref Vector3 ___ccipImpactPointSmoothed, Image ___ccipPipper, out PipperState __state)
        {
            __state = default;
            if (!___ccipPipper.enabled || !GameManager.IsLocalAircraft(aircraft) || !TryNextStore(aircraft, ___weaponStation, out _, out _)) return;
            __state = new PipperState { Restore = true, Impact = ___ccipImpactPoint };
            // The native display adds 0.3 seconds of forward lead to its old predictor.
            ___ccipImpactPointSmoothed = ___ccipImpactPoint.AsVector3();
            ___ccipImpactPoint -= aircraft.rb.velocity * .3f;
        }

        private static void RestoreImpactPoint(ref GlobalPosition ___ccipImpactPoint, PipperState __state)
        {
            if (__state.Restore) ___ccipImpactPoint = __state.Impact;
        }

        private static void PrepareCcrp(HUDBombingState display, Aircraft aircraft, List<Unit> targets)
        {
            if (!GameManager.IsLocalAircraft(aircraft) || !TryNextStore(aircraft, DisplayStation(display), out var mount, out var settings) || targets.Count == 0)
            {
                if (Ccrp.TryGetValue(display, out var old)) old.Active = false;
                return;
            }
            var solution = Ccrp.GetOrCreateValue(display);
            solution.Active = false;
            var target = DisplayTarget(display);
            var own = aircraft.GlobalPosition();
            var track = Vector3.ProjectOnPlane(aircraft.rb.velocity, Vector3.up);
            var forward = aircraft.transform.forward;
            var camera = SceneSingleton<CameraStateManager>.i?.mainCamera;
            if (target.y >= own.y || track.sqrMagnitude < 1f || forward.y <= -.01f || camera == null ||
                Vector3.Dot(camera.transform.forward, forward) <= 0f ||
                Vector3.Dot(Vector3.ProjectOnPlane(target - own, Vector3.up), forward) <= .5f ||
                !targets.Exists(unit => unit != null && !unit.disabled && aircraft.NetworkHQ.TryGetKnownPosition(unit, out _))) return;
            float floor = target.y;
            float now = Time.timeSinceLevelLoad;
            if (now - solution.SolveTime >= RefreshSeconds)
            {
                solution.Mount = mount;
                solution.Floor = floor;
                solution.SolveTime = now;
                solution.Available = PredictImpact(aircraft, settings, PredictRailRelease(aircraft.rb, mount), floor, out var impact);
                if (solution.Available)
                {
                    solution.Travel = Vector3.ProjectOnPlane(impact.Position - own, Vector3.up);
                    solution.FlightTime = impact.Seconds;
                }
            }
            if (!solution.Available || solution.Mount != mount || Mathf.Abs(solution.Floor - floor) > 15f) return;
            var direction = track.normalized;
            var crossTrackDrift = Vector3.ProjectOnPlane(solution.Travel, direction);
            var corrected = target - crossTrackDrift;
            if (Vector3.Dot(Vector3.ProjectOnPlane(corrected - own, Vector3.up), forward) <= .5f) return;
            DisplayTarget(display) = corrected;
            solution.Countdown = Vector3.Dot(target - own - solution.Travel, direction) / track.magnitude;
            solution.Active = true;
        }

        private static float CcrpArrivalTime(float nativeHeight, float nativeVelocity, HUDBombingState display) =>
            Ccrp.TryGetValue(display, out var solution) && solution.Active ? solution.FlightTime : Kinematics.FallTime(nativeHeight, nativeVelocity);

        private static float CcrpReleaseTime(float nativeTime, HUDBombingState display) =>
            Ccrp.TryGetValue(display, out var solution) && solution.Active ? solution.Countdown : nativeTime;

        private static IEnumerable<CodeInstruction> UseRetardedCcrpSolution(IEnumerable<CodeInstruction> instructions)
        {
            var fall = typeof(Kinematics).GetMethod(nameof(Kinematics.FallTime));
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
            var target = typeof(HUDBombingState).GetField("averageTargetPosition", hidden);
            var countdown = typeof(HUDBombingState).GetField("dropTime", hidden);
            MethodInfo Hook(string name) => typeof(FortressBombingHud).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
            var prepare = Hook(nameof(PrepareCcrp));
            var arrival = Hook(nameof(CcrpArrivalTime));
            var correctedCountdown = Hook(nameof(CcrpReleaseTime));
            var body = instructions.ToArray();
            bool Store(CodeInstruction instruction, FieldInfo field) => instruction.opcode == OpCodes.Stfld && Equals(instruction.operand, field);
            if (body.Count(instruction => Store(instruction, target)) != 2 || body.Count(instruction => instruction.Calls(fall)) != 1 ||
                body.Count(instruction => Store(instruction, countdown)) != 2)
            {
                Plugin.Log.LogWarning("Fortress CCRP detected unexpected native HUD instructions.");
                foreach (var instruction in body) yield return instruction;
                yield break;
            }
            int targetWrites = 0, timeWrites = 0;
            foreach (var instruction in body)
            {
                if (instruction.Calls(fall))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction).MoveBlocksFrom(instruction);
                    instruction.operand = arrival;
                }
                if (Store(instruction, countdown) && ++timeWrites == 1)
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction).MoveBlocksFrom(instruction);
                    yield return new CodeInstruction(OpCodes.Call, correctedCountdown);
                }
                yield return instruction;
                if (Store(instruction, target) && ++targetWrites == 2)
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Ldarg_1);
                    yield return new CodeInstruction(OpCodes.Ldarg_2);
                    yield return new CodeInstruction(OpCodes.Call, prepare);
                }
            }
        }

        private static bool PredictImpact(Aircraft owner, FortressBombDynamics settings, Release release, float? floor, out Impact impact)
        {
            impact = default;
            var level = NetworkSceneSingleton<LevelInfo>.i;
            var densityCurve = GameAssets.i.airDensityAltitude;
            var gravity = Physics.gravity;
            float gravityMagnitude = gravity.magnitude;
            float nativeStep = Time.fixedDeltaTime;
            if (level == null || densityCurve == null || nativeStep <= 0f) return false;
            nativeStep = Mathf.Min(nativeStep, CoastStepSeconds);
            var position = release.Position;
            var velocity = release.Velocity;
            var startTrace = position;
            float elapsed = 0f, atmosphereAt = 0f, lastTraceTime = 0f, density = 0f;
            int surfaceQueries = 0;
            var wind = level.GetWind();
            bool gusts = level.GetTurbulence() > 0f;
            for (int tick = 0; tick < MaximumIntegrationSteps && elapsed < ForecastLimitSeconds; tick++)
            {
                bool coast = elapsed >= CoastAfterSeconds;
                float step = coast ? CoastStepSeconds : nativeStep;
                if (elapsed >= atmosphereAt)
                {
                    density = densityCurve.Evaluate(position.y * .001f);
                    // LevelInfo advances its Perlin wind offset by 10 m/s on each axis.
                    if (gusts) wind = level.GetWind(position + Vector3.one * (10f * (elapsed + release.Delay)));
                    atmosphereAt = elapsed + (coast ? .16f : .08f) - .0001f;
                }
                var acceleration = gravity + FortressBombDynamics.DragAcceleration(velocity, wind, density,
                    gravityMagnitude, settings.ConfiguredTerminalSpeed);
                velocity += acceleration * step;
                var previous = position;
                // A coast step covers several native semi-implicit physics positions.
                position += (velocity - acceleration * (.5f * (step - nativeStep))) * step;
                elapsed += step;
                if (floor.HasValue)
                {
                    if (position.y > floor.Value) continue;
                    float fraction = DownwardFraction(previous.y, position.y, floor.Value);
                    impact = MakeImpact(previous, position, elapsed - step, elapsed, fraction, release.Delay);
                    return true;
                }
                bool needsTrace = coast ? (position - startTrace).sqrMagnitude >= CoastTraceDistanceSquared
                    : elapsed - lastTraceTime >= NearTraceSeconds - .0001f;
                if (!needsTrace && position.y > 0f) continue;
                if (++surfaceQueries > MaximumSurfaceQueries) return false;
                if (SurfaceCrossing(owner, startTrace, position, out float hitFraction))
                {
                    impact = MakeImpact(startTrace, position, lastTraceTime, elapsed, hitFraction, release.Delay);
                    return true;
                }
                startTrace = position;
                lastTraceTime = elapsed;
            }
            return false;
        }

        private static bool SurfaceCrossing(Aircraft owner, GlobalPosition from, GlobalPosition to, out float fraction)
        {
            var start = from.ToLocalPosition();
            var end = to.ToLocalPosition();
            bool floor = to.y <= 0f;
            fraction = floor ? DownwardFraction(from.y, to.y, 0f) : 1f;
            int layers = ~(int)PhysicsLayers.ExclusionZonesMask;
            bool found = Physics.Linecast(start, end, out var hit, layers);
            if (!FortressGunCollision.FilterOwnCollision(owner, found, start, end, ref hit, layers)) return floor;
            float length = (end - start).magnitude;
            if (length > .0001f) fraction = Mathf.Min(fraction, hit.distance / length);
            return true;
        }

        private static Impact MakeImpact(GlobalPosition from, GlobalPosition to, float start, float end, float fraction,
            float delay) => new Impact(from + (to - from) * fraction, delay + Mathf.Lerp(start, end, fraction));

        private static float DownwardFraction(float from, float to, float level) => from <= level ? 0f :
            Mathf.Clamp01((from - level) / Mathf.Max(from - to, .000001f));
    }
}
