using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Networking;

namespace DFB.Fortress
{
    public sealed class FortressTakeoffMusic : MonoBehaviour
    {
        private static readonly AccessTools.FieldRef<MusicManager, AudioSource> CurrentSource =
            AccessTools.FieldRefAccess<MusicManager, AudioSource>("currentSource");
        private static readonly AccessTools.FieldRef<MusicManager, AudioSource> FadeSource =
            AccessTools.FieldRefAccess<MusicManager, AudioSource>("fadeSource");
        private static readonly AccessTools.FieldRef<MusicManager, AudioClip> MenuTrack =
            AccessTools.FieldRefAccess<MusicManager, AudioClip>("menuMusic");
        private static FortressTakeoffMusic instance;
        private const float FadeSeconds = 2.2f;
        private const float NativeQueueGraceSeconds = 1.25f;

        private ConfigEntry<bool> enabledSetting;
        private ConfigEntry<float> volume;
        private AircraftParameters parameters;
        private AudioClip clip;
        private MusicManager manager;
        private AudioSource cueSource;
        private CueStart cueStart;
        private float fadeTime;
        private float resumeAfter;
        private bool loadRequested;
        private float appliedGain;

        private struct CueStart
        {
            internal bool Requested;
            internal AudioClip PreviousTrack;
            internal float PreviousPosition;
            internal bool PreviousLoop;
            internal MapSettings Map;
        }

        internal static void Install(Plugin plugin, ConfigFile config, Harmony harmony)
        {
            instance = plugin.gameObject.AddComponent<FortressTakeoffMusic>();
            instance.enabledSetting = config.Bind("Fortress Takeoff Music", "Enabled", true,
                "Play the first movement of the Moonlight Sonata when the local Fortress takes off.");
            instance.volume = config.Bind("Fortress Takeoff Music", "Volume", 1f,
                new ConfigDescription("Fortress takeoff cue gain before the game's Music and Master volume controls.",
                    new AcceptableValueRange<float>(0f, 1f)));
            var type = typeof(FortressTakeoffMusic);
            harmony.Patch(AccessTools.Method(typeof(MusicManager), nameof(MusicManager.CrossFadeMusic)),
                prefix: new HarmonyMethod(type, nameof(ObserveBeforeCrossfade)),
                postfix: new HarmonyMethod(type, nameof(ObserveNativeStart)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(MusicManager), "Step"),
                prefix: new HarmonyMethod(type, nameof(ScaleOwnedCueTarget)));
        }

        internal static void Bind(AircraftParameters clonedParameters)
        {
            if (instance == null || clonedParameters == null) return;
            instance.parameters = clonedParameters;
            clonedParameters.takeoffMusic = null;
            if (instance.clip != null) instance.ApplySettings();
            else if (!instance.loadRequested && !GameManager.IsHeadless)
            {
                instance.loadRequested = true;
                instance.StartCoroutine(instance.LoadClip());
            }
        }

        private float RequestedGain => enabledSetting?.Value == true ? volume.Value : 0f;

        private void Update()
        {
            ApplySettings();
            AdvanceCue();
        }

        private void ApplySettings()
        {
            if (parameters == null || clip == null) return;
            float gain = RequestedGain;
            if (appliedGain != gain && manager != null)
            {
                AdjustOwnedSource(CurrentSource(manager), gain);
                AdjustOwnedSource(FadeSource(manager), gain);
            }
            appliedGain = gain;
            if (gain > 0f)
            {
                if (parameters.takeoffMusic != clip) parameters.takeoffMusic = clip;
            }
            else if (parameters.takeoffMusic == clip) parameters.takeoffMusic = null;
        }

        private void AdjustOwnedSource(AudioSource source, float gain)
        {
            if (source == null || source.clip != clip || !source.isPlaying) return;
            if (gain <= 0f) source.Stop();
            else if (appliedGain > 0f) source.volume = Mathf.Clamp01(source.volume * gain / appliedGain);
        }

        private static MapSettings CurrentMap => NetworkSceneSingleton<LevelInfo>.i?.LoadedMapSettings;

