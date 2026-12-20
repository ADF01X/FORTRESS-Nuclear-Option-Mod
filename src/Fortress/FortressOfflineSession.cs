using Cysharp.Threading.Tasks;
using HarmonyLib;
using Mirage;
using NuclearOption.Networking;
using NuclearOption.Networking.Lobbies;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class FortressOfflineSession
    {
        private const string Message = "FORTRESS is a single-player mod. Close the game and disable the FORTRESS plugin before playing online.";

        internal static void Install(Harmony harmony)
        {
            var type = typeof(FortressOfflineSession);
            var reject = new HarmonyMethod(type, nameof(RejectOnlineSession));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(MainMenu), nameof(MainMenu.SelectMultiplayer)), prefix: reject);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(SteamLobby), nameof(SteamLobby.TryJoinLobby)), prefix: reject);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(NetworkManagerNuclearOption), nameof(NetworkManagerNuclearOption.StartClient)), prefix: reject);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(NetworkManagerNuclearOption), nameof(NetworkManagerNuclearOption.StartHostAsync)),
                prefix: new HarmonyMethod(type, nameof(AllowOfflineHost)));

            // The local host connects through Mirage's separate ConnectHost path.
            harmony.Patch(AccessTools.DeclaredMethod(typeof(NetworkClient), nameof(NetworkClient.Connect),
                new[] { typeof(string), typeof(ushort?) }), prefix: reject);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(NetworkServer), nameof(NetworkServer.StartServer),
                new[] { typeof(NetworkClient) }), prefix: new HarmonyMethod(type, nameof(AllowNonListeningServer)));
        }

        private static bool AllowOfflineHost(HostOptions __0, ref UniTask __result)
        {
            if (__0.SocketType == SocketType.Offline && __0.GameState != GameState.Multiplayer &&
                __0.GameState != GameState.ServerWaiting) return true;

            __result = UniTask.CompletedTask;
            return RejectOnlineSession();
        }

        private static bool AllowNonListeningServer(NetworkServer __instance) =>
            !__instance.Listening || RejectOnlineSession();

        private static bool RejectOnlineSession()
        {
            Plugin.Log.LogWarning(Message);
            if (!Application.isBatchMode && !GameManager.IsHeadless)
                JoinLobbyOverlay.Open(JoinProgress.Fail(Message));
            return false;
        }
    }
}
