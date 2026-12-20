using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed class FortressGearStrength : MonoBehaviour
    {
        private const string Section = "Fortress Landing Gear";
        private const float DefaultJointMultiplier = 20f, DefaultArmorMultiplier = 8f;
        private static readonly FieldInfo Owner = AccessTools.Field(typeof(LandingGear), "aircraft");
        private static readonly FieldInfo Attachment = AccessTools.Field(typeof(LandingGear), "attachedPart");
        private static readonly FieldInfo GearHinge = AccessTools.Field(typeof(LandingGear), "gearHinge");
        private static readonly FieldInfo MaxCompression = AccessTools.Field(typeof(LandingGear), "maxCompression");
        private static readonly FieldInfo Travel = AccessTools.Field(typeof(LandingGear), "suspensionTravel");
        private static readonly FieldInfo GearCompression = AccessTools.Field(typeof(LandingGear), "compressionDistance");
        private static readonly FieldInfo ContactCollider = AccessTools.Field(typeof(LandingGear), "contactCollider");
        private static readonly FieldInfo Armor = AccessTools.Field(typeof(UnitPart), "armorProperties");
        private static readonly FieldInfo Impact = AccessTools.Field(typeof(UnitPart), "impactDamage");
        private static ConfigEntry<float> jointStrength, armorStrength;
        private static ConfigEntry<bool> preventBreakage;
        [SerializeField] private LandingGear[] gears;
        internal LandingGear[] Gears => gears;
        internal int OverloadProtectionApplications { get; private set; }
        internal string LastRejectedOverload { get; private set; }
        internal static AeroPart PartFor(LandingGear gear) => Attachment.GetValue(gear) as AeroPart;
        internal static Transform HingeFor(LandingGear gear) => GearHinge.GetValue(gear) as Transform;
        internal static float CompressionFor(LandingGear gear) => (float)GearCompression.GetValue(gear);
        internal static Collider ContactFor(LandingGear gear) => ContactCollider.GetValue(gear) as Collider;

        internal static void BindSettings(ConfigFile config)
        {
            jointStrength = config.Bind(Section, "JointStrengthMultiplier", DefaultJointMultiplier,
                new ConfigDescription("Break force and torque multiplier on the two Fortress main-gear bays and the two nose-gear cockpit support joints.",
                    new AcceptableValueRange<float>(1f, 40f)));
            if (Mathf.Approximately(jointStrength.Value, 16f)) jointStrength.Value = DefaultJointMultiplier;
            armorStrength = config.Bind(Section, "GearDamageToleranceMultiplier", DefaultArmorMultiplier,
                new ConfigDescription("Additional damage tolerance for the two dedicated main-gear bays, after normal Fortress armor.",
                    new AcceptableValueRange<float>(1f, 20f)));
            preventBreakage = config.Bind(Section, "PreventGearBreakage", true,
                "Keep locked-extended Fortress gear supporting a live attached aircraft even when the native suspension overloads.");
        }

        internal static void Configure(Aircraft owner)
        {
            var gears = owner.GetComponentsInChildren<LandingGear>(true);
            var supports = gears.Select(PartFor).Distinct().ToArray();
            var dedicated = supports.Where(part => part != null && (part.name == "gearbay_L" || part.name == "gearbay_R")).ToArray();
            if (gears.Length != 3 || supports.Length != 3 || dedicated.Length != 2 ||
                supports.Any(part => part == null || part.parentUnit != owner ||
                part.Joints == null || part.Joints.Length == 0))
                throw new InvalidOperationException("Fortress needs two independent main-gear mounts and one shared nose support.");
            var nose = supports.Single(part => !dedicated.Contains(part));
            if (nose.name != "cockpit" || nose.Joints.Length != 2)
                throw new InvalidOperationException("Fortress requires the native nose gear's two structural cockpit supports.");

            float jointScale = jointStrength?.Value ?? DefaultJointMultiplier;
            float armorScale = armorStrength?.Value ?? DefaultArmorMultiplier;
            foreach (var part in supports)
            {
                part.Joints = part.Joints.Select(joint => new PartJoint
                {
                    connectedPart = joint.connectedPart, tensor = joint.tensor, solverIterations = joint.solverIterations,
                    breakForce = joint.breakForce * jointScale, breakTorque = joint.breakTorque * jointScale,
                    anchor = joint.anchor, breakSound = joint.breakSound
                }).ToArray();
            }
            foreach (var part in dedicated)
            {
                // Give extra armor to the dedicated bays while retaining normal cockpit damage.
                var armor = part.GetArmorProperties();
                Armor.SetValue(part, new ArmorProperties
                {
                    pierceArmor = armor.pierceArmor, blastArmor = armor.blastArmor, fireArmor = armor.fireArmor,
                    pierceTolerance = armor.pierceTolerance * armorScale, blastTolerance = armor.blastTolerance * armorScale,
                    fireTolerance = armor.fireTolerance * armorScale, overpressureLimit = armor.overpressureLimit * armorScale
                });
                if (Impact.GetValue(part) is ImpactDamage impact)
                    Impact.SetValue(part, new ImpactDamage { threshold = impact.threshold * 4f, multiplier = impact.multiplier * .12f });
            }
            foreach (var gear in gears) MaxCompression.SetValue(gear, .98f * (float)Travel.GetValue(gear));
            var reinforcement = owner.gameObject.AddComponent<FortressGearStrength>();
            reinforcement.gears = gears;
            Plugin.Log.LogInfo($"Fortress landing gear strength: native_legs={gears.Length};dedicated_main_mounts={dedicated.Length};" +
                $"joint_force_torque_multiplier={jointScale:F1};additional_main_gear_armor_multiplier={armorScale:F1};" +
                $"supported_overload_retention={preventBreakage?.Value ?? true};nose_shared_mount={nose.name};" +
                $"nose_support_joints={nose.Joints.Length};min_nose_native_break_force_n={10f * nose.Joints.Min(joint => joint.breakForce):F0};" +
                $"min_nose_native_break_torque_nm={10f * nose.Joints.Min(joint => joint.breakTorque):F0}.");
        }

        internal static void Install(Harmony harmony)
        {
            var fixedUpdate = AccessTools.DeclaredMethod(typeof(LandingGear), "FixedUpdate");
            if (fixedUpdate == null) throw new MissingMethodException(nameof(LandingGear), "FixedUpdate");
            harmony.Patch(fixedUpdate, transpiler: new HarmonyMethod(typeof(FortressGearStrength), nameof(RetainUnderLoad)));
        }

        private static IEnumerable<CodeInstruction> RetainUnderLoad(IEnumerable<CodeInstruction> original)
        {
            var instructions = original.ToList();
            var breakWheel = AccessTools.DeclaredMethod(typeof(LandingGear), "BreakWheel");
            var disable = AccessTools.PropertySetter(typeof(Behaviour), nameof(Behaviour.enabled));
            var keep = AccessTools.DeclaredMethod(typeof(FortressGearStrength), nameof(KeepSupportingAircraft));
            int index = instructions.FindIndex(instruction => instruction.Calls(breakWheel));
            if (index < 2 || index + 5 >= instructions.Count || instructions.FindLastIndex(instruction => instruction.Calls(breakWheel)) != index ||
                (instructions[index - 2].opcode != OpCodes.Ble_Un_S && instructions[index - 2].opcode != OpCodes.Ble_Un) ||
                instructions[index - 2].operand == null ||
                instructions[index - 1].opcode != OpCodes.Ldarg_0 || instructions[index + 1].opcode != OpCodes.Ldarg_0 ||
                instructions[index + 2].opcode != OpCodes.Ldc_I4_0 || !instructions[index + 3].Calls(disable) ||
                instructions[index + 4].opcode != OpCodes.Ret)
                throw new InvalidOperationException("Fortress could not identify the native suspension overload break branch.");

            object resumeSuspension = instructions[index - 2].operand;
            var loadGear = new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instructions[index - 1]).MoveBlocksFrom(instructions[index - 1]);
            instructions.InsertRange(index - 1, new[]
            {
                loadGear, new CodeInstruction(OpCodes.Call, keep), new CodeInstruction(OpCodes.Brtrue, resumeSuspension)
            });
            return instructions;
        }

        private static bool KeepSupportingAircraft(LandingGear gear)
        {
            if (!(Owner.GetValue(gear) is Aircraft owner) || owner == null ||
                AircraftRegistry.Definition == null || owner.definition != AircraftRegistry.Definition) return false;
            var strength = owner.GetComponent<FortressGearStrength>();
            if (strength == null || !strength.gears.Contains(gear)) return false;

            var support = PartFor(gear);
            string rejection = preventBreakage?.Value == false ? "disabled by configuration" :
                owner.disabled || !owner.LocalSim ? "aircraft disabled or remote" :
                owner.gearState != LandingGear.GearState.LockedExtended ? "state " + owner.gearState :
                support == null || support.IsDetached() || support.hitPoints <= 0f ? "support lost" :
                HingeFor(gear) == null ? "hinge lost" : null;
            if (rejection != null)
            {
                strength.LastRejectedOverload = gear.name + ": " + rejection;
                return false;
            }
            strength.OverloadProtectionApplications++;
            return true;
        }
    }
}
