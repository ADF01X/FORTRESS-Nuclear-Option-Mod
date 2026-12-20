using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using HarmonyLib;
using NuclearOption.Networking;
using UnityEngine;

namespace DFB.Fortress
{
    // Game-only behavior for the two original Fortress stores.
    public sealed class FortressBombDynamics : MonoBehaviour
    {
        private static ConfigEntry<float> terminalSpeed, durability;
        private static ConfigEntry<bool> interceptionProtection;
        private static Action<Missile> nativeCollisionCheck;
        private static readonly System.Reflection.FieldInfo Health = AccessTools.Field(typeof(Missile), "hitpoints");
        private static readonly System.Reflection.FieldInfo NativeInfo = AccessTools.Field(typeof(Missile), "info");
        private static readonly System.Reflection.FieldInfo ImpactFuse = AccessTools.Field(typeof(Missile), "impactFuse");
        private static readonly System.Reflection.FieldInfo ImpactFuseDelay = AccessTools.Field(typeof(Missile), "impactFuseDelay");
        private static readonly System.Reflection.FieldInfo AltitudeFuseHeight = AccessTools.Field(typeof(OpticalSeekerBomb), "altitudeFuseHeight");
        private static readonly System.Reflection.FieldInfo ArmDelay = AccessTools.Field(typeof(OpticalSeekerBomb), "armDelay");
        private static readonly System.Reflection.FieldInfo TangibleDelay = AccessTools.Field(typeof(OpticalSeekerBomb), "tangibleDelay");
        internal const float RailLength = 4f, RailSpeed = 12f;
        internal const float ReleaseTurnSeconds = 1.05f;
        internal const float DensityAtSea = 1.225f, MaximumDragInGravity = 12f;
        private const float DefaultStoreHitPoints = 10_000_000f;
        internal static float StoreHitPoints => durability?.Value ?? DefaultStoreHitPoints;
        [SerializeField] private Missile missile;
        [SerializeField] private float fallSpeed, hitPoints;
        [SerializeField] private bool protectedStore;
        private bool released;
        private float releaseAge;
        private Quaternion releaseAttitude, downAttitude;
        internal int BlockedCombatHits { get; private set; }
        internal float ConfiguredTerminalSpeed => fallSpeed;
        internal float CurrentHitPoints => missile != null ? (float)Health.GetValue(missile) : 0f;
        internal bool InterceptionProtected => protectedStore;

        internal static void BindSettings(ConfigFile config)
        {
            terminalSpeed = config.Bind("Fortress Bombs", "RetardedTerminalSpeed", 55f,
                new ConfigDescription("Nominal sea-level terminal fall speed for the ring-retarded custom stores, in m/s.",
                    new AcceptableValueRange<float>(20f, 120f)));
            durability = config.Bind("Fortress Bombs", "HitPoints", DefaultStoreHitPoints,
                new ConfigDescription("Native HP of Fortress custom stores only.", new AcceptableValueRange<float>(1000f, 100000000f)));
            if (Mathf.Approximately(durability.Value, 1_000_000f)) durability.Value = DefaultStoreHitPoints;
            interceptionProtection = config.Bind("Fortress Bombs", "InterceptionProtection", true,
                "Exclude custom stores from automatic interception scoring and combat damage. Native terrain/water fuses remain active.");
        }

