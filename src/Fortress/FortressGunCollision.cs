using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using NuclearOption.Networking;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class FortressGunCollision
    {
        [ThreadStatic] private static Unit protectedShooter;
        [ThreadStatic] private static BulletSim.Bullet tracedRound;
        [ThreadStatic] private static bool tracedProximityBurst;
        [ThreadStatic] private static bool insideProximityBlast;
        internal static Action<RoundObservation> ReviewObserver;
        internal static Action<Missile, PersistentID, float, float, bool> ReviewMissileDamage;

        internal readonly struct RoundObservation
        {
            internal readonly BulletSim.Bullet Round;
            internal readonly Unit Owner;
            internal readonly WeaponInfo Info;
            internal readonly Transform Muzzle;
            internal readonly bool ProximityBurst;

            internal RoundObservation(BulletSim.Bullet round, Unit owner, WeaponInfo info, Transform muzzle, bool burst)
            { Round = round; Owner = owner; Info = info; Muzzle = muzzle; ProximityBurst = burst; }
        }

        private struct TraceScope
        {
            internal Unit PreviousShooter;
            internal BulletSim.Bullet PreviousRound;
            internal bool PreviousBurst;
        }
        private static readonly FieldInfo TriggerAge = AccessTools.Field(typeof(Gun), "ticksSinceTriggerPull");
        private static readonly FieldInfo QueuedRounds = AccessTools.Field(typeof(Gun), "queuedBullets");
        private static readonly FieldInfo GunBallistics = AccessTools.Field(typeof(Gun), "bulletSim");
        private static readonly MethodInfo NativeLinecast = AccessTools.Method(typeof(Physics), nameof(Physics.Linecast),
            new[] { typeof(Vector3), typeof(Vector3), typeof(RaycastHit).MakeByRefType(), typeof(int) });
        private static readonly MethodInfo NativePenetrate = AccessTools.Method(typeof(DamageEffects), nameof(DamageEffects.ArmorPenetrate));

        internal static void Install(Harmony harmony)
        {
            if (TriggerAge == null || QueuedRounds == null || GunBallistics == null || NativeLinecast == null || NativePenetrate == null)
                throw new MissingMemberException("The native gun collision methods were not found.");
            var type = typeof(FortressGunCollision);
            HarmonyMethod Patch(string method) => new HarmonyMethod(type, method);
            var linecasts = Patch(nameof(FilterLinecasts));
            linecasts.priority = Priority.Last;
            linecasts.after = new[] { "local.cfa44.nosferatu", "local.x02s.strikewyvern", "local.aerialfleet.escorts" };
            harmony.Patch(AccessTools.Method(typeof(Gun), "FixedUpdate"), prefix: Patch(nameof(GuardQueuedRounds)));
            harmony.Patch(AccessTools.Method(typeof(Gun), "SpawnBullet"), prefix: Patch(nameof(GuardSpawn)));
            harmony.Patch(AccessTools.Method(typeof(BulletSim.Bullet), nameof(BulletSim.Bullet.TrajectoryTrace)),
                prefix: Patch(nameof(EnterTrace)), transpiler: linecasts, finalizer: Patch(nameof(LeaveRoundTrace)));
            harmony.Patch(AccessTools.Method(typeof(Unit), nameof(Unit.RegisterHit)),
                prefix: Patch(nameof(EnterRegisteredHit)), finalizer: Patch(nameof(LeaveTrace)));
            harmony.Patch(NativePenetrate, transpiler: linecasts);
            harmony.Patch(AccessTools.Method(typeof(DamageEffects), nameof(DamageEffects.FragTrace)),
                prefix: Patch(nameof(ExcludeSourceFragmentTarget)), transpiler: linecasts);
            harmony.Patch(AccessTools.Method(typeof(DamageEffects), nameof(DamageEffects.BlastFrag)),
                prefix: Patch(nameof(EnterNativeBlast)), postfix: Patch(nameof(ObserveNativeBlast)),
                finalizer: Patch(nameof(LeaveNativeBlast)));
            harmony.Patch(AccessTools.Method(typeof(Missile), nameof(Missile.TakeDamage)),
                prefix: Patch(nameof(BeforeMissileDamage)), postfix: Patch(nameof(AfterMissileDamage)));

            // Remote hits are validated on the server after a fixed-step await.
            // Preserve that validation and scope only its final native damage call.
            var hit = AccessTools.Method(typeof(Unit), "HitOnPhysicsFrame");
            var state = hit?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
            var moveNext = state == null ? null : AccessTools.Method(state, "MoveNext");
            if (moveNext == null) throw new MissingMethodException("The native fixed-step gun hit callback was not found.");
            harmony.Patch(moveNext, transpiler: Patch(nameof(ProtectServerHit)));
        }

        private static bool IsFortressGun(Unit shooter, WeaponInfo info) =>
            shooter is Aircraft aircraft && aircraft != null && aircraft.definition != null &&
            aircraft.definition == AircraftRegistry.Definition && info != null && info.gun;

        private static void GuardQueuedRounds(Gun __instance)
        {
            if (!IsFortressGun(__instance.attachedUnit, __instance.info) || (int)TriggerAge.GetValue(__instance) >= 2)
                return;
            var guard = __instance.GetComponent<FortressGunGuard>();
            if (guard == null || guard.Clear()) return;
            // Keep native reload and cooldown processing intact. With the trigger
            // expired, FixedUpdate already clears its queue without spending ammo.
            TriggerAge.SetValue(__instance, 2);
            QueuedRounds.SetValue(__instance, 0f);
        }

        private static bool GuardSpawn(Gun __instance)
        {
            if (!IsFortressGun(__instance.attachedUnit, __instance.info)) return true;
            var guard = __instance.GetComponent<FortressGunGuard>();
            if (guard != null && !guard.Clear()) return false;
            var turret = __instance.GetComponentInParent<Turret>();
            if (turret != null && (GunBallistics.GetValue(__instance) as BulletSim) == null)
                GunBallistics.SetValue(__instance, BulletSim.Create(__instance.attachedUnit, __instance, turret));
            return true;
        }

        private static void EnterTrace(BulletSim.Bullet __instance, WeaponInfo info, Unit owner, out TraceScope __state)
        {
            __state = new TraceScope { PreviousShooter = protectedShooter, PreviousRound = tracedRound,
                PreviousBurst = tracedProximityBurst };
            protectedShooter = IsFortressGun(owner, info) ? owner : null;
            tracedRound = protectedShooter == null || ReviewObserver == null ? null : __instance;
            tracedProximityBurst = false;
        }

        private static bool EnterRegisteredHit(Unit __instance, Unit hitUnit, WeaponInfo weaponInfo, out Unit __state)
        {
            __state = protectedShooter;
            protectedShooter = IsFortressGun(__instance, weaponInfo) ? __instance : null;
            return protectedShooter == null || hitUnit != protectedShooter;
        }

        private static void LeaveTrace(Unit __state) => protectedShooter = __state;

        private static void LeaveRoundTrace(BulletSim.Bullet __instance, WeaponInfo info, Unit owner, Transform muzzle, TraceScope __state)
        {
            var round = tracedRound;
            bool burst = tracedProximityBurst;
            protectedShooter = __state.PreviousShooter;
            tracedRound = __state.PreviousRound;
            tracedProximityBurst = __state.PreviousBurst;
            if (IsFortressGun(owner, info) && __instance.tracer != null)
            {
                // Native TrajectoryTrace rewrites scale every physics tick; change only
                // this visual streak, after that write, never its trajectory or lifetime.
                var scale = __instance.tracer.transform.localScale;
                scale.z *= 1.65f;
                __instance.tracer.transform.localScale = scale;
            }
            if (round == __instance) ReviewObserver?.Invoke(new RoundObservation(round, owner, info, muzzle, burst));
        }

        private static void EnterNativeBlast(PersistentID dealerID, out bool __state)
        {
            __state = insideProximityBlast;
            insideProximityBlast = tracedRound != null && tracedRound.proximityFuse && !tracedRound.impacted &&
                protectedShooter != null && protectedShooter.persistentID == dealerID;
        }

        private static void ObserveNativeBlast() => tracedProximityBurst |= insideProximityBlast;
        private static void LeaveNativeBlast(bool __state) => insideProximityBlast = __state;

        private static void BeforeMissileDamage(float ___hitpoints, out float __state) => __state = ___hitpoints;

        private static void AfterMissileDamage(Missile __instance, PersistentID dealerID, float ___hitpoints, float __state)
        {
            if (___hitpoints < __state)
                ReviewMissileDamage?.Invoke(__instance, dealerID, __state, Mathf.Max(0f, ___hitpoints), insideProximityBlast);
        }

        private static bool ExcludeSourceFragmentTarget(Collider fragTarget, PersistentID dealerID) =>
            protectedShooter == null || !protectedShooter.persistentID.Equals(dealerID) ||
            !IsOwnCollider(fragTarget, protectedShooter);

        private static bool IsOwnCollider(Collider collider, Unit owner)
        {
            if (collider == null) return false;
            // Detached native parts may no longer share the root transform or rigidbody.
            if (collider.TryGetComponent<IDamageable>(out var damageable))
            {
                var actualOwner = damageable.GetUnit();
                if (actualOwner != null) return actualOwner == owner;
            }
            if (collider.attachedRigidbody != null && collider.attachedRigidbody == owner.rb) return true;
            var part = collider.GetComponentInParent<UnitPart>();
            return part != null ? part.parentUnit == owner : collider.transform.IsChildOf(owner.transform);
        }

        private static bool FilterLinecastResult(bool found, Vector3 start, Vector3 end, ref RaycastHit hit, int layers)
            => FilterOwnCollision(protectedShooter, found, start, end, ref hit, layers);

        internal static bool FilterOwnCollision(Unit shooter, bool found, Vector3 start, Vector3 end,
            ref RaycastHit hit, int layers)
        {
            if (!found || shooter == null || !IsOwnCollider(hit.collider, shooter)) return found;

            // Query the original segment so skipping a source collider cannot skip an
            // overlapping third-party collider or shorten the remaining trajectory.
            var segment = end - start;
            float length = segment.magnitude;
            hit = default;
            if (length <= 0f) return false;
            float nearest = float.PositiveInfinity;
            foreach (var candidate in Physics.RaycastAll(start, segment / length, length, layers, QueryTriggerInteraction.UseGlobal))
            {
                if (candidate.distance >= nearest || IsOwnCollider(candidate.collider, shooter)) continue;
                hit = candidate;
                nearest = candidate.distance;
            }
            return hit.collider != null;
        }

        private static MethodInfo LinecastCall(CodeInstruction instruction, bool trajectory)
        {
            if (instruction.opcode != OpCodes.Call || !(instruction.operand is MethodInfo method) ||
                !method.IsStatic || method.ReturnType != typeof(bool)) return null;
            if (method == NativeLinecast) return method;

            var types = method.GetParameters().Select(parameter => parameter.ParameterType).ToArray();
            if (types.Length < 4 || types[0] != typeof(Vector3) || types[1] != typeof(Vector3) ||
                types[2] != typeof(RaycastHit).MakeByRefType() || types[3] != typeof(int)) return null;

            switch (method.DeclaringType?.FullName)
            {
                case "X02S.X02SEmlCollision":
                case "Cfa44.CfaEmlCollision":
                    if (!trajectory && types.Length == 4 && method.Name == "TracePenetration") return method;
                    if (trajectory && method.Name == "Trace" && IsBulletTrace(types)) return method;
                    break;
                case "AerialFleetEscorts.EscortOrdnanceCollision":
                    if (trajectory && IsBulletTrace(types) &&
                        (method.Name == "EscortSharedTrajectory7" || method.Name == "EscortSharedTrajectory7Alt")) return method;
                    if (trajectory && types.Length == 5 && types[4] == typeof(Unit) &&
                        (method.Name == "EscortUnitLinecast" || method.Name == "EscortTrajUnit5" || method.Name == "EscortTrajUnit5Alt")) return method;
                    if (!trajectory && types.Length == 5 && types[4] == typeof(PersistentID) &&
                        (method.Name == "EscortPen5" || method.Name == "EscortPenFrom4" ||
                         method.Name == "EscortFrag5" || method.Name == "EscortFragFrom4")) return method;
                    break;
            }
            return null;
        }

        private static bool IsBulletTrace(Type[] types) => types.Length == 7 && types[4] == typeof(object) &&
            types[5] == typeof(WeaponInfo) && types[6] == typeof(Unit);

        private static IEnumerable<CodeInstruction> FilterLinecasts(IEnumerable<CodeInstruction> instructions, ILGenerator generator,
            MethodBase __originalMethod)
        {
            bool trajectory = __originalMethod.DeclaringType == typeof(BulletSim.Bullet);
            var filter = AccessTools.Method(typeof(FortressGunCollision), nameof(FilterLinecastResult));
            var sourceCalls = new List<string>();
            var result = new List<CodeInstruction>();
            foreach (var instruction in instructions)
            {
                var call = LinecastCall(instruction, trajectory);
                if (call == null)
                {
                    result.Add(instruction);
                    continue;
                }

                // Execute the existing call through its original signature and preserve the same out argument.
                // The Fortress filter observes the result without replacing another mod's collision dispatch.
                var arguments = call.GetParameters().Select(parameter => generator.DeclareLocal(parameter.ParameterType)).ToArray();
                var save = new CodeInstruction(OpCodes.Stloc, arguments[arguments.Length - 1]).MoveLabelsFrom(instruction);
                var apply = new CodeInstruction(OpCodes.Call, filter);
                foreach (var block in instruction.blocks)
                    (block.blockType == ExceptionBlockType.EndExceptionBlock ? apply : save).blocks.Add(block);
                instruction.blocks.Clear();
                result.Add(save);
                for (int i = arguments.Length - 2; i >= 0; --i) result.Add(new CodeInstruction(OpCodes.Stloc, arguments[i]));
                foreach (var argument in arguments) result.Add(new CodeInstruction(OpCodes.Ldloc, argument));
                result.Add(instruction);
                for (int i = 0; i < 4; ++i) result.Add(new CodeInstruction(OpCodes.Ldloc, arguments[i]));
                result.Add(apply);
                sourceCalls.Add($"{call.DeclaringType?.Name}.{call.Name}");
            }
            int expected = trajectory ? 2 : 1;
            if (sourceCalls.Count != expected)
                throw new InvalidOperationException($"Expected {expected} compatible linecasts in {__originalMethod.Name}; found " +
                    $"{sourceCalls.Count}: {string.Join(", ", sourceCalls)}.");
            Plugin.Log.LogInfo($"Fortress cannon collision {__originalMethod.Name}: {string.Join(", ", sourceCalls)}.");
            return result;
        }

        private static IEnumerable<CodeInstruction> ProtectServerHit(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var body = instructions.ToList();
            var call = body.Single(instruction => instruction.Calls(NativePenetrate));
            var state = __originalMethod.DeclaringType;
            var shooter = AccessTools.Field(state, "<>4__this");
            var station = AccessTools.Field(state, "weaponStationIndex");
            if (shooter?.FieldType != typeof(Unit) || station?.FieldType != typeof(byte))
                throw new InvalidOperationException("Native gun hit callback layout changed.");
            int index = body.IndexOf(call);
            var first = new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(call).MoveBlocksFrom(call);
            body.InsertRange(index, new[] { first, new CodeInstruction(OpCodes.Ldfld, shooter),
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, station) });
            call.operand = AccessTools.Method(typeof(FortressGunCollision), nameof(ApplyServerHit));
            return body;
        }

        private static void ApplyServerHit(Vector3 position, Vector3 velocity, float muzzleVelocity, float pierce,
            float blast, PersistentID dealer, Unit shooter, byte station)
        {
            var previous = protectedShooter;
            var stations = shooter?.weaponStations;
            var info = stations != null && station < stations.Count ? stations[station]?.WeaponInfo : null;
            protectedShooter = IsFortressGun(shooter, info) ? shooter : null;
            try { DamageEffects.ArmorPenetrate(position, velocity, muzzleVelocity, pierce, blast, dealer); }
            finally { protectedShooter = previous; }
        }
    }
}
