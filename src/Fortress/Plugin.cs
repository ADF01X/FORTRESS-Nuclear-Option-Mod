using System;
using System.IO;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;

namespace DFB.Fortress
{
    [BepInPlugin(Id, "FORTRESS", Version)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Id = "local.dfb.fortress";
        public const string Version = "0.1.2";
        internal static ManualLogSource Log;
        internal static string DirectoryPath;
        internal static string AssetDigest()
        {
            return FortressEmbeddedAssets.Digest(FortressEmbeddedAssets.ModelFile);
        }
        internal static string PluginDigest()
        {
            using(var stream=File.OpenRead(typeof(Plugin).Assembly.Location))
            using(var sha=System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant();
        }
        private static bool smokeMode, smokeFinished, liveMode;
        private static Plugin instance;
        private static float quitAt = float.PositiveInfinity;
        private void Awake()
        {
            Log = Logger;
            instance = this;
            NativeBattery.BindSettings(Config);
            FortressTurretOrders.BindSettings(Config);
            FortressPresentation.BindSettings(Config);
            FortressCockpitDisplays.BindSettings(Config);
            FortressPanorama.BindSettings(Config);
            PayloadRegistry.BindSettings(Config);
            NativeFlightBaseline.BindSettings(Config);
            AirframeAnimator.BindSettings(Config);
            FortressBombDynamics.BindSettings(Config);
            FortressFlareDispenser.BindSettings(Config);
            FortressDurability.BindSettings(Config);
            FortressCondensation.BindSettings(Config);
            FortressAutomaticJammer.BindSettings(Config);
            DirectoryPath = Path.GetDirectoryName(typeof(Plugin).Assembly.Location);
            smokeMode = Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-smoke") >= 0;
            liveMode = Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-live-probe") >= 0;
            if (smokeMode) quitAt = UnityEngine.Time.realtimeSinceStartup + 120f;
            var harmony = new Harmony(Id);
            FortressOfflineSession.Install(harmony);
            FortressLiveries.Install(harmony, Config);
            FortressLoadoutMenu.Install(harmony);
            FortressTakeoffMusic.Install(this, Config, harmony);
            FortressFlightControls.Install(harmony);
            AirframeAnimator.Install(harmony);
            FortressExteriorCamera.Install(harmony, Config);
            FortressPresentation.Install(harmony);
            FortressWeaponNames.Install(harmony);
            FortressWeaponOrder.Install(harmony);
            FortressExteriorStatus.Install(harmony);
            FortressDurability.Install(harmony);
            FortressWingJammer.Install(harmony);
            FortressDirectionalJammers.Install(harmony);
            FortressBombDynamics.Install(harmony);
            FortressClusterStore.Install(harmony);
            FortressGunCollision.Install(harmony);
            FortressAutomaticBattery.Install(harmony);
            harmony.Patch(AccessTools.Method(typeof(Encyclopedia), "AfterLoad", Type.EmptyTypes),
                postfix: new HarmonyMethod(typeof(Plugin), nameof(AfterLoad)));
            harmony.Patch(AccessTools.Method(typeof(Gun), "Fire"),
                prefix: new HarmonyMethod(typeof(Plugin), nameof(BeforeGunFire)));
            harmony.Patch(AccessTools.Method(typeof(Gun), nameof(Gun.Rearm)),
                postfix: new HarmonyMethod(typeof(NativeBattery), nameof(NativeBattery.MatchContinuousFeedAfterRearm)));
            harmony.Patch(AccessTools.Method(typeof(Hardpoint), nameof(Hardpoint.SpawnMount)),
                prefix: new HarmonyMethod(typeof(NativeBattery), nameof(NativeBattery.SelectAftFeed)));
            harmony.Patch(AccessTools.Method(typeof(PylonIndicator), nameof(PylonIndicator.Start)),
                prefix: new HarmonyMethod(typeof(FortressPylonHud), nameof(FortressPylonHud.BeforeStart)));
            harmony.Patch(AccessTools.Method(typeof(CameraCockpitState), "EnterState"),
                postfix: new HarmonyMethod(typeof(FortressCockpit), nameof(FortressCockpit.EnterView)));
            harmony.Patch(AccessTools.Method(typeof(CameraCockpitState), "UpdateState"),
                transpiler: new HarmonyMethod(typeof(FortressCockpit), nameof(FortressCockpit.AllowDownwardObservation)));
            FortressCockpit.InstallEjection(harmony);
            FortressOptical.Install(harmony, Config);
            harmony.Patch(AccessTools.Method(typeof(Airbase),"GetAvailableAircraft"),postfix:new HarmonyMethod(typeof(RunwaySpawn),nameof(RunwaySpawn.Available)));
            harmony.Patch(AccessTools.Method(typeof(Airbase),"AnyHangarsAvailable"),postfix:new HarmonyMethod(typeof(RunwaySpawn),nameof(RunwaySpawn.AnyAvailable)));
            harmony.Patch(AccessTools.Method(typeof(Airbase),"CanSpawnAircraft"),prefix:new HarmonyMethod(typeof(RunwaySpawn),nameof(RunwaySpawn.CanSpawn)));
            harmony.Patch(AccessTools.Method(typeof(Airbase),"TrySpawnAircraft"),prefix:new HarmonyMethod(typeof(RunwaySpawn),nameof(RunwaySpawn.Spawn)));
            Logger.LogInfo("FORTRESS " + Version + " loaded. Single-player session restrictions and runway deployment hooks are active.");
        }

        private static bool BeforeGunFire(Gun __instance)
        {
            var guard = __instance.GetComponent<FortressGunGuard>();
            return guard == null || guard.Clear();
        }

        private static void AfterLoad(Encyclopedia __instance)
        {
            if (smokeMode) SmokeProbe.Inventory(__instance);
            try { AircraftRegistry.Register(__instance); }
            catch (Exception e) { Log.LogError("Fortress prototype registration: " + e); }
            CompositeWingRack.Schedule(instance, __instance, AircraftRegistry.Definition);
            if (smokeMode)
            {
                try { SmokeProbe.Write(__instance); }
                catch (Exception e) { Log.LogError("Fortress smoke probe: " + e); }
                smokeFinished = true; quitAt = UnityEngine.Time.realtimeSinceStartup + 3f;
            }
            if (liveMode && AircraftRegistry.Definition != null && instance.GetComponent<LiveProbe>() == null)
                instance.gameObject.AddComponent<LiveProbe>();
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-ground-probe") >= 0 && AircraftRegistry.Definition != null && instance.GetComponent<GroundProbe>() == null)
                instance.gameObject.AddComponent<GroundProbe>();
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-runway-probe") >= 0 && instance.GetComponent<RunwayProbe>() == null)
                instance.gameObject.AddComponent<RunwayProbe>();
        }
        private void Update()
        {
            FortressPerformance.RefreshWhenReady();
            if (smokeMode && UnityEngine.Time.realtimeSinceStartup > quitAt)
            { Log.LogInfo("Fortress smoke session quitting; completed=" + smokeFinished); UnityEngine.Application.Quit(); }
        }
    }
}