        internal static void Install(Harmony harmony)
        {
            var type = typeof(FortressBombDynamics);
            HarmonyMethod Patch(string name) => new HarmonyMethod(type, name);
            harmony.Patch(AccessTools.Method(typeof(Missile), nameof(Missile.OnEnable)), postfix: Patch(nameof(InitializeHealth)));
            harmony.Patch(AccessTools.Method(typeof(Missile), "StartMissile"), postfix: Patch(nameof(StartReleasedStore)));
            harmony.Patch(AccessTools.Method(typeof(Missile), "ApplyAero"), prefix: Patch(nameof(ApplyRetardedAero)));
            harmony.Patch(AccessTools.Method(typeof(OpticalSeekerBomb), "SlowChecks"), transpiler: Patch(nameof(FilterLowSpeedAirburst)));
            var detect = AccessTools.DeclaredMethod(typeof(Missile), "DetectCollisions");
            // Keep other mods' collision hooks on the regular dispatch path. Rebuilding that
            // shared method would also re-run their transpilers during Fortress startup.
            Harmony.ReversePatch(detect, Patch(nameof(DetectFortressCollisions)),
                AccessTools.DeclaredMethod(type, nameof(FilterCarrierContact)), null);
            nativeCollisionCheck = AccessTools.MethodDelegate<Action<Missile>>(detect);
            var serverTick = AccessTools.DeclaredMethod(typeof(Missile), "ServerFixedUpdate")
                ?? AccessTools.DeclaredMethod(typeof(Missile), "FixedUpdate");
            harmony.Patch(serverTick,
                transpiler: Patch(nameof(DispatchCollisionChecks)));
            harmony.Patch(AccessTools.Method(typeof(Missile), nameof(Missile.TakeDamage)), prefix: Patch(nameof(ProtectFromInterception)));
            harmony.Patch(AccessTools.Method(typeof(Missile), nameof(Missile.InterceptPriority)), prefix: Patch(nameof(AutomaticInterceptPriority)));
            FortressBombingHud.Install(harmony);
        }

        internal static void Configure(Missile missile, MissileDefinition definition, WeaponInfo info)
        {
            if (Health?.FieldType != typeof(float) || NativeInfo?.FieldType != typeof(WeaponInfo))
                throw new MissingFieldException("Native bomb HP or weapon info is unavailable.");
            var seeker = missile.GetComponent<OpticalSeekerBomb>();
            if (seeker == null) throw new InvalidOperationException("The custom bay store needs the native optical bomb fuse.");
            var settings = missile.gameObject.AddComponent<FortressBombDynamics>();
            settings.missile = missile;
            settings.fallSpeed = terminalSpeed?.Value ?? 55f;
            settings.hitPoints = StoreHitPoints;
            settings.protectedStore = interceptionProtection?.Value ?? true;
            info.airburstHeight = 0f;
            NativeInfo.SetValue(missile, info);
            AltitudeFuseHeight.SetValue(seeker, 0f);
            ArmDelay.SetValue(seeker, 0f);
            TangibleDelay.SetValue(seeker, 0f);
            ImpactFuse.SetValue(missile, true);
            ImpactFuseDelay.SetValue(missile, 0f);
            definition.radarSize = 0f;
            definition.damageTolerance = settings.hitPoints;
            missile.RCS = 0f;
            Health.SetValue(missile, settings.hitPoints);
            var original = missile.GetArmorProperties();
            if (original != null)
                AccessTools.Field(typeof(Missile), "armorProperties").SetValue(missile, new ArmorProperties
                {
                    pierceArmor = original.pierceArmor, blastArmor = original.blastArmor, fireArmor = original.fireArmor,
                    pierceTolerance = Mathf.Max(original.pierceTolerance, .1f) * 100f,
                    blastTolerance = Mathf.Max(original.blastTolerance, .1f) * 100f,
                    fireTolerance = Mathf.Max(original.fireTolerance, .1f) * 100f,
                    overpressureLimit = Mathf.Max(original.overpressureLimit, 1f) * 100f
                });
            var body = missile.GetComponent<Rigidbody>();
            if (body != null)
            {
                body.useGravity = true;
                body.drag = 0f;
            }
            float effectiveArea = 2f * 1000f * Physics.gravity.magnitude / (DensityAtSea * settings.fallSpeed * settings.fallSpeed);
            AccessTools.Field(typeof(Missile), "finArea").SetValue(missile, 1f);
            AccessTools.Field(typeof(Missile), "dragCurve").SetValue(missile, AnimationCurve.Constant(0f, Mathf.PI, effectiveArea));
            AccessTools.Field(typeof(Missile), "liftCurve").SetValue(missile, AnimationCurve.Constant(0f, Mathf.PI, 0f));
            AccessTools.Field(typeof(Missile), "supersonicDrag").SetValue(missile, 0f);
            AccessTools.Field(typeof(Missile), "torque").SetValue(missile, 0f);
            Plugin.Log.LogInfo($"Fortress ring-retarded store {definition.jsonKey}: mass=1000kg;RCS=0;HP={settings.hitPoints:F0};" +
                $"nominal_fall_m_s={settings.fallSpeed:F0};interception_protection={settings.protectedStore};release_turn_s={ReleaseTurnSeconds:F2};" +
                "fuse=contact;arming_s=0;airburst_height=disabled;tangible_after_s=0.");
        }

