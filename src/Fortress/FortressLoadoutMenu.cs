using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace DFB.Fortress
{
    internal static class FortressLoadoutMenu
    {
        private static readonly AccessTools.FieldRef<WeaponSelector, Aircraft> SelectorAircraft =
            AccessTools.FieldRefAccess<WeaponSelector, Aircraft>("aircraft");
        private static readonly AccessTools.FieldRef<WeaponSelector, HardpointSet> SelectorHardpoint =
            AccessTools.FieldRefAccess<WeaponSelector, HardpointSet>("hardpointSet");

        internal static void Install(Harmony harmony)
        {
            var type = typeof(FortressLoadoutMenu);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(WeaponSelector), "PopulateOptions"),
                transpiler: new HarmonyMethod(type, nameof(DescribeOptions)),
                postfix: new HarmonyMethod(type, nameof(HideFixedEquipment)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(WeaponSelector), nameof(WeaponSelector.HoverWeapon)),
                transpiler: new HarmonyMethod(type, nameof(DescribeOptions)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(LoadoutSelector), nameof(LoadoutSelector.ShowHardpoints)),
                postfix: new HarmonyMethod(type, nameof(OrderRows)));
        }

        internal static string WingCaption(int group)
        {
            int wing = group - 1;
            int station = wing % 4;
            string side = wing < 4 ? "Right" : "Left";
            return $"{side} {station + 1}";
        }

        private static void HideFixedEquipment(WeaponSelector __instance, HardpointSet hardpointSet)
        {
            var fixedMount = FortressDirectionalJammers.FixedMount;
            if (fixedMount != null && hardpointSet.weaponOptions.Count == 1 && hardpointSet.weaponOptions[0] == fixedMount)
                __instance.SetHidden(true);
        }

        private static void OrderRows(Aircraft ___aircraft, List<WeaponSelector> ___weaponSelectors)
        {
            if (___aircraft?.definition?.jsonKey != AircraftRegistry.Key ||
                ___weaponSelectors.Count != PayloadRegistry.LoadoutSetCount) return;
            // Move the visible rows while preserving native preset and dropdown indices.
            ___weaponSelectors[0].transform.SetAsLastSibling();
            for (int i = 5; i <= 8; i++) ___weaponSelectors[i].transform.SetAsLastSibling();
            for (int i = 1; i <= 4; i++) ___weaponSelectors[i].transform.SetAsLastSibling();
            ___weaponSelectors[PayloadRegistry.CannonSetIndex].transform.SetAsLastSibling();
            ___weaponSelectors[PayloadRegistry.JammingSetIndex].SetHidden(true);
        }

        private static IEnumerable<CodeInstruction> DescribeOptions(IEnumerable<CodeInstruction> instructions)
        {
            var nativeSort = typeof(List<WeaponMount>).GetMethod(nameof(List<WeaponMount>.Sort), new[] { typeof(Comparison<WeaponMount>) });
            var nativeName = typeof(WeaponMount).GetField(nameof(WeaponMount.mountName));
            const BindingFlags helper = BindingFlags.Static | BindingFlags.NonPublic;
            var sort = typeof(FortressLoadoutMenu).GetMethod(nameof(SortOptions), helper);
            var title = typeof(FortressLoadoutMenu).GetMethod(nameof(MountTitle), helper);
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(nativeSort) || instruction.LoadsField(nativeName))
                {
                    var replacement = instruction.Calls(nativeSort) ? sort : title;
                    var owner = new CodeInstruction(OpCodes.Ldarg_0)
                        .MoveLabelsFrom(instruction).MoveBlocksFrom(instruction);
                    yield return owner;
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = replacement;
                }
                yield return instruction;
            }
        }

        private static bool IsFortress(WeaponSelector selector) =>
            SelectorAircraft(selector)?.definition?.jsonKey == AircraftRegistry.Key;

        private static void SortOptions(List<WeaponMount> options, Comparison<WeaponMount> nativeSort, WeaponSelector selector)
        {
            if (!IsFortress(selector))
            {
                options.Sort(nativeSort);
                return;
            }
            options.Sort((left, right) =>
            {
                int compare = MountCategory(left).CompareTo(MountCategory(right));
                if (compare != 0) return compare;
                compare = StringComparer.OrdinalIgnoreCase.Compare(ShortName(left), ShortName(right));
                return compare != 0 ? compare : left.ammo.CompareTo(right.ammo);
            });
        }

        private static int MountCategory(WeaponMount option)
        {
            if (option.jsonKey == "DFB_FilmHeavy_Internal") return 0;
            if (option.info?.nuclear == true) return 90;
            if (option.info?.bomb == true) return 1;
            string name = ShortName(option);
            if (StartsWithAny(name, "AAM", "IRM")) return 10;
            if (StartsWithAny(name, "AGM")) return 20;
            if (StartsWithAny(name, "AShM")) return 30;
            if (StartsWithAny(name, "ARAD", "ARM")) return 40;
            return 50;
        }

        private static bool StartsWithAny(string value, params string[] prefixes) =>
            prefixes.Any(prefix => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

        private static string ShortName(WeaponMount option)
        {
            string name = option.info?.shortName?.Trim();
            return string.IsNullOrEmpty(name) ? option.mountName ?? option.jsonKey : name;
        }

        private static string MountTitle(WeaponMount option, WeaponSelector selector)
        {
            if (!IsFortress(selector)) return option.mountName;
            if (SelectorHardpoint(selector).name == "Cannon ammo") return "Full ammunition";
            string name = ShortName(option);
            return option.ammo > 1 ? $"{name} ×{option.ammo}" : name;
        }
    }
}
