using HarmonyLib;
using TMPro;

namespace DFB.Fortress
{
    internal static class FortressWeaponNames
    {
        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(WeaponStatus), nameof(WeaponStatus.UpdateDisplay), new[] { typeof(WeaponStation) }),
                postfix: new HarmonyMethod(typeof(FortressWeaponNames), nameof(ShowFlightWeaponName)));
            harmony.Patch(AccessTools.Method(typeof(AircraftSelectionMenu), nameof(AircraftSelectionMenu.DisplayInfo), new[] { typeof(WeaponMount) }),
                postfix: new HarmonyMethod(typeof(FortressWeaponNames), nameof(ShowSelectionWeaponName)));
        }

        private static bool IsNamedBattery(WeaponInfo info) => info != null &&
            (info.name == NativeBattery.UpperInfoKey || info.name == NativeBattery.LowerInfoKey ||
             info.name == NativeBattery.NoseInfoKey || info.name == NativeBattery.RearInfoKey);

        private static void ShowFlightWeaponName(WeaponStation weaponStation, Aircraft ___aircraft, TextMeshProUGUI ___nameText)
        {
            var info = weaponStation?.WeaponInfo;
            if (___aircraft?.definition?.jsonKey == AircraftRegistry.Key && IsNamedBattery(info) && ___nameText != null)
                ___nameText.text = info.shortName;
        }

        private static void ShowSelectionWeaponName(AircraftSelectionMenu __instance, WeaponMount mount, TMP_Text ___info)
        {
            var weaponInfo = mount?.info;
            if (___info != null && __instance.GetSelectedType()?.jsonKey == AircraftRegistry.Key && IsNamedBattery(weaponInfo))
                ___info.text = $"<b>{weaponInfo.weaponName}</b>\n{weaponInfo.description}";
        }
    }
}
