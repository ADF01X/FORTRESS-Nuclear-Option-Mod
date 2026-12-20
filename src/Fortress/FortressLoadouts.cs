using System.Collections.Generic;
using System.Linq;
using NuclearOption.SavedMission;

namespace DFB.Fortress
{
    internal static class FortressLoadouts
    {
        internal static Loadout Empty(int count) =>
            new Loadout(Enumerable.Repeat(Loadout.Mount.Empty, count).ToList());

        internal static IEnumerable<Loadout> Presets(AircraftParameters parameters) =>
            parameters.StandardLoadouts.Select(preset => preset.loadout)
                .Prepend(parameters.DefaultPlayerLoadout).Distinct();

        internal static void SetWeapon(this Loadout loadout, int index, WeaponMount weapon) =>
            loadout.mounts[index] = Loadout.Mount.FromWeaponMountSafe(weapon);
    }
}
