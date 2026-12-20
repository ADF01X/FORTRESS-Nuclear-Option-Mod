using System;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using NuclearOption.SceneLoading;
using UnityEngine;

namespace DFB.Fortress
{
    // Opt-in offline test. The elevated test surface exists only for this session.
    public sealed class GroundProbe : MonoBehaviour
    {
        private readonly StringBuilder report = new StringBuilder();
        private int stage; private float next, deadline, runStart, sampleAt, groundY;
        private Aircraft aircraft; private LandingGear[] gears;
        private GameObject runway; private bool takeoff;
        private ControlSurface[] controls;
        private void AeroSnapshot()
        {
            Record("attitude", $"forward={aircraft.transform.forward};angular={aircraft.rb.angularVelocity};constraints={aircraft.rb.constraints};mass={aircraft.rb.mass};local={aircraft.LocalSim}");
            foreach (var c in controls)
            {
                var mesh = (GameObject)AccessTools.Field(typeof(ControlSurface), "visibleMesh").GetValue(c);
                Record("control", $"{c.name};pitch_range={AccessTools.Field(typeof(ControlSurface),"pitchRange").GetValue(c)};locked={AccessTools.Field(typeof(ControlSurface),"locked").GetValue(c)};angles={mesh.transform.localEulerAngles}");
            }
        }
        private void Start() { next = Time.realtimeSinceStartup + 10; deadline = next + 240; Record("model_asset_sha256",Plugin.AssetDigest()); }
        private void Record(string k, object v)
        {
            report.AppendLine(k + "\t" + v); File.WriteAllText(Path.Combine(Plugin.DirectoryPath, "ground-probe.tsv"), report.ToString());
            Plugin.Log.LogInfo("Ground probe " + k + ": " + v);
        }
        private static float Value(LandingGear g, string field) => (float)AccessTools.Field(typeof(LandingGear), field).GetValue(g);
        private void Drive()
        {
            if (aircraft == null) return;
            var input = aircraft.GetInputs(); input.throttle = stage >= 3 && stage < 90 ? 1f : 0f;
            input.brake = stage == 2 ? 1f : 0f; input.roll = Mathf.Clamp(-aircraft.transform.right.y * 2, -.3f, .3f);
            input.yaw = 0; input.customAxis1 = 0;
            input.pitch = 0;
            if (stage >= 3 && stage <= 5 && aircraft.speed > 85 && aircraft.autopilot != null)
                aircraft.autopilot.AutoAim((aircraft.transform.position + Vector3.forward * 1000 + Vector3.up * 90).ToGlobalPosition(),
                    true, true, false, .95f, 10f, false, 0f, Vector3.zero);
        }
        private void LateUpdate() { Drive(); }
        private void FixedUpdate() { Drive(); }
        private void Update()
        {
            float now = Time.realtimeSinceStartup; if (now < next) return;
            try
            {
                if (now > deadline && stage < 90) throw new TimeoutException("Ground test timeout");
                if (stage == 0)
                {
                    var map = MapKey.GameWorldPrefab("Terrain1");
                    MissionManager.NewMission(new NewMissionConfig("DFB offline gear test", map, PlayerMode.SingleAndMultiplayer, null));
                    NetworkManagerNuclearOption.i.StartHost(new HostOptions(SocketType.Offline, GameState.SinglePlayer, map) { MaxConnections = 1 });
                    stage = 1; next = now + 1;
                }
                else if (stage == 1)
                {
                    if (!MissionManager.IsRunning || NetworkSceneSingleton<Spawner>.i == null || NetworkSceneSingleton<LevelInfo>.i?.LoadedMapSettings == null) { next = now + 1; return; }
                    if (NetworkManagerNuclearOption.i.Server.Listening) throw new InvalidOperationException("Test must remain offline");
                    var hq = FactionRegistry.HqFromName("Boscali"); if (hq == null) { next = now + 1; return; }
                    var pos = NetworkSceneSingleton<LevelInfo>.i.LoadedMapSettings.CameraPositionRotation.Position; pos.y = 1506.25f;
                    var d = AircraftRegistry.Definition;
                    aircraft = NetworkSceneSingleton<Spawner>.i.SpawnAircraft(null, d.unitPrefab, d.aircraftParameters.DefaultPlayerLoadout, .7f, default, pos, Quaternion.identity, Vector3.zero, null, hq, "DFB_Ground_Probe", 1f, .5f);
                    if (aircraft.autopilot != null) aircraft.autopilot.enabled = false;
                    foreach (var pilot in aircraft.pilots) pilot.SwitchState(null);
                    groundY = aircraft.transform.position.y - 6.25f;
                    runway = new GameObject("DFB_Temporary_Test_Surface"); runway.transform.position = new Vector3(aircraft.transform.position.x, groundY - 1, aircraft.transform.position.z + 6500);
                    var box = runway.AddComponent<BoxCollider>(); box.size = new Vector3(240, 2, 16000);
                    aircraft.gearState = LandingGear.GearState.Uninitialized; aircraft.SetGear(true);
                    // UnitPart physics objects leave the aircraft hierarchy during spawning.
                    gears = Resources.FindObjectsOfTypeAll<LandingGear>().Where(g =>
                        ReferenceEquals(AccessTools.Field(typeof(LandingGear), "aircraft").GetValue(g), aircraft)).ToArray();
                    Record("spawn", $"mass={aircraft.rb.mass};gears={gears.Length};ground={groundY};root={aircraft.transform.position}");
                    stage = 2; next = now + 8;
                }
                else if (stage == 2)
                {
                    Record("settle_state", $"exists={aircraft!=null};disabled={aircraft?.disabled};remaining_gears={gears.Count(g=>g!=null)};position={aircraft?.transform.position};velocity={aircraft?.rb.velocity}");
                    if (aircraft == null || gears.Any(g=>g==null) || gears.Length != 3) throw new InvalidOperationException("Aircraft/gear failed during settling");
                    int contacts = gears.Count(g => Value(g, "compressionDistance") > .02f);
                    foreach (var g in gears) Record("settled_gear", $"{g.name};compression={Value(g,"compressionDistance")};force={Value(g,"compressionForce")}");
                    Record("settled", $"contacts={contacts};height={aircraft.transform.position.y-groundY};velocity={aircraft.rb.velocity}");
                    var parts = Resources.FindObjectsOfTypeAll<AeroPart>().Where(p=>p.parentUnit==aircraft).ToArray();
                    foreach(var p in parts) Record("aeropart", $"{p.name};area={AccessTools.Field(typeof(AeroPart),"wingArea").GetValue(p)};position={p.transform.position};normal={p.LiftNormal.up}");
                    controls=Resources.FindObjectsOfTypeAll<ControlSurface>().Where(c=>ReferenceEquals(AccessTools.Field(typeof(ControlSurface),"aircraft").GetValue(c),aircraft)).ToArray();
                    AeroSnapshot();
                    if (contacts != 3) throw new InvalidOperationException("All three suspension units must support the aircraft");
                    stage = 3; runStart = now; sampleAt = now; next = now;
                }
                else if (stage == 3)
                {
                    if (aircraft == null || !float.IsFinite(aircraft.rb.velocity.sqrMagnitude)) throw new InvalidOperationException("Aircraft invalid during run");
                    float height = aircraft.transform.position.y - groundY;
                    if (now >= sampleAt) { Record("run", $"t={now-runStart:F1};speed={aircraft.speed:F1};height={height:F2};velocity={aircraft.rb.velocity};pitch={aircraft.GetInputs().pitch};disabled={aircraft.disabled};gear={aircraft.gearState};gears={gears.Count(g=>g!=null)}"); if(aircraft.speed>90)AeroSnapshot();sampleAt = now + 5; }
                    if (height > 9 && aircraft.rb.velocity.y > 1 && aircraft.speed > 60) { takeoff = true; Record("takeoff", $"speed={aircraft.speed};height={height};vertical_speed={aircraft.rb.velocity.y}"); stage = 4; next = now + 1; }
                    else if (now-runStart > 120) throw new InvalidOperationException("No takeoff within 120 seconds; tune flight/gear before claiming normal takeoff");
                }
                else if (stage == 4)
                {
                    aircraft.SetGear(false); Record("retract", "native animated retract commanded"); stage = 5; next = now + 8;
                }
                else if (stage == 5)
                {
                    if (gears.Any(g => g.enabled)) throw new InvalidOperationException("Native retracted suspension remained active");
                    foreach(var g in gears)
                    {
                        var hinge=(Transform)AccessTools.Field(typeof(LandingGear),"gearHinge").GetValue(g);
                        Record("stowed_gear",$"{g.name};angle={hinge.localEulerAngles.x};position={hinge.localPosition}");
                        if(Mathf.Abs(Mathf.DeltaAngle(94,hinge.localEulerAngles.x))>.5f)throw new InvalidOperationException("Incomplete native retract angle");
                    }
                    Record("result", takeoff ? "PASS_THREE_POINT_SUPPORT_TAKEOFF_AND_STOW" : "FAIL"); stage = 99; next = now + 2;
                }
                else if (stage == 99) Application.Quit();
            }
            catch (Exception e) { Record("result", "FAIL: " + e); stage = 99; next = now + 2; }
        }
    }
}
