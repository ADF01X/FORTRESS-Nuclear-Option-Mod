using System;
using System.IO;
using System.Linq;
using System.Text;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using NuclearOption.SceneLoading;
using UnityEngine;

namespace DFB.Fortress
{
    // Explicit command-line test only. Offline means Server.Listening=false.
    // No mission or multiplayer session is started during normal plugin use.
    public sealed class LiveProbe : MonoBehaviour
    {
        private readonly StringBuilder report = new StringBuilder();
        private int stage;
        private float started, next, deadline;
        private Aircraft aircraft;
        private WeaponStation upperBattery, lowerBattery, bombs;
        private int upperBefore, lowerBefore, bombBefore;
        private void Start()
        {
            started = Time.realtimeSinceStartup; next = started + 10; deadline = started + 240;
            Record("scope", "offline_active_spawn_and_release_probe; not a full combat/flight certification");
            Record("model_asset_sha256",Plugin.AssetDigest());
        }
        private void Record(string key, object value)
        {
            report.AppendLine(key + "\t" + value);
            File.WriteAllText(Path.Combine(Plugin.DirectoryPath, "live-probe.tsv"), report.ToString());
            Plugin.Log.LogInfo("Live probe " + key + ": " + value);
        }
        private void Fail(Exception exception)
        {
            Record("result", "FAIL: " + exception); stage = 99; next = Time.realtimeSinceStartup + 3;
        }
        private void Update()
        {
            float now = Time.realtimeSinceStartup;
            if (now > deadline && stage != 99) { Fail(new TimeoutException("Offline scene/probe did not finish.")); return; }
            if (now < next) return;
            try
            {
                if (stage == 0)
                {
                    var map = MapKey.GameWorldPrefab("Terrain1");
                    MissionManager.NewMission(new NewMissionConfig("DFB offline runtime probe", map, PlayerMode.SingleAndMultiplayer, null));
                    NetworkManagerNuclearOption.i.StartHost(new HostOptions(SocketType.Offline, GameState.SinglePlayer, map) { MaxConnections = 1 });
                    stage = 1; next = now + 1; Record("offline_scene", "loading Terrain1; no listening server");
                }
                else if (stage == 1)
                {
                    if (!MissionManager.IsRunning || NetworkSceneSingleton<Spawner>.i == null || NetworkSceneSingleton<LevelInfo>.i?.LoadedMapSettings == null) { next = now + 1; return; }
                    if (NetworkManagerNuclearOption.i.Server.Listening) throw new InvalidOperationException("Probe must remain offline.");
                    var hq = FactionRegistry.HqFromName("Boscali"); if (hq == null) { next = now + 1; return; }
                    var position = NetworkSceneSingleton<LevelInfo>.i.LoadedMapSettings.CameraPositionRotation.Position; position.y = 3000;
                    var definition = AircraftRegistry.Definition;
                    aircraft = NetworkSceneSingleton<Spawner>.i.SpawnAircraft(null, definition.unitPrefab,
                        definition.aircraftParameters.DefaultPlayerLoadout, .7f, default, position, Quaternion.identity,
                        Vector3.forward * 220f, null, hq, "DFB_Runtime_Probe", 1f, .5f);
                    Record("spawn", aircraft != null ? aircraft.name : "null"); stage = 2; next = now + 5;
                }
                else if (stage == 2)
                {
                    if (aircraft == null || aircraft.disabled || aircraft.rb == null) throw new InvalidOperationException("Spawned aircraft is absent/disabled.");
                    var turrets = aircraft.GetComponentsInChildren<Turret>(true).Where(t => t.name.Contains("_Turret_")).ToArray();
                    if (turrets.Length != 12) throw new InvalidOperationException("Spawned native turret count mismatch.");
                    upperBattery = aircraft.weaponStations.First(s => s.WeaponInfo.name == NativeBattery.UpperInfoKey);
                    lowerBattery = aircraft.weaponStations.First(s => s.WeaponInfo.name == NativeBattery.LowerInfoKey);
                    bombs = aircraft.weaponStations.First(s => s.WeaponInfo.name == "DFB_FilmHeavy_Internal_Info");
                    if (upperBattery.Weapons.Count != 6 || upperBattery.Turrets.Count != 6 ||
                        lowerBattery.Weapons.Count != 6 || lowerBattery.Turrets.Count != 6)
                        throw new InvalidOperationException("Native battery did not register separate six-gun upper and lower stations.");
                    upperBefore = upperBattery.GetAmmoTotal();
                    lowerBefore = lowerBattery.GetAmmoTotal();
                    bombBefore = bombs.GetAmmoTotal();
                    Record("initialized", $"upper_guns=6;lower_guns=6;upper_ammo={upperBefore};lower_ammo={lowerBefore};bombs={bombBefore};mass={aircraft.rb.mass}");
                    Record("physics_before", $"position={aircraft.transform.position};velocity={aircraft.rb.velocity};gear={aircraft.gearState};radar_alt={aircraft.radarAlt}");
                    if (upperBefore <= 0 || lowerBefore <= 0 || bombBefore != 7)
                        throw new InvalidOperationException("Ammunition did not initialize.");
                    foreach (var group in new[] { upperBattery, lowerBattery })
                    {
                        float hemisphere = group == upperBattery ? 1f : -1f;
                        var direction = (aircraft.transform.forward + aircraft.transform.up * (hemisphere * 1.6f)).normalized;
                        foreach (var turret in group.Turrets)
                        {
                            turret.SetManual(true);
                            turret.SetVector(direction);
                        }
                    }
                    stage = 3; next = now + 2;
                }
                else if (stage == 3)
                {
                    upperBattery.Fire(aircraft, null);
                    lowerBattery.Fire(aircraft, null);
                    bombs.Fire(aircraft, null);
                    Record("fire_command", "native cannon and central bomb stations invoked"); stage = 4; next = now + 4;
                }
                else if (stage == 4)
                {
                    if (aircraft == null || aircraft.rb == null) throw new InvalidOperationException("Aircraft disappeared during release test.");
                    int upperAfter = upperBattery.GetAmmoTotal(), lowerAfter = lowerBattery.GetAmmoTotal();
                    int bombAfter = bombs.GetAmmoTotal();
                    var released = Resources.FindObjectsOfTypeAll<Missile>().Where(m => m.gameObject.activeInHierarchy &&
                        ((Unit)m).definition?.jsonKey == "DFB_FilmHeavy_Internal_Definition").ToArray();
                    Record("after_fire", $"upper_ammo={upperAfter};lower_ammo={lowerAfter};bombs={bombAfter};active_custom_bombs={released.Length}");
                    Record("physics_after", $"position={aircraft.transform.position};velocity={aircraft.rb.velocity}");
                    bool finite = !float.IsNaN(aircraft.rb.velocity.sqrMagnitude) && !float.IsInfinity(aircraft.rb.velocity.sqrMagnitude);
                    if (!finite || upperAfter >= upperBefore || lowerAfter >= lowerBefore || bombAfter >= bombBefore || released.Length == 0)
                        throw new InvalidOperationException("Cannon/release/finite-physics assertions did not pass.");
                    foreach (var missile in released) Record("released_bomb", missile.transform.position + ";velocity=" + missile.rb?.velocity);
                    Record("result", "PASS_ACTIVE_SPAWN_CANNON_AND_RELEASE; interception and tuned flight remain separate checks");
                    stage = 99; next = now + 2;
                }
                else if (stage == 99) Application.Quit();
            }
            catch (Exception exception) { Fail(exception); }
        }
    }
}
