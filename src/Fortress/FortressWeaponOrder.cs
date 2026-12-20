using System.Linq;
using HarmonyLib;

namespace DFB.Fortress
{
    internal static class FortressWeaponOrder
    {
        internal static void Install(Harmony harmony)
        {
            // Sort before native numbering, ammo accounting and initial active-station assignment.
            harmony.Patch(AccessTools.Method(typeof(WeaponManager), "OrganizeWeaponStations"),
                prefix: new HarmonyMethod(typeof(FortressWeaponOrder), nameof(OrderStations)));
        }

        private static void OrderStations(WeaponManager __instance, Aircraft ___aircraft)
        {
            if (___aircraft?.definition?.jsonKey != AircraftRegistry.Key || ___aircraft.weaponStations == null) return;
            var sorted = ___aircraft.weaponStations.Select((station, index) => new { station, index })
                .OrderBy(item => Rank(item.station?.WeaponInfo, __instance))
                .ThenBy(item => item.index).Select(item => item.station).ToArray();
            ___aircraft.weaponStations.Clear();
            ___aircraft.weaponStations.AddRange(sorted);
        }

        private static int Rank(WeaponInfo info, WeaponManager manager)
        {
            if (info == null) return 100;
            switch (info.name)
            {
                case NativeBattery.UpperInfoKey: return 0;
                case NativeBattery.LowerInfoKey: return 1;
                case NativeBattery.NoseInfoKey: return 2;
                case NativeBattery.RearInfoKey: return 3;
                case FortressDirectionalJammers.InfoKey: return 4;
            }
            // Keep the physical loadout schema and native same-ammunition merging intact.
            var sets = manager.hardpointSets;
            if (sets != null)
            {
                if (sets.Length > 0 && sets[0]?.mount.WeaponMount?.info == info) return 5;
                for (int index = 1; index < sets.Length && index < PayloadRegistry.PayloadSetCount; index++)
                    if (sets[index]?.mount.WeaponMount?.info == info) return 5 + index;
            }
            // Native countermeasure stations keep their dedicated control and cycle after stores.
            return 100;
        }
    }
}