        private void AdvanceCue()
        {
            if (cueSource == null || manager == null) return;
            if (GameManager.gameResolution != GameResolution.Ongoing || CurrentMap != cueStart.Map)
            {
                ClearCue();
                return;
            }

            var current = CurrentSource(manager);
            if (current != cueSource || current.clip != clip)
            {
                Plugin.Log.LogInfo("Fortress takeoff music handed back to an active game cue.");
                ClearCue();
                return;
            }
            if (Time.deltaTime <= 0f) return;

            if (current.isPlaying)
            {
                bool pilotingFortress = GameManager.GetLocalAircraft(out var aircraft) &&
                    aircraft != null && aircraft.definition == AircraftRegistry.Definition;
                if (fadeTime == 0f && pilotingFortress) return;
                if (fadeTime == 0f)
                {
                    Plugin.Log.LogInfo($"Fortress takeoff music fading at {current.time:F1} s.");
                    manager.FadeOut(FadeSeconds);
                }
                fadeTime += Time.deltaTime;
                return;
            }
            else if (resumeAfter == 0f && fadeTime == 0f && appliedGain > 0f)
            {
                Plugin.Log.LogInfo($"Fortress takeoff music reached the natural end of the first movement ({clip.length:F2} s).");
            }

            // Native queued cues wake once a second and take priority over the fallback.
            if (resumeAfter == 0f) resumeAfter = Time.time + NativeQueueGraceSeconds;
            if (Time.time < resumeAfter) return;
            AudioClip resumed = cueStart.PreviousTrack;
            bool canResume = resumed != null && resumed != MenuTrack(manager) &&
                (cueStart.PreviousLoop || cueStart.PreviousPosition < resumed.length - .25f);
            if (canResume)
            {
                manager.PlayMusic(resumed, cueStart.PreviousLoop);
                if (CurrentSource(manager).clip == resumed)
                    CurrentSource(manager).time = cueStart.PreviousPosition;
            }
            else
            {
                resumed = MissionFallback(cueStart.Map, manager);
                if (resumed != null) manager.PlayMusic(resumed, repeat: false);
            }
            Plugin.Log.LogInfo($"Fortress takeoff music handed back to mission audio: {resumed?.name ?? "native queue idle"}; resumed={canResume}.");
            ClearCue();
        }

        private static AudioClip MissionFallback(MapSettings map, MusicManager music)
        {
            if (map == null || !GameManager.GetLocalHQ(out var hq)) return null;
            var faction = hq.faction;
            foreach (var candidate in new[] { map.GetTacticalMusic(faction), map.GetStrategicMusic(faction), map.GetStartMusic(faction) })
                if (candidate != null && candidate != MenuTrack(music) && candidate != instance.clip)
                    return candidate;
            return null;
        }

        private void ClearCue()
        {
            cueSource = null;
            cueStart = default;
            fadeTime = 0f;
            resumeAfter = 0f;
        }

        private static void ScaleOwnedCueTarget(AudioSource source, ref float target)
        {
            if (instance != null && instance.clip != null && source.clip == instance.clip)
                target *= instance.appliedGain;
        }

        private static void ObserveBeforeCrossfade(MusicManager __instance, AudioClip audioClip, AudioSource ___currentSource, AudioSource ___fadeSource,
            out CueStart __state)
        {
            __state = default;
            if (instance == null || instance.clip == null || audioClip != instance.clip ||
                ___fadeSource == null || ___fadeSource.clip == audioClip && ___fadeSource.isPlaying ||
                ___currentSource != null && ___currentSource.clip == audioClip && ___currentSource.isPlaying) return;
            __state.Requested = true;
            __state.Map = CurrentMap;
            if (___currentSource != null && ___currentSource.isPlaying && ___currentSource.clip != MenuTrack(__instance))
            {
                __state.PreviousTrack = ___currentSource.clip;
                __state.PreviousPosition = ___currentSource.time;
                __state.PreviousLoop = ___currentSource.loop;
            }
        }

        private static void ObserveNativeStart(MusicManager __instance, AudioClip audioClip, AudioSource ___currentSource, CueStart __state)
        {
            if (!__state.Requested || instance == null || ___currentSource == null ||
                ___currentSource.clip != audioClip || !___currentSource.isPlaying) return;
            instance.ClearCue();
            instance.manager = __instance;
            instance.cueSource = ___currentSource;
            ___currentSource.volume *= instance.appliedGain;
            instance.cueStart = __state;
            Plugin.Log.LogInfo("Fortress takeoff music started for the local pilot through the game's Music mixer.");
        }

