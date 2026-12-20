using System;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed class FortressPropellerMotion : MonoBehaviour
    {
        private const float DefaultVisualMultiplier = 1f;
        private static ConfigEntry<float> visualMultiplier;
        internal static float VisualMultiplier => visualMultiplier?.Value ?? DefaultVisualMultiplier;

        [SerializeField] private Transform[] pivots;
        [SerializeField] private Quaternion[] restRotations;
        [SerializeField] private Vector3[] axes;
        [SerializeField] private float[] handedness;
        [SerializeField] private Turbofan[] engines;
        [SerializeField] private float nativeNominalRpm;
        [SerializeField] private FortressPropellerDisplay propellerDisplay;
        private float[] phases;
        internal float MaximumVisualRpm => nativeNominalRpm * VisualMultiplier;

        internal static void BindSettings(ConfigFile config)
        {
            visualMultiplier = config.Bind("Fortress Propellers", "VisualRpmMultiplier", DefaultVisualMultiplier,
                new ConfigDescription("Visual speed relative to the stock A-19's nominal propeller RPM. Engine simulation and audio keep the Fortress's native engine spool.",
                    new AcceptableValueRange<float>(.75f, 2.5f)));
        }

        internal static PropFan ReadStockPropeller(Encyclopedia encyclopedia)
        {
            var a19 = encyclopedia.aircraft.FirstOrDefault(definition => definition?.jsonKey == "CAS1")?.unitPrefab;
            return a19?.GetComponentsInChildren<PropFan>(true).FirstOrDefault(propeller => propeller.name == "hub_L") ??
                throw new InvalidOperationException("The native A-19 propeller is unavailable.");
        }

        internal static void Configure(PropFan stock, Aircraft aircraft, ModelAsset model, Transform[] nodes)
        {
            var part = AccessTools.Field(typeof(Turbofan), "part");
            var engines = aircraft.GetComponentsInChildren<Turbofan>(true);
            var port = engines.Single(engine => part.GetValue(engine) is UnitPart body && body.name == "engine_L");
            var starboard = engines.Single(engine => part.GetValue(engine) is UnitPart body && body.name == "engine_R");
            var indices = Enumerable.Range(0, model.Nodes.Count).Where(index => model.Nodes[index].Kind == 1).ToArray();
            if (indices.Length != 12) throw new InvalidOperationException("Fortress needs exactly twelve native-coupled visual propeller stages.");

            var motion = aircraft.gameObject.AddComponent<FortressPropellerMotion>();
            motion.nativeNominalRpm = (float)AccessTools.Field(typeof(PropFan), "nominalRPM").GetValue(stock);
            if (!float.IsFinite(motion.nativeNominalRpm) || motion.nativeNominalRpm <= 0f)
                throw new InvalidOperationException("The A-19 has no valid nominal propeller RPM.");
            motion.propellerDisplay = FortressPropellerDisplay.Configure(stock, aircraft, model, nodes, indices);
            motion.pivots = new Transform[indices.Length];
            motion.restRotations = new Quaternion[indices.Length];
            motion.axes = new Vector3[indices.Length];
            motion.handedness = new float[indices.Length];
            motion.engines = new Turbofan[indices.Length];
            for (int stage = 0; stage < indices.Length; stage++)
            {
                int index = indices[stage];
                var node = model.Nodes[index];
                var pivot = nodes[index];
                if (!Mathf.Approximately(Mathf.Abs(node.Parameter), 1f) || node.Axis.sqrMagnitude < .99f)
                    throw new InvalidOperationException("Invalid Fortress propeller axis or direction: " + pivot.name);

                motion.pivots[stage] = pivot;
                motion.restRotations[stage] = node.Rotation;
                motion.axes[stage] = node.Axis.normalized;
                motion.handedness[stage] = node.Parameter;
                motion.engines[stage] = aircraft.transform.InverseTransformPoint(pivot.position).x < 0f ? port : starboard;
            }

            Plugin.Log.LogInfo($"Fortress propeller motion: stages={motion.pivots.Length};" +
                $"stock_nominal_rpm={motion.nativeNominalRpm:F0};max_visual_rpm={motion.MaximumVisualRpm:F0};visual_multiplier={VisualMultiplier:F2};" +
                "authored_meshes_and_materials=True;native_engine_rpm_and_audio_retained=True.");
        }

        private void Awake()
        {
            if (pivots?.Length != 12 || restRotations?.Length != pivots.Length || axes?.Length != pivots.Length ||
                handedness?.Length != pivots.Length || engines?.Length != pivots.Length ||
                pivots.Any(pivot => pivot == null) || engines.Any(engine => engine == null) || propellerDisplay == null || nativeNominalRpm <= 0f)
            {
                Plugin.Log.LogError("Fortress propeller motion stage bindings are missing on the spawned aircraft.");
                enabled = false;
                return;
            }
            phases = new float[pivots.Length];
        }

        private static float EngineRatio(Turbofan engine)
        {
            float ratio = engine != null && engine.isActiveAndEnabled ? engine.GetRPMRatio() : 0f;
            return float.IsFinite(ratio) ? Mathf.Clamp01(ratio) : 0f;
        }

        internal float VisualRpmAt(Transform rotorPivot)
        {
            int index = phases == null ? -1 : Array.IndexOf(pivots, rotorPivot);
            return index < 0 ? 0f : MaximumVisualRpm * EngineRatio(engines[index]);
        }

        private void LateUpdate()
        {
            if (phases == null || TimeScaleManager.Scale == 0f) return;
            float stepDegrees = Time.deltaTime * MaximumVisualRpm * 6f;
            for (int i = 0; i < pivots.Length; i++)
            {
                var engine = engines[i];
                float ratio = EngineRatio(engine);
                phases[i] = Mathf.Repeat(phases[i] + stepDegrees * ratio * handedness[i], 360f);
                pivots[i].localRotation = restRotations[i] * Quaternion.AngleAxis(phases[i], axes[i]);
                float idleRatio = engine != null ? engine.GetMinRPM() / engine.GetMaxRPM() : 0f;
                propellerDisplay.SetStage(i, Mathf.InverseLerp(idleRatio, 1f, ratio));
            }
        }
    }
}
