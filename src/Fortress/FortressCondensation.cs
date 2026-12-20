using System;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace DFB.Fortress
{
    // Visual effect on the six modeled outlets. The two stock propulsion groups
    // remain authoritative for spool state and flight physics.
    public sealed class FortressCondensation : MonoBehaviour
    {
        private const float AirspeedThreshold = 40f;
        private const float SpoolThreshold = .55f;
        private const float DefaultStartMsl = 3500f;
        private const float DefaultFullMsl = 4500f;
        private const float DefaultRate = 60f;
        private const float TrailWidthScale = 1.12f;
        private const float MinimumRateFraction = .60f;
        private const float MaximumTrailSeparationSpeed = 46f;
        private const float NacelleOutletOffset = (243.7f - 24.5f) * (100f / 2140f);
        private const float NacelleOutletDrop = 24.827955f * (100f / 2140f);
        private const string TbmKey = "BallisticMissile1_single";
        private static readonly System.Reflection.FieldInfo Motors = AccessTools.Field(typeof(Missile), "motors");
        private static readonly System.Reflection.FieldInfo TrailSystem = AccessTools.Field(typeof(TrailEmitter), "trailSystem");
        private static readonly System.Reflection.FieldInfo Emitters = AccessTools.Field(typeof(VaporEffect), "emitters");
        private static readonly System.Reflection.FieldInfo Contrail = AccessTools.Field(typeof(VaporEmitter), "contrail");
        private static ConfigEntry<float> startAltitude, fullAltitude, emissionRate;

        [SerializeField] private Aircraft aircraft;
        [SerializeField] private Turbofan portEngine, starboardEngine;
        [SerializeField] private Transform[] outlets;
        [SerializeField] private ParticleSystem[] particles;

        private bool initialized;
        private float emitCarry;
        private readonly int[] emittedByOutlet = new int[6];
        private readonly Vector3[] lastOutletPositions = new Vector3[6];
        private readonly bool[] previousOutlets = new bool[6];
        internal int ActiveEmissionGroups { get; private set; }
        internal int VisibleParticles => particles?.Sum(puff => puff == null ? 0 : puff.particleCount) ?? 0;
        internal int ReadEmittedParticles(int outlet) => emittedByOutlet[outlet];
        internal float Density { get; private set; }
        internal float LowestRpm => portEngine != null && starboardEngine != null ?
            Mathf.Min(portEngine.GetRPMRatio(), starboardEngine.GetRPMRatio()) : 0f;
        internal bool FlightConditionsReady => aircraft != null && aircraft.speed > AirspeedThreshold &&
            LowestRpm > SpoolThreshold;
        internal static float StartMsl => startAltitude?.Value ?? DefaultStartMsl;
        internal static float FullDensityMsl => Mathf.Max(StartMsl, fullAltitude?.Value ?? DefaultFullMsl);
        internal static float MaximumRate => emissionRate?.Value ?? DefaultRate;

        internal static void BindSettings(ConfigFile config)
        {
            const string section = "Fortress Condensation";
            startAltitude = config.Bind(section, "StartAltitudeMetersMSL", DefaultStartMsl,
                new ConfigDescription("Lowest altitude in meters above mean sea level for white exhaust vapor.",
                    new AcceptableValueRange<float>(0f, 18000f)));
            fullAltitude = config.Bind(section, "FullDensityAltitudeMetersMSL", DefaultFullMsl,
                new ConfigDescription("Altitude in meters above mean sea level for full density. Match the start altitude for immediate full density.",
                    new AcceptableValueRange<float>(100f, 22000f)));
            // BepInEx persists defaults as values. Update both parts of an older
            // default pair in one save and preserve customized ramps.
            var rampMigrated = config.Bind("Fortress Config Migration", "CondensationDensityRampMigrated", false,
                "Records the upgrade to the default exhaust cloud ramp between 3,500 and 4,500 meters.");
            if (!rampMigrated.Value)
            {
                bool autoSave = config.SaveOnConfigSet;
                config.SaveOnConfigSet = false;
                try
                {
                    bool oldThreshold = startAltitude.Value == 3500f && fullAltitude.Value == 3500f;
                    bool oldRamp = (startAltitude.Value == 3900f || startAltitude.Value == 4500f) && fullAltitude.Value == 6000f;
                    if (oldThreshold || oldRamp)
                    {
                        startAltitude.Value = DefaultStartMsl;
                        fullAltitude.Value = DefaultFullMsl;
                    }
                    rampMigrated.Value = true;
                }
                finally { config.SaveOnConfigSet = autoSave; }
                if (autoSave) config.Save();
            }
            emissionRate = config.Bind(section, "ParticlesPerSecondPerOutlet", DefaultRate,
                new ConfigDescription("Particle emission per nacelle at full cloud density and sufficient engine RPM.",
                    new AcceptableValueRange<float>(20f, 110f)));
        }

        private void Start() => InitializeEmitter();

        private bool InitializeEmitter()
        {
            if (initialized) return true;
            if (particles == null || Datum.origin == null) return false;
            foreach (var trail in particles)
            {
                var main = trail.main;
                main.simulationSpace = ParticleSystemSimulationSpace.Custom;
                main.customSimulationSpace = Datum.origin;
                trail.Play(withChildren: false);
            }
            initialized = true;
            return true;
        }

        private bool SpoolReady(Turbofan engine)
        {
            if (engine == null || !aircraft.engineStates.Contains(engine)) return false;
            float ratio = engine.GetRPMRatio();
            return float.IsFinite(ratio) && ratio > SpoolThreshold;
        }

        private void ResetEmission()
        {
            emitCarry = 0f;
            Array.Clear(previousOutlets, 0, previousOutlets.Length);
        }

        internal static float DensityAtAltitude(float altitude)
        {
            float start = StartMsl;
            if (!float.IsFinite(altitude) || altitude < start) return 0f;
            float full = FullDensityMsl;
            return altitude >= full ? 1f : Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(start, full, altitude));
        }

        internal static float EmissionRateAtDensity(float density) => Mathf.Lerp(MinimumRateFraction, 1f, density) * MaximumRate;

        private void FixedUpdate()
        {
            ActiveEmissionGroups = 0;
            Density = 0f;
            if (!InitializeEmitter() || aircraft == null || aircraft.disabled || aircraft.rb == null ||
                aircraft.speed <= AirspeedThreshold)
            {
                ResetEmission();
                return;
            }

            float density = DensityAtAltitude(aircraft.transform.GlobalPosition().y);
            if (density <= 0f)
            {
                ResetEmission();
                return;
            }
            bool port = SpoolReady(portEngine);
            bool starboard = SpoolReady(starboardEngine);
            if (!port && !starboard)
            {
                ResetEmission();
                return;
            }
            ActiveEmissionGroups = (port ? 3 : 0) + (starboard ? 3 : 0);
            Density = density;
            // Keep the ribbon sampled at its faint edge as well as at full opacity.
            float interval = EmissionRateAtDensity(Density) * Time.fixedDeltaTime;
            float carryAtStart = emitCarry;
            int amount = Mathf.FloorToInt(carryAtStart + interval);
            emitCarry = carryAtStart + interval - amount;
            Vector3 flightVelocity = aircraft.rb.velocity;
            float groundSpeed = flightVelocity.magnitude;
            float separationSpeed = Mathf.Min(groundSpeed, Mathf.Clamp(groundSpeed * .36f, 9f, MaximumTrailSeparationSpeed));
            Vector3 trailVelocity = groundSpeed > .01f ? flightVelocity * (1f - separationSpeed / groundSpeed) : Vector3.zero;
            var puff = new ParticleSystem.EmitParams
            {
                applyShapeToPosition = false,
                velocity = trailVelocity,
                startColor = new Color(1f, 1f, 1f, .94f * Mathf.Sqrt(Density))
            };

            // Interpolate the nozzle path when the emission clock ticks twice
            // during one physics step. Existing puffs keep their own direction
            // in Datum space when the aircraft turns.
            for (int i = 0; i < outlets.Length; i++)
            {
                if (!(i < 3 ? port : starboard) || outlets[i] == null)
                {
                    previousOutlets[i] = false;
                    continue;
                }

                Vector3 current = outlets[i].position.ToGlobalPosition().AsVector3();
                Vector3 previous = previousOutlets[i] ? lastOutletPositions[i] : current;
                for (int sample = 0; sample < amount; sample++)
                {
                    float stepFraction = Mathf.Clamp01((sample + 1f - carryAtStart) / interval);
                    float elapsedSinceEmission = (1f - stepFraction) * Time.fixedDeltaTime;
                    puff.position = Vector3.Lerp(previous, current, stepFraction) + trailVelocity * elapsedSinceEmission;
                    particles[i].Emit(puff, 1);
                }
                lastOutletPositions[i] = current;
                previousOutlets[i] = true;
                emittedByOutlet[i] += amount;
            }
        }

        internal static void Configure(Encyclopedia encyclopedia, Aircraft aircraft, Transform[] nodes)
        {
            var sample = FindTbmSecondStageTrail(encyclopedia);
            bool secondStage = sample != null;
            string donor = secondStage ? "Piledriver TBM sustainer (second stage)" : "Darkreach vapor fallback";
            if (sample == null)
            {
                sample = FindNativeVapor(aircraft.gameObject)?.particles;
                foreach (string key in new[] { "CAS1", "Fighter1", "SmallFighter1", "Multirole1", "FastBomber1" })
                {
                    if (sample != null) break;
                    var def = encyclopedia.aircraft.FirstOrDefault(candidate => candidate?.jsonKey == key);
                    if (def?.unitPrefab == null) continue;
                    sample = FindNativeVapor(def.unitPrefab)?.particles;
                    if (sample != null) donor = key + " vapor fallback";
                }
            }
            if (sample == null)
            {
                Plugin.Log.LogWarning("Fortress exhaust visual has no reusable native particle system.");
                return;
            }

            var drives = nodes.Where(node => node.name.StartsWith("Engine_", StringComparison.Ordinal) &&
                node.name.EndsWith("_Contra_Drive", StringComparison.Ordinal)).OrderBy(node =>
                    aircraft.transform.InverseTransformPoint(node.position).x).ToArray();
            var enginePart = AccessTools.Field(typeof(Turbofan), "part");
            var engines = aircraft.GetComponentsInChildren<Turbofan>(true).Select(engine =>
                (Engine: engine, Part: enginePart?.GetValue(engine) as UnitPart)).ToArray();
            var port = engines.SingleOrDefault(item => item.Part != null && item.Part.name == "engine_L");
            var starboard = engines.SingleOrDefault(item => item.Part != null && item.Part.name == "engine_R");
            if (drives.Length != 6 || engines.Length != 2 || port.Engine == null || starboard.Engine == null ||
                aircraft.transform.InverseTransformPoint(drives[2].position).x >= 0f ||
                aircraft.transform.InverseTransformPoint(drives[3].position).x <= 0f)
                throw new InvalidOperationException("Fortress condensation needs three modeled outlets per native engine side.");

            var effect = aircraft.gameObject.AddComponent<FortressCondensation>();
            effect.aircraft = aircraft;
            effect.portEngine = port.Engine;
            effect.starboardEngine = starboard.Engine;
            effect.outlets = drives.Select(drive =>
            {
                string markerName = drive.name.Replace("_Contra_Drive", "_Vapor_Outlet_Marker");
                var marker = nodes.SingleOrDefault(node => node.name == markerName);
                if (marker != null) return marker;
                var outlet = new GameObject(drive.name.Replace("_Contra_Drive", "_Vapor_Outlet")).transform;
                outlet.SetParent(drive, false);
                outlet.position = drive.position - aircraft.transform.forward * NacelleOutletOffset - aircraft.transform.up * NacelleOutletDrop;
                return outlet;
            }).ToArray();

            var streams = new ParticleSystem[effect.outlets.Length];
            for (int i = 0; i < streams.Length; i++)
                streams[i] = CreateStream(sample, aircraft.transform, secondStage, i);
            effect.particles = streams;

            var materialNames = streams[0].GetComponent<ParticleSystemRenderer>().sharedMaterials
                .Where(material => material != null).Select(material => material.name);
            var primary = streams[0];
            Plugin.Log.LogInfo($"Fortress condensation: {donor}; authored_markers={effect.outlets.Count(outlet => outlet.name.EndsWith("_Vapor_Outlet_Marker", StringComparison.Ordinal))}; " +
                $"start_msl_m={StartMsl:F0};full_density_msl_m={FullDensityMsl:F0};per_outlet_hz={MaximumRate:F0};" +
                $"source_system={sample.name};source_materials={string.Join(",", materialNames)};tbm_stage2={secondStage};" +
                $"stock_ribbon={primary.trails.enabled};independent_streams={streams.Length};inertial_motion=True;" +
                $"culling={primary.main.cullingMode};capacity_per_outlet={primary.main.maxParticles};ribbons_per_outlet={primary.trails.ribbonCount};" +
                $"trail_width_scale={TrailWidthScale:F2}.");
        }

        private static ParticleSystem CreateStream(ParticleSystem sample, Transform parent, bool secondStage, int index)
        {
            var particles = UnityEngine.Object.Instantiate(sample, parent, false);
            particles.name = $"DFB_Engine_Condensation_{index + 1}";
            particles.transform.localPosition = Vector3.zero;
            particles.transform.localRotation = Quaternion.identity;
            particles.transform.localScale = Vector3.one;
            foreach (var behaviour in particles.GetComponentsInChildren<Behaviour>(true)) behaviour.enabled = false;
            foreach (Transform child in particles.transform) child.gameObject.SetActive(false);
            var renderer = particles.GetComponent<ParticleSystemRenderer>();
            renderer.enabled = true;
            if (!secondStage) renderer.alignment = ParticleSystemRenderSpace.View;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            particles.gameObject.SetActive(true);
            particles.Stop(withChildren: true, stopBehavior: ParticleSystemStopBehavior.StopEmittingAndClear);

            var main = particles.main;
            main.playOnAwake = false;
            main.loop = true;
            main.prewarm = false;
            main.startDelay = 0f;
            main.simulationSpeed = 1f;
            main.cullingMode = ParticleSystemCullingMode.AlwaysSimulate;
            main.ringBufferMode = ParticleSystemRingBufferMode.Disabled;
            // The TBM's ribbon particles carry the texture, shader and fade profile.
            // Budget for every live sample even at the maximum configurable density.
            float lifetime = secondStage ? Mathf.Clamp(main.startLifetimeMultiplier, 6f, 14f) : 6.35f;
            main.maxParticles = Mathf.CeilToInt(MaximumRate * (lifetime + .5f)) + 2;
            main.startLifetime = new ParticleSystem.MinMaxCurve(lifetime * .89f, lifetime);
            main.startSize3D = false;
            float size = (secondStage ? Mathf.Clamp(main.startSizeMultiplier, 1.50f, 3.75f) : 1.50f) * TrailWidthScale;
            main.startSize = new ParticleSystem.MinMaxCurve(size * .64f, size);
            main.startSpeed = 0f;
            main.gravityModifier = 0f;
            var emission = particles.emission;
            emission.enabled = false;
            var shape = particles.shape;
            shape.enabled = false;
            var inheritVelocity = particles.inheritVelocity;
            inheritVelocity.enabled = false;
            var velocity = particles.velocityOverLifetime;
            velocity.enabled = false;
            var force = particles.forceOverLifetime;
            force.enabled = false;
            var externalForces = particles.externalForces;
            externalForces.enabled = false;
            var noise = particles.noise;
            noise.enabled = false;
            var limitVelocity = particles.limitVelocityOverLifetime;
            limitVelocity.enabled = false;
            var rotation = particles.rotationOverLifetime;
            rotation.enabled = false;
            var rotationBySpeed = particles.rotationBySpeed;
            rotationBySpeed.enabled = false;
            var collision = particles.collision;
            collision.enabled = false;
            var trails = particles.trails;
            trails.enabled = secondStage;
            if (secondStage)
            {
                trails.mode = ParticleSystemTrailMode.Ribbon;
                trails.ratio = 1f;
                trails.ribbonCount = 1;
                trails.splitSubEmitterRibbons = false;
                trails.attachRibbonsToTransform = false;
                trails.textureMode = ParticleSystemTrailTextureMode.Stretch;
                if (!trails.sizeAffectsWidth) trails.widthOverTrailMultiplier *= TrailWidthScale;
            }
            var subEmitters = particles.subEmitters;
            subEmitters.enabled = false;

            if (!secondStage)
            {
                var white = new Gradient();
                white.SetKeys(new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                    new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(.53f, .14f),
                        new GradientAlphaKey(.34f, .55f), new GradientAlphaKey(0f, 1f) });
                var fade = particles.colorOverLifetime;
                fade.enabled = true;
                fade.color = white;
                var expansion = particles.sizeOverLifetime;
                expansion.enabled = true;
                expansion.separateAxes = false;
                expansion.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, .72f, 1f, 2.75f));
            }
            return particles;
        }

        private static ParticleSystem FindTbmSecondStageTrail(Encyclopedia encyclopedia)
        {
            var stock = encyclopedia.weaponMounts.FirstOrDefault(mount => mount?.jsonKey == TbmKey);
            var missile = stock?.info?.weaponPrefab?.GetComponent<Missile>();
            var motors = missile == null ? null : Motors?.GetValue(missile) as Array;
            if (motors == null || motors.Length == 0) return null;
            // The stock Piledriver's launch booster is a separate object and gates
            // MotorThrust through boosterIsAttached. Its missile prefab holds the sustainer.
            object stage = motors.GetValue(motors.Length == 1 ? 0 : 1);
            if (stage == null) return null;
            var trailEmitters = AccessTools.Field(stage.GetType(), "trailEmitters")?.GetValue(stage) as TrailEmitter[];
            foreach (var emitter in trailEmitters ?? Array.Empty<TrailEmitter>())
            {
                var trail = emitter == null ? null : TrailSystem?.GetValue(emitter) as ParticleSystem;
                if (IsTrailSystem(trail)) return trail;
            }

            var particles = AccessTools.Field(stage.GetType(), "particleSystems")?.GetValue(stage) as ParticleSystem[];
            var matching = (particles ?? Array.Empty<ParticleSystem>()).FirstOrDefault(p => IsTrailSystem(p) &&
                (p.name.IndexOf("trail", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 p.name.IndexOf("smoke", StringComparison.OrdinalIgnoreCase) >= 0));
            if (matching == null)
                Plugin.Log.LogWarning($"Fortress stage-2 TBM has no visible trail in the installed prefab. Emitters: {trailEmitters?.Length ?? 0}; " +
                    $"particle systems: {string.Join(", ", (particles ?? Array.Empty<ParticleSystem>()).Where(p => p != null).Select(p => p.name))}.");
            return matching;
        }

        private static bool IsTrailSystem(ParticleSystem particles) => particles != null &&
            particles.TryGetComponent<ParticleSystemRenderer>(out var renderer) && renderer.sharedMaterial != null;

        private static VaporEmitter FindNativeVapor(GameObject root) =>
            Emitters == null || Contrail == null ? null : root.GetComponentsInChildren<VaporEffect>(true)
                .SelectMany(component => Emitters.GetValue(component) as VaporEmitter[] ?? Array.Empty<VaporEmitter>())
                .Where(candidate => candidate?.particles != null && candidate.particles.TryGetComponent<ParticleSystemRenderer>(out var renderer) &&
                    renderer.sharedMaterial != null)
                .OrderByDescending(candidate => (bool)Contrail.GetValue(candidate))
                .FirstOrDefault();
    }
}
