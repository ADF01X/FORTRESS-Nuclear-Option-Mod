using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed class FortressPropellerAudio : MonoBehaviour
    {
        private const float GainPerEmitter = .57735f;
        private const float DefaultExteriorGain = .55f, DefaultInteriorGain = .35f;
        private static ConfigEntry<float> exteriorGain, interiorGain;
        [SerializeField] private Aircraft aircraft;
        [SerializeField] private Turbofan portEngine, starboardEngine;
        [SerializeField] private AudioSource[] propellers, mutedJets;
        [SerializeField] private AudioClip exteriorSound, interiorSound;
        [SerializeField] private float volumeBase, rpmVolume, loadVolume, pitchScale, rpmPitch, loadPitch;

        internal static void BindSettings(ConfigFile config)
        {
            const string section = "Fortress Propeller Audio";
            exteriorGain = config.Bind(section, "ExteriorGain", DefaultExteriorGain,
                new ConfigDescription("Exterior six-emitter propeller volume relative to the native A-19 settings.", new AcceptableValueRange<float>(0f, 2f)));
            interiorGain = config.Bind(section, "InteriorGain", DefaultInteriorGain,
                new ConfigDescription("Cockpit six-emitter propeller volume relative to the native A-19 settings.", new AcceptableValueRange<float>(0f, 2f)));
        }

        private static float VolumeGain(bool inCabin) => inCabin ? interiorGain?.Value ?? DefaultInteriorGain : exteriorGain?.Value ?? DefaultExteriorGain;

        internal static void Configure(PropFan stock, Aircraft aircraft, Transform[] nodes)
        {
            T Read<T>(string field) => (T)AccessTools.Field(typeof(PropFan), field).GetValue(stock);
            var sample = Read<AudioSource>("source");
            var outside = Read<AudioClip>("exteriorSound");
            var inside = Read<AudioClip>("interiorSound");
            if (sample == null || outside == null || inside == null || outside == inside)
                throw new InvalidOperationException("The native A-19 interior and exterior propeller clips are incomplete.");

            var driveMarkers = nodes.Where(node => node.name.StartsWith("Engine_", StringComparison.Ordinal) &&
                    node.name.EndsWith("_Contra_Drive", StringComparison.Ordinal))
                .OrderBy(node => aircraft.transform.InverseTransformPoint(node.position).x).ToArray();
            var partField = AccessTools.Field(typeof(Turbofan), "part");
            var engines = aircraft.GetComponentsInChildren<Turbofan>(true);
            var port = engines.SingleOrDefault(engine => partField.GetValue(engine) is UnitPart part && part.name == "engine_L");
            var starboard = engines.SingleOrDefault(engine => partField.GetValue(engine) is UnitPart part && part.name == "engine_R");
            if (driveMarkers.Length != 6 || engines.Length != 2 || port == null || starboard == null ||
                driveMarkers.Take(3).Any(node => aircraft.transform.InverseTransformPoint(node.position).x >= 0f) ||
                driveMarkers.Skip(3).Any(node => aircraft.transform.InverseTransformPoint(node.position).x <= 0f))
                throw new InvalidOperationException("Six modeled propeller audio hubs need three markers per native engine side.");

            var spool = AccessTools.Field(typeof(Turbofan), "turbineSpoolAudio");
            var intake = AccessTools.Field(typeof(Turbofan), "turbineIntakeAudio");
            var afterburners = AccessTools.Field(typeof(JetNozzle), "afterburners");
            var burnerType = AccessTools.Inner(typeof(JetNozzle), "Afterburner");
            var burnerSource = AccessTools.Field(burnerType, "source");
            var distantBurnerSource = AccessTools.Field(burnerType, "distantSource");
            var jetLoops = new HashSet<AudioSource>();
            foreach (var engine in engines)
            {
                if (spool.GetValue(engine) is not AudioSource spoolLoop ||
                    intake.GetValue(engine) is not AudioSource intakeLoop)
                    throw new InvalidOperationException("A Fortress donor turbine audio source is missing.");
                jetLoops.Add(spoolLoop);
                jetLoops.Add(intakeLoop);
            }
            foreach (var nozzle in aircraft.GetComponentsInChildren<JetNozzle>(true))
            {
                if (afterburners.GetValue(nozzle) is not Array burners) continue;
                foreach (var burner in burners)
                {
                    if (burnerSource.GetValue(burner) is AudioSource near) jetLoops.Add(near);
                    if (distantBurnerSource.GetValue(burner) is AudioSource distant) jetLoops.Add(distant);
                }
            }
            if (jetLoops.Any(source => !source.transform.IsChildOf(aircraft.transform)))
                throw new InvalidOperationException("A Fortress jet loop points outside its private aircraft prefab.");
            foreach (var jet in jetLoops)
            {
                // The native turbine and nozzle scripts continue maintaining their references.
                jet.mute = true;
                jet.playOnAwake = false;
            }

            var audio = aircraft.gameObject.AddComponent<FortressPropellerAudio>();
            audio.aircraft = aircraft;
            audio.portEngine = port;
            audio.starboardEngine = starboard;
            audio.exteriorSound = outside;
            audio.interiorSound = inside;
            audio.mutedJets = jetLoops.ToArray();
            audio.volumeBase = Read<float>("volumeBase");
            audio.rpmVolume = Read<float>("rpmVolumePortion");
            audio.loadVolume = Read<float>("aoaVolumePortion");
            audio.pitchScale = Read<float>("pitchMultiplier");
            audio.rpmPitch = Read<float>("rpmPitchPortion");
            audio.loadPitch = Read<float>("aoaPitchPortion");
            audio.propellers = driveMarkers.Select(marker => AttachSource(marker, sample, outside)).ToArray();
            Plugin.Log.LogInfo($"Fortress native propeller audio: donor=CAS1/{stock.name};interior={inside.name};exterior={outside.name};" +
                $"positioned_hubs={audio.propellers.Length};muted_jet_sources={audio.mutedJets.Length};" +
                $"native_pitch={audio.pitchScale:F2}*rpm*({audio.rpmPitch:F2}+{audio.loadPitch:F2}*load);" +
                $"exterior_gain={VolumeGain(false):F2};interior_gain={VolumeGain(true):F2}.");
        }

        private static AudioSource AttachSource(Transform marker, AudioSource sample, AudioClip clip)
        {
            var emitter = new GameObject(marker.name.Replace("_Contra_Drive", "_Propeller_Audio"));
            emitter.transform.SetParent(marker, false);
            var source = emitter.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.loop = true;
            source.clip = clip;
            source.outputAudioMixerGroup = sample.outputAudioMixerGroup;
            source.priority = sample.priority;
            source.spatialBlend = sample.spatialBlend;
            source.spatialize = sample.spatialize;
            source.dopplerLevel = sample.dopplerLevel;
            source.spread = sample.spread;
            source.reverbZoneMix = sample.reverbZoneMix;
            source.minDistance = sample.minDistance;
            source.maxDistance = sample.maxDistance;
            source.rolloffMode = sample.rolloffMode;
            var rolloff = sample.GetCustomCurve(AudioSourceCurveType.CustomRolloff);
            if (sample.rolloffMode == AudioRolloffMode.Custom && rolloff != null)
                source.SetCustomCurve(AudioSourceCurveType.CustomRolloff, rolloff);
            source.volume = 0f;
            return source;
        }

        private void LateUpdate()
        {
            if (aircraft == null || GameManager.IsHeadless) return;
            var camera = SceneSingleton<CameraStateManager>.i;
            bool inCabin = camera != null && camera.followingUnit == aircraft && camera.currentState == camera.cockpitState;
            var clip = inCabin ? interiorSound : exteriorSound;
            float throttle = Mathf.Clamp01(aircraft.GetInputs()?.throttle ?? 0f);
            float gain = VolumeGain(inCabin);
            for (int i = 0; i < propellers.Length; i++)
            {
                var source = propellers[i];
                var engine = i < 3 ? portEngine : starboardEngine;
                float rpm = engine != null ? Mathf.Clamp01(engine.GetRPMRatio()) : 0f;
                if (aircraft.disabled || !float.IsFinite(rpm) || rpm < .015f)
                {
                    if (source.isPlaying) source.Stop();
                    continue;
                }

                float load = EngineLoad(engine, throttle);
                if (source.clip != clip)
                {
                    source.Stop();
                    source.clip = clip;
                }
                source.pitch = pitchScale * rpm * (rpmPitch + loadPitch * load);
                source.volume = EmitterVolume(rpm, load, gain);
                if (!source.isPlaying && !AudioListener.pause)
                {
                    // Stagger loop starts so identical samples do not stack in phase across a wing.
                    source.time = clip.length * ((i + 1f) / (propellers.Length + 1f));
                    source.Play();
                }
            }
        }

        private void OnDisable()
        {
            if (propellers == null) return;
            foreach (var source in propellers)
                if (source != null) source.Stop();
        }

        private static float EngineLoad(Turbofan engine, float throttle)
        {
            float thrust = engine.GetThrustRatio();
            return float.IsFinite(thrust) ? Mathf.Min(throttle, Mathf.Clamp01(thrust)) : 0f;
        }

        private float EmitterVolume(float rpm, float load, float gain) => Mathf.Clamp01(
            (volumeBase + rpmVolume * rpm + loadVolume * load * rpm) * GainPerEmitter * Mathf.InverseLerp(.015f, .16f, rpm) * gain);

        internal bool TryReadLiveAudio(bool inCabin, out float minimumPitch, out string proof)
        {
            minimumPitch = 0f;
            proof = "audio sources unavailable";
            if (aircraft == null || propellers == null || propellers.Length != 6 || mutedJets == null || mutedJets.Length < 2) return false;
            var clip = inCabin ? interiorSound : exteriorSound;
            minimumPitch = propellers.Min(source => source.pitch);
            float gain = VolumeGain(inCabin);
            int audible = propellers.Count(source => source.isPlaying && !source.mute && source.clip == clip);
            int muted = mutedJets.Count(source => source != null && source.mute);
            float throttle = Mathf.Clamp01(aircraft.GetInputs()?.throttle ?? 0f);
            var volumes = new float[propellers.Length];
            float maximumGainError = 0f;
            for (int i = 0; i < propellers.Length; i++)
            {
                var engine = i < 3 ? portEngine : starboardEngine;
                float rpm = Mathf.Clamp01(engine.GetRPMRatio());
                float expected = EmitterVolume(rpm, EngineLoad(engine, throttle), gain);
                volumes[i] = propellers[i].volume;
                maximumGainError = Mathf.Max(maximumGainError, Mathf.Abs(volumes[i] - expected));
            }
            var positions = propellers.Select(source => aircraft.transform.InverseTransformPoint(source.transform.position).x).ToArray();
            bool hubs = propellers.All(source => source.transform.parent.name.EndsWith("_Contra_Drive", StringComparison.Ordinal) &&
                source.transform.localPosition.sqrMagnitude < .00001f) && positions.Take(3).All(x => x < 0f) && positions.Skip(3).All(x => x > 0f);
            proof = $"clip={clip.name};playing_hubs={audible};old_jet_muted={muted}/{mutedJets.Length};hubs_positioned={hubs};" +
                $"min_pitch={minimumPitch:F3};min_rpm={Mathf.Min(portEngine.GetRPMRatio(), starboardEngine.GetRPMRatio()):F3};" +
                $"configured_gain={gain:F2};maximum_volume_error={maximumGainError:F5};" +
                $"six_volumes={string.Join(",", volumes.Select(value => value.ToString("F3")))};" +
                $"lateral_positions_m={string.Join(",", positions.Select(value => value.ToString("F2")))}";
            return audible == 6 && muted == mutedJets.Length && hubs && minimumPitch > 0f && maximumGainError < .01f;
        }
    }
}
