using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class FortressAutomaticBattery
    {
        [ThreadStatic] private static Gun scopedAutomaticGun;
        internal static Action<Gun, Unit> ReviewTrigger;
        private static readonly MethodInfo NativeLinecast = AccessTools.Method(typeof(Physics), nameof(Physics.Linecast),
            new[] { typeof(Vector3), typeof(Vector3), typeof(RaycastHit).MakeByRefType(), typeof(int) });
        private static readonly FieldInfo HudHint = AccessTools.Field(typeof(HUDTurretState), "hintState");
        private static readonly MethodInfo HudUpdateHint = AccessTools.Method(typeof(HUDTurretState), "UpdateHint");
        private static readonly object HudOutOfRange = Enum.Parse(HudHint.FieldType, "OutOfRange");
        private static readonly object HudNeutral = Enum.Parse(HudHint.FieldType, "Neutral");
        private static readonly AccessTools.FieldRef<Turret, bool> Damaged = AccessTools.FieldRefAccess<Turret, bool>("disabled");
        private static readonly AccessTools.FieldRef<Turret, bool> Stowed = AccessTools.FieldRefAccess<Turret, bool>("stowed");
        private static readonly AccessTools.FieldRef<Turret, Transform> Elevation =
            AccessTools.FieldRefAccess<Turret, Transform>("elevationTransform");

        private struct PriorityState
        {
            internal float Original, Comparison, Weight;
            internal Unit PreviousTarget;
            internal WeaponStation PreviousStation;
            internal Gun Gun;
        }

        private struct TurretStep
        {
            internal Gun PreviousGun;
            internal float OriginalRange;
            internal bool RestoreRange;
        }

        internal static void Install(Harmony harmony)
        {
            var type = typeof(FortressAutomaticBattery);
            HarmonyMethod Patch(string method) => new HarmonyMethod(type, method);
            harmony.Patch(AccessTools.Method(typeof(Turret), "AssessTargetPriority"),
                prefix: Patch(nameof(CompareBankTarget)), postfix: Patch(nameof(AcceptBankTarget)));
            harmony.Patch(AccessTools.Method(typeof(Turret), nameof(Turret.SetTarget)),
                postfix: Patch(nameof(BindIndividualAimOrigin)));
            var bore = Patch(nameof(FilterSightLines));
            bore.priority = Priority.Last;
            bore.after = new[] { "local.aerialfleet.escorts" };
            harmony.Patch(AccessTools.Method(typeof(Turret), "FixedUpdate"),
                prefix: Patch(nameof(EnterAutomaticGun)), transpiler: bore, finalizer: Patch(nameof(LeaveAutomaticGun)));
            harmony.Patch(AccessTools.Method(typeof(Gun), nameof(Gun.Fire)), prefix: Patch(nameof(AllowValidatedAutomaticGun)));
            harmony.Patch(AccessTools.Method(typeof(HUDTurretState), nameof(HUDTurretState.UpdateWeaponDisplay)),
                postfix: Patch(nameof(ClearStaleOutOfRange)));
        }

        private static Gun GetFortressGun(Turret turret)
        {
            var owner = turret.GetAttachedUnit() as Aircraft;
            if (owner == null || owner.definition != AircraftRegistry.Definition) return null;
            return turret.GetWeapon() as Gun;
        }

        private static void BindIndividualAimOrigin(Turret __instance, AimSolver ___aimSolver)
        {
            if (!(GetFortressGun(__instance) is Gun gun) || ___aimSolver == null) return;
            var target = __instance.GetTarget();
            var station = __instance.GetWeaponStation();
            if (target != null && station?.WeaponInfo != null)
                ___aimSolver.SetTarget(__instance.GetAttachedUnit(), target,
                    gun.GetComponent<FortressGunGuard>()?.AimOrigin ?? gun.transform, gun.info);
        }

        private static bool CompareBankTarget(Turret __instance, Unit targetCandidate, bool ___manual,
            ref float priorityThreshold, out PriorityState __state)
        {
            __state = default;
            if (___manual || !(GetFortressGun(__instance) is Gun gun)) return true;
            var owner = __instance.GetAttachedUnit();
            if (targetCandidate == null || targetCandidate.disabled || targetCandidate.NetworkHQ == null ||
                targetCandidate.NetworkHQ == owner.NetworkHQ) return false;
            var orders = owner.GetComponent<FortressTurretOrders>();
            float range = orders?.RangeFor(gun) ?? NativeBattery.AutomaticRangeMeters;
            if (orders?.Allows(gun, targetCandidate) == false ||
                FastMath.OutOfRange(targetCandidate.GlobalPosition(), owner.GlobalPosition(), range))
                return false;

            var current = __instance.GetTarget();
            var bank = __instance.GetWeaponStation();
            int otherOnCandidate = 0, otherOnCurrent = 0;
            if (current != null && current != targetCandidate && bank != null)
            {
                foreach (var sibling in bank.Turrets)
                {
                    if (sibling == null || sibling == __instance || Damaged(sibling) || Stowed(sibling) ||
                        !(sibling.GetWeapon() is Gun other) || other.GetAmmoTotal() <= 0) continue;
                    var assignment = sibling.GetTarget();
                    if (assignment == targetCandidate) otherOnCandidate++;
                    else if (assignment == current) otherOnCurrent++;
                }
                if (otherOnCandidate > otherOnCurrent) return false;
            }

            float weight = 1f;
            if (gun.info.name == NativeBattery.NoseInfoKey || gun.info.name == NativeBattery.RearInfoKey)
            {
                if (targetCandidate is Missile missile && missile.targetID == owner.persistentID) weight = 5f;
                else if (targetCandidate is Aircraft && (targetCandidate.transform.position - __instance.transform.position).sqrMagnitude <
                    Mathf.Pow(range * .55f, 2f)) weight = 1.8f;
            }
            // Every new coverage tier still needs a positive native opportunity score.
            float comparison = otherOnCandidate < otherOnCurrent ? 0f : priorityThreshold / weight;
            __state = new PriorityState
            {
                Original = priorityThreshold, Comparison = comparison, Weight = weight,
                PreviousTarget = current, PreviousStation = bank, Gun = gun
            };
            priorityThreshold = comparison;
            return true;
        }

        private static void AcceptBankTarget(Turret __instance, ref Unit ___target, ref WeaponStation ___currentWeaponStation,
            ref float priorityThreshold, PriorityState __state)
        {
            if (__state.Gun == null) return;
            if (priorityThreshold > __state.Comparison && ___target != null && HasClearAim(__instance, __state.Gun, ___target))
            {
                priorityThreshold *= __state.Weight;
                return;
            }
            ___target = __state.PreviousTarget;
            ___currentWeaponStation = __state.PreviousStation;
            priorityThreshold = __state.Original;
        }

        internal static bool HasClearAim(Turret turret, Gun gun, Unit target)
        {
            var guard = gun.GetComponent<FortressGunGuard>();
            if (guard != null && guard.GeometryReady && !guard.CanAimWithoutObstruction(target.transform.position)) return false;
            var origin = Elevation(turret).position;
            var offset = target.transform.position - origin;
            // Match the native near-field test, using the proposed line of aim.
            float length = Mathf.Min(200f, offset.magnitude - (target.maxRadius + 50f));
            if (length <= 0f) return true;
            var end = origin + offset.normalized * length;
            int layers = ~(int)PhysicsLayers.ExclusionZonesMask;
            bool found = Physics.Linecast(origin, end, out var hit, layers);
            return !FortressGunCollision.FilterOwnCollision(gun.attachedUnit, found, origin, end, ref hit, layers);
        }

        private static void EnterAutomaticGun(Turret __instance, bool ___manual, ref float ___maxRange, out TurretStep __state)
        {
            __state = new TurretStep { PreviousGun = scopedAutomaticGun, OriginalRange = ___maxRange };
            scopedAutomaticGun = ___manual ? null : GetFortressGun(__instance);
            if (scopedAutomaticGun == null) return;
            __state.RestoreRange = true;
            var orders = __instance.GetAttachedUnit().GetComponent<FortressTurretOrders>();
            ___maxRange = Mathf.Min(___maxRange, orders?.RangeFor(scopedAutomaticGun) ?? NativeBattery.AutomaticRangeMeters);
        }

        private static void LeaveAutomaticGun(TurretStep __state, ref float ___maxRange)
        {
            if (__state.RestoreRange) ___maxRange = __state.OriginalRange;
            scopedAutomaticGun = __state.PreviousGun;
        }

        // The stock turret calls its shared station after validating just this barrel.
        // Keep other barrels' own checks independent and let the manual trigger use the whole station.
        private static bool AllowValidatedAutomaticGun(Gun __instance, Unit target)
        {
            if (scopedAutomaticGun != null && scopedAutomaticGun != __instance &&
                scopedAutomaticGun.attachedUnit == __instance.attachedUnit) return false;
            if (__instance.attachedUnit is Aircraft owner && owner.definition == AircraftRegistry.Definition)
            {
                bool automatic = scopedAutomaticGun == __instance;
                var orders = owner.GetComponent<FortressTurretOrders>();
                if (!automatic && orders?.IsOpen == true && GameManager.GetLocalAircraft(out var local) && local == owner)
                    return false;
                if (target != null)
                {
                    if (target.disabled || owner.NetworkHQ != null && owner.NetworkHQ == target.NetworkHQ ||
                        automatic && orders?.Allows(__instance, target) == false) return false;
                    float limit = automatic ? (orders?.RangeFor(__instance) ?? NativeBattery.AutomaticRangeMeters) :
                        __instance.info.targetRequirements.maxRange;
                    var targetPosition = owner.NetworkHQ != null && owner.NetworkHQ.TryGetKnownPosition(target, out var known)
                        ? known : target.GlobalPosition();
                    if (FastMath.OutOfRange(targetPosition, owner.GlobalPosition(), limit)) return false;
                }
                if (scopedAutomaticGun == __instance) ReviewTrigger?.Invoke(__instance, target);
                bool airborneThreat = target != null && !target.disabled && (target is Aircraft || target is Missile) &&
                    owner.NetworkHQ != null && target.NetworkHQ != null && owner.NetworkHQ != target.NetworkHQ;
                __instance.SetTarget(airborneThreat ? target : null);
            }
            return true;
        }

        private static void ClearStaleOutOfRange(HUDTurretState __instance, Aircraft aircraft, List<Unit> targetList,
            WeaponStation ___weaponStation)
        {
            var info = ___weaponStation?.WeaponInfo;
            if (aircraft == null || aircraft.definition != AircraftRegistry.Definition || info?.gun != true ||
                targetList.Count == 0 || targetList[0] == null || aircraft.NetworkHQ == null ||
                !Equals(HudHint.GetValue(__instance), HudOutOfRange) ||
                !aircraft.NetworkHQ.TryGetKnownPosition(targetList[0], out var known) ||
                FastMath.OutOfRange(known, aircraft.GlobalPosition(), info.targetRequirements.maxRange))
                return;
            HudHint.SetValue(__instance, HudNeutral);
            HudUpdateHint.Invoke(__instance, null);
        }

        private static bool FilterNativeLineResult(bool found, Vector3 start, Vector3 end, ref RaycastHit hit, int layers) =>
            FortressGunCollision.FilterOwnCollision(scopedAutomaticGun?.attachedUnit, found, start, end, ref hit, layers);

        private static MethodInfo SightLineCall(CodeInstruction instruction)
        {
            if (instruction.opcode != OpCodes.Call || !(instruction.operand is MethodInfo method) ||
                !method.IsStatic || method.ReturnType != typeof(bool)) return null;
            if (method == NativeLinecast) return method;
            if (method.DeclaringType?.FullName != "AerialFleetEscorts.EscortOrdnanceCollision" ||
                (method.Name != "EscortTurretLinecast" && method.Name != "EscortTurretLinecast5")) return null;
            var args = method.GetParameters();
            return args.Length == 5 && args[0].ParameterType == typeof(Vector3) && args[1].ParameterType == typeof(Vector3) &&
                args[2].ParameterType == typeof(RaycastHit).MakeByRefType() && args[3].ParameterType == typeof(int) &&
                args[4].ParameterType == typeof(Turret) ? method : null;
        }

        private static IEnumerable<CodeInstruction> FilterSightLines(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var filter = AccessTools.Method(typeof(FortressAutomaticBattery), nameof(FilterNativeLineResult));
            var patched = new List<string>();
            foreach (var instruction in instructions)
            {
                var call = SightLineCall(instruction);
                if (call == null)
                {
                    yield return instruction;
                    continue;
                }

                // Keep the upstream wrapper, including other units' own obstruction checks.
                var args = Array.ConvertAll(call.GetParameters(), parameter => generator.DeclareLocal(parameter.ParameterType));
                int last = args.Length - 1;
                var first = new CodeInstruction(OpCodes.Stloc, args[last]).MoveLabelsFrom(instruction);
                var final = new CodeInstruction(OpCodes.Call, filter);
                foreach (var block in instruction.blocks)
                    (block.blockType == ExceptionBlockType.EndExceptionBlock ? final : first).blocks.Add(block);
                instruction.blocks.Clear();
                yield return first;
                for (int i = last - 1; i >= 0; --i) yield return new CodeInstruction(OpCodes.Stloc, args[i]);
                foreach (var arg in args) yield return new CodeInstruction(OpCodes.Ldloc, arg);
                yield return instruction;
                for (int i = 0; i < 4; ++i) yield return new CodeInstruction(OpCodes.Ldloc, args[i]);
                yield return final;
                patched.Add(call.Name);
            }
            if (patched.Count == 0) Plugin.Log.LogWarning("Fortress turret sight line remains native; no compatible upstream linecast found.");
            else Plugin.Log.LogInfo($"Fortress turret sight line chained through {string.Join(", ", patched)}.");
        }
    }
}