        private IEnumerator LoadClip()
        {
            string directory = Path.Combine(Paths.CachePath, "local.dfb.fortress");
            var cachedClip = Task.Run(() => CacheEmbeddedClip(directory));
            while (!cachedClip.IsCompleted) yield return null;
            if (cachedClip.IsFaulted || cachedClip.IsCanceled)
            {
                Plugin.Log.LogWarning($"Fortress could not cache its embedded takeoff music ({cachedClip.Exception?.GetBaseException().Message ?? "canceled"}).");
                yield break;
            }

            using var request = UnityWebRequestMultimedia.GetAudioClip(new Uri(cachedClip.Result).AbsoluteUri, AudioType.OGGVORBIS);
            request.timeout = 12;
            ((DownloadHandlerAudioClip)request.downloadHandler).streamAudio = true;
            yield return request.SendWebRequest();
            if (request.result != UnityWebRequest.Result.Success)
            {
                Plugin.Log.LogWarning($"Fortress could not load takeoff music ({request.error}).");
                yield break;
            }

            try
            {
                clip = DownloadHandlerAudioClip.GetContent(request);
                if (clip == null)
                {
                    Plugin.Log.LogWarning("Fortress could not decode the takeoff music.");
                    yield break;
                }
                clip.name = "Fortress_Moonlight_Takeoff";
                if (isActiveAndEnabled) ApplySettings();
                Plugin.Log.LogInfo($"Fortress takeoff music ready ({clip.length:F1} s).");
            }
            catch (Exception error)
            {
                Plugin.Log.LogWarning($"Fortress could not decode the takeoff music ({error.Message}).");
            }
        }

        private static string CacheEmbeddedClip(string directory)
        {
            const string filename = FortressEmbeddedAssets.TakeoffMusicFile;
            string digest = FortressEmbeddedAssets.Digest(filename);
            if (digest == null || digest.Length != 64 || digest.Any(character => !Uri.IsHexDigit(character)))
                throw new InvalidDataException("Invalid embedded takeoff music SHA-256.");
            digest = digest.ToLowerInvariant();
            Directory.CreateDirectory(directory);
            string destination = Path.Combine(directory, $"takeoff-{digest}.ogg");
            if (File.Exists(destination))
            {
                if (HasClipDigest(destination, digest)) return destination;
                destination = Path.Combine(directory, $"takeoff-{digest}-recovered.ogg");
                if (File.Exists(destination))
                {
                    if (HasClipDigest(destination, digest)) return destination;
                    throw new IOException("Both hash-named music cache files failed SHA-256 validation.");
                }
            }

            string temporary = Path.Combine(directory, $"takeoff-{digest}-{Guid.NewGuid():N}.tmp");
            bool ownsTemporary = false;
            try
            {
                using (var source = FortressEmbeddedAssets.Open(filename))
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsTemporary = true;
                    source.CopyTo(output);
                    output.Flush(flushToDisk: true);
                }
                if (!HasClipDigest(temporary, digest))
                    throw new InvalidDataException("Cached takeoff music does not match the embedded OGG.");

                // The same-directory rename publishes the complete file without replacing an existing one.
                try
                {
                    File.Move(temporary, destination);
                    ownsTemporary = false;
                }
                catch (IOException) when (File.Exists(destination) && HasClipDigest(destination, digest))
                {
                    // Another process cached the same verified recording.
                }
                return destination;
            }
            finally
            {
                if (ownsTemporary) File.Delete(temporary);
            }
        }

        private static bool HasClipDigest(string path, string digest)
        {
            using var source = File.OpenRead(path);
            using var sha = SHA256.Create();
            string actual = BitConverter.ToString(sha.ComputeHash(source)).Replace("-", "");
            return string.Equals(actual, digest, StringComparison.OrdinalIgnoreCase);
        }

        private void OnDisable()
        {
            if (clip == null) return;
            if (parameters != null && parameters.takeoffMusic == clip) parameters.takeoffMusic = null;
            if (manager != null)
            {
                AdjustOwnedSource(CurrentSource(manager), 0f);
                AdjustOwnedSource(FadeSource(manager), 0f);
            }
            appliedGain = 0f;
            ClearCue();
        }

        private void OnDestroy()
        {
            if (clip != null) Destroy(clip);
            if (instance == this) instance = null;
        }
    }
}