        internal static bool HasContactFuse(Missile missile)
        {
            var seeker = missile.GetComponent<OpticalSeekerBomb>();
            return seeker != null && missile.GetWeaponInfo().airburstHeight == 0f &&
                Equals(ArmDelay.GetValue(seeker), 0f) && Equals(TangibleDelay.GetValue(seeker), 0f) &&
                Equals(AltitudeFuseHeight.GetValue(seeker), 0f) && Equals(ImpactFuse.GetValue(missile), true) &&
                Equals(ImpactFuseDelay.GetValue(missile), 0f);
        }

        internal static void ConfigureMountedRelease(MountedMissile mount)
        {
            // Finish the native downwards rail before starting the pitch transition.
            // This keeps its tail clear of the bay bridge and neighboring bombs.
            AccessTools.Field(typeof(MountedMissile), "railDirection").SetValue(mount, MountedMissile.RailDirection.Down);
            AccessTools.Field(typeof(MountedMissile), "railLength").SetValue(mount, RailLength);
            AccessTools.Field(typeof(MountedMissile), "railSpeed").SetValue(mount, RailSpeed);
            AccessTools.Field(typeof(MountedMissile), "railDelay").SetValue(mount, 0f);
        }

        private static void InitializeHealth(Missile __instance)
        {
            var store = __instance.GetComponent<FortressBombDynamics>();
            if (store == null) return;
            Health.SetValue(__instance, store.hitPoints);
            __instance.RCS = 0f;
        }

        private static void StartReleasedStore(Missile __instance)
        {
            var store = __instance.GetComponent<FortressBombDynamics>();
            if (store == null) return;
            store.released = true;
            store.releaseAge = 0f;
            store.releaseAttitude = __instance.transform.rotation;
            var startForward = store.releaseAttitude * Vector3.forward;
            var turn = Vector3.Dot(startForward, Vector3.down) < -.999f
                ? Quaternion.AngleAxis(180f, store.releaseAttitude * Vector3.right)
                : Quaternion.FromToRotation(startForward, Vector3.down);
            store.downAttitude = turn * store.releaseAttitude;
            Health.SetValue(__instance, store.hitPoints);
            __instance.RCS = 0f;
            if (__instance.LocalSim)
            {
                __instance.Arm();
                __instance.SetTangible(true);
            }
        }

        private static IEnumerable<CodeInstruction> FilterLowSpeedAirburst(IEnumerable<CodeInstruction> instructions)
        {
            // SlowChecks has a separate speed/height airburst outside the configurable seeker fuse.
            var armed = AccessTools.Method(typeof(Missile), nameof(Missile.IsArmed));
            var replacement = AccessTools.Method(typeof(FortressBombDynamics), nameof(NativeLowSpeedFuseArmed));
            var body = instructions.ToArray();
            var check = body.Single(instruction => instruction.Calls(armed));
            check.opcode = OpCodes.Call;
            check.operand = replacement;
            return body;
        }

        private static bool NativeLowSpeedFuseArmed(Missile missile) =>
            !missile.TryGetComponent<FortressBombDynamics>(out _) && missile.IsArmed();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DetectFortressCollisions(Missile missile) =>
            throw new InvalidOperationException("Fortress collision dispatch was not installed.");

