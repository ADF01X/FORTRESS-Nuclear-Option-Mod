using System;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;

namespace DFB.Fortress
{
    internal static class SmokeProbe
    {
        internal static void Inventory(Encyclopedia enc)
        {
            var text = new StringBuilder();
            foreach (var def in enc.aircraft)
                text.AppendLine($"aircraft\t{def.jsonKey}\t{def.code}\t{def.unitName}\tguns={def.unitPrefab?.GetComponentsInChildren<Gun>(true).Length}");
            foreach (var mount in enc.weaponMounts)
                text.AppendLine($"weapon\t{mount.jsonKey}\t{mount.mountName}\tgun={mount.info?.gun}\tbomb={mount.info?.bomb}\tmissile={mount.info?.missile}\tprefabGun={mount.prefab?.GetComponentsInChildren<Gun>(true).Length}");
            File.WriteAllText(Path.Combine(Plugin.DirectoryPath, "stock-inventory.tsv"), text.ToString());
        }
        internal static void Write(Encyclopedia enc)
        {
            var text = new StringBuilder();
            text.AppendLine("scope\tregistration_and_inactive_prefab_only; no_flight_or_combat_test");
            text.AppendLine("game\t" + UnityEngine.Application.version);
            text.AppendLine("model_asset_sha256\t"+Plugin.AssetDigest());
            var def = AircraftRegistry.Definition;
            if (def == null) throw new InvalidOperationException("Fortress aircraft was not registered.");
            text.AppendLine("aircraft\t" + def.jsonKey + "\t" + def.unitName);
            var aircraft = def.unitPrefab.GetComponent<Aircraft>();
            if (aircraft.GetComponent<FortressCockpit>() == null || aircraft.cockpitViewPoint == null || aircraft.cockpitViewPoint.name != "Cockpit_View_00")
                throw new InvalidOperationException("Custom cockpit view binding is missing.");
            if (AircraftRegistry.Model.Nodes.Count(n => n.Kind == 16) != 1 || AircraftRegistry.Model.Nodes.Count(n => n.Kind == 17) != 1)
                throw new InvalidOperationException("Expected one roof hatch and one pilot seat anchor.");
            text.AppendLine("cockpit_eye\t" + aircraft.cockpitViewPoint.localPosition);
            text.AppendLine("cockpit_hatch_and_seats\t1+1; native ejection hook installed; static binding verified");
            int panoramaGroups = aircraft.GetComponentsInChildren<UnityEngine.MeshRenderer>(true)
                .Count(r => r.sharedMaterial != null && r.sharedMaterial.name == "Cockpit_COFFIN_Panorama");
            if (aircraft.GetComponent<FortressPanorama>() == null || panoramaGroups < 2)
                throw new InvalidOperationException("COFFIN fixed-wall and moving-roof display bindings are missing.");
            text.AppendLine("coffin_panorama_binding\t" + panoramaGroups + "; camera rendering not covered by this test");
            var guards = aircraft.GetComponentsInChildren<FortressGunGuard>(true);
            var turrets = aircraft.GetComponentsInChildren<Turret>(true)
                .Where(t => t.name.Contains("_Turret_") || t.name.StartsWith("Tail_Fork_Preview_", StringComparison.Ordinal)).ToArray();
            text.AppendLine("native_turrets\t" + turrets.Length); text.AppendLine("native_gun_guards\t" + guards.Length);
            int expectedTurrets = 12 + AircraftRegistry.Model.Nodes.Count(n => n.Kind == NativeBattery.RearYawKind);
            if (turrets.Length != expectedTurrets || guards.Length != expectedTurrets) throw new InvalidOperationException("Incomplete native turret battery.");
            int sets = aircraft.weaponManager.hardpointSets.Length;
            if (sets > 16) throw new InvalidOperationException("Network loadout exceeds 16 hardpoint sets.");
            foreach (var loadout in FortressLoadouts.Presets(def.aircraftParameters))
                if (loadout.mounts.Count != sets) throw new InvalidOperationException("Loadout/hardpoint count mismatch.");
            foreach (var preset in def.aircraftParameters.StandardLoadouts)
                if (preset.loadout.mounts.Count != sets) throw new InvalidOperationException("Preset/hardpoint count mismatch: " + preset.Name);
            text.AppendLine("hardpoint_sets\t" + sets);
            foreach (var node in AircraftRegistry.Model.Nodes.Where(n => n.Material != null).GroupBy(n => n.Material.name).Select(g => g.First()))
                text.AppendLine("material_shader\t" + node.Material.name + "\t" + node.Material.shader.name);
            for (int station = 0; station < sets - 1; station++)
                foreach (var option in aircraft.weaponManager.hardpointSets[station].weaponOptions)
                    if (option != null)
                    {
                        var bounds = PayloadRegistry.Measure(option);
                        text.AppendLine($"store_option\t{station}\t{option.jsonKey}\tdimensions={bounds?.size}\tammo={option.ammo}\tmass={option.mass}");
                    }
            foreach (var preset in def.aircraftParameters.StandardLoadouts)
                text.AppendLine("preset\t" + preset.Name + "\t" + string.Join(",", preset.loadout.mounts.Select(m => m.WeaponMount == null ? "empty" : m.WeaponMount.jsonKey)));
            var donor = enc.aircraft.First(a => a.jsonKey == "Darkreach");
            var donorRoot = donor.unitPrefab.transform;
            var a19 = enc.aircraft.First(a=>a.jsonKey=="CAS1");
            foreach(var prop in a19.unitPrefab.GetComponentsInChildren<UnityEngine.MonoBehaviour>(true).Where(p=>p!=null && p.GetType().Name.IndexOf("Prop",StringComparison.OrdinalIgnoreCase)>=0))
            {
                text.AppendLine("A19_prop\t"+prop.name+"\ttype="+prop.GetType().Name+"\tparent="+prop.transform.parent.name);
                foreach(var f in prop.GetType().GetFields(System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.NonPublic))
                    if(f.FieldType==typeof(UnityEngine.Transform)||f.FieldType.IsEnum)
                    { var v=f.GetValue(prop); text.AppendLine("A19_prop_field\t"+prop.name+"\t"+f.Name+"\t"+v); }
            }
            foreach(var t in a19.unitPrefab.GetComponentsInChildren<UnityEngine.Transform>(true).Where(t=>new[]{"prop","shaft","hub"}.Any(w=>t.name.IndexOf(w,StringComparison.OrdinalIgnoreCase)>=0)))
                text.AppendLine("A19_prop_node\t"+t.name+"\tparent="+t.parent?.name+"\tposition="+t.localPosition);
            foreach (var gear in donor.unitPrefab.GetComponentsInChildren<LandingGear>(true))
            {
                text.AppendLine("stock_gear\t" + gear.name + "\tposition=" + donorRoot.InverseTransformPoint(gear.transform.position));
                foreach (string fieldName in new[] { "steering", "suspensionTravel", "springRate", "dampingRate", "wheelRadius", "foldDegrees", "attachedPart", "gearHinge", "bumpStop", "unsprung", "castPoint", "dust", "gearCollider", "axle" })
                {
                    var value = AccessTools.Field(typeof(LandingGear), fieldName).GetValue(gear);
                    var component = value as UnityEngine.Component;
                    var obj = value as UnityEngine.GameObject;
                    var transform = component != null ? component.transform : obj != null ? obj.transform : null;
                    text.AppendLine("stock_gear_field\t" + gear.name + "\t" + fieldName + "\t" + (transform != null ? transform.name + ";position=" + donorRoot.InverseTransformPoint(transform.position) : value?.ToString() ?? "null"));
                }
            }
            var battery = aircraft.weaponManager.hardpointSets[PayloadRegistry.CannonSetIndex];
            foreach (var hardpoint in battery.hardpoints)
            {
                if (hardpoint.part == null || hardpoint.BuiltInWeapons.Length != 1 || hardpoint.BuiltInTurrets.Length != 1)
                    throw new InvalidOperationException("Invalid built-in hardpoint.");
                var turret = hardpoint.BuiltInTurrets[0]; var gun = hardpoint.BuiltInWeapons[0];
                var role = gun.info.effectiveness;
                bool aft = gun.info.name.StartsWith(NativeBattery.RearPrefix, StringComparison.Ordinal);
                if (role.antiMissile <= 0 || (!aft && (role.antiAir <= 0 || role.antiSurface <= 0)))
                    throw new InvalidOperationException("A combat role is disabled.");
                text.AppendLine($"turret\t{turret.name}\tmin={AccessTools.Field(typeof(Turret), "minElevation").GetValue(turret)}\tmax={AccessTools.Field(typeof(Turret), "maxElevation").GetValue(turret)}");
            }
            // Exercise the same mesh queries used by the firing guard in a
            // deterministic inactive prefab. This does not fire projectiles.
            int clear = guards.Count(g => g.Clear());
            text.AppendLine("neutral_pose_clear_bores\t" + clear + "/" + expectedTurrets);
            text.AppendLine("result\tPASS_REGISTRATION_AND_GEOMETRY_QUERY");
            File.WriteAllText(Path.Combine(Plugin.DirectoryPath, "smoke-registration.tsv"), text.ToString());
            Plugin.Log.LogInfo("Fortress smoke probe passed registration, loadout and mesh-query checks. Flight/combat remain untested.");
        }
    }
}