        private static void CheckCollisions(Missile missile)
        {
            if (missile.TryGetComponent<FortressBombDynamics>(out _)) DetectFortressCollisions(missile);
            else nativeCollisionCheck(missile);
        }

        private static IEnumerable<CodeInstruction> DispatchCollisionChecks(IEnumerable<CodeInstruction> instructions)
        {
            var detect = AccessTools.DeclaredMethod(typeof(Missile), "DetectCollisions");
            var body = instructions.ToArray();
            var call = body.Single(instruction => instruction.Calls(detect));
            call.opcode = OpCodes.Call;
            call.operand = AccessTools.DeclaredMethod(typeof(FortressBombDynamics), nameof(CheckCollisions));
            return body;
        }

        private static IEnumerable<CodeInstruction> FilterCarrierContact(IEnumerable<CodeInstruction> instructions)
        {
            var linecast = AccessTools.Method(typeof(Physics), nameof(Physics.Linecast),
                new[] { typeof(Vector3), typeof(Vector3), typeof(RaycastHit).MakeByRefType(), typeof(int) });
            var replacement = AccessTools.Method(typeof(FortressBombDynamics), nameof(TraceContact));
            var body = instructions.ToArray();
            if (body.Count(instruction => instruction.Calls(linecast)) != 2)
                throw new InvalidOperationException("Expected two native missile contact linecasts.");
            foreach (var instruction in body)
            {
                if (instruction.Calls(linecast))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction).MoveBlocksFrom(instruction);
                    instruction.operand = replacement;
                }
                yield return instruction;
            }
        }

        private static bool TraceContact(Vector3 start, Vector3 end, out RaycastHit hit, int mask, Missile missile)
        {
            bool found = Physics.Linecast(start, end, out hit, mask);
            if (!found || !missile.TryGetComponent<FortressBombDynamics>(out _)) return found;
            return FortressGunCollision.FilterOwnCollision(missile.owner, true, start, end, ref hit, mask);
        }

        private static bool ApplyRetardedAero(Missile __instance)
        {
            var store = __instance.GetComponent<FortressBombDynamics>();
            if (store == null || !store.released || !__instance.LocalSim || __instance.rb == null) return true;
            var body = __instance.rb;
            var position = body.transform.GlobalPosition();
            var level = NetworkSceneSingleton<LevelInfo>.i;
            var wind = level != null ? level.GetWind(position) : Vector3.zero;
            var density = GameAssets.i.airDensityAltitude.Evaluate(position.y * .001f);
            body.AddForce(DragAcceleration(body.velocity, wind, density, Physics.gravity.magnitude, store.fallSpeed), ForceMode.Acceleration);
            store.releaseAge += Time.fixedDeltaTime;
            float t = Mathf.Clamp01(store.releaseAge / ReleaseTurnSeconds);
            float eased = t * t * (3f - 2f * t);
            body.MoveRotation(Quaternion.Slerp(store.releaseAttitude, store.downAttitude, eased));
            body.angularVelocity = Vector3.zero;
            return false;
        }

        internal static Vector3 DragAcceleration(Vector3 groundVelocity, Vector3 wind, float density, float gravity, float terminal)
        {
            var air = groundVelocity - wind;
            float factor = gravity * Mathf.Max(density, 0f) / (DensityAtSea * terminal * terminal);
            return Vector3.ClampMagnitude(-air * (air.magnitude * factor), gravity * MaximumDragInGravity);
        }

        private static bool ProtectFromInterception(Missile __instance)
        {
            var store = __instance.GetComponent<FortressBombDynamics>();
            if (store == null || !store.protectedStore) return true;
            store.BlockedCombatHits++;
            return false;
        }

        private static bool AutomaticInterceptPriority(Missile __instance, ref float __result)
        {
            var store = __instance.GetComponent<FortressBombDynamics>();
            if (store == null || !store.protectedStore) return true;
            __result = 0f;
            return false;
        }
    }
}
