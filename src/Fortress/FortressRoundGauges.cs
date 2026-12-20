using System;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed class FortressRoundGauges : MonoBehaviour
    {
        internal const int NodeKind = 24;
        internal const int Count = 6;
        internal const float Sweep = 270f;
        private static readonly float[] Minimum = { 0f, 0f, -40f, 0f, 0f, 0f };
        private static readonly float[] Maximum = { 1200f, 16f, 40f, 100f, 100f, 100f };

        [SerializeField] private Aircraft aircraft;
        [SerializeField] private Transform[] pointers;
        [SerializeField] private Quaternion[] rest;
        [SerializeField] private Vector3[] axes;
        [SerializeField] private Turbofan[] engines;

        internal static void Configure(Aircraft owner, ModelAsset model, Transform[] nodes)
        {
            var indices = Enumerable.Range(0, model.Nodes.Count).Where(i => model.Nodes[i].Kind == NodeKind)
                .OrderBy(i => model.Nodes[i].Parameter).ToArray();
            if (indices.Length == 0) return;
            var enginePart = AccessTools.Field(typeof(Turbofan), "part");
            var nativeEngines = owner.GetComponentsInChildren<Turbofan>(true);
            var ordered = new[] { "engine_L", "engine_R" }.Select(name => nativeEngines.Single(
                engine => enginePart.GetValue(engine) is UnitPart body && body.name == name)).ToArray();
            if (indices.Length != Count || owner.GetPowerSupply() == null ||
                indices.Where((i, dial) => model.Nodes[i].Parameter != dial || model.Nodes[i].Axis.sqrMagnitude < .99f ||
                    !model.Nodes.Exists(node => node.Parent == i && node.Material?.name == "DFB_Gauge_Needle")).Any())
                throw new InvalidOperationException("Fortress needs six independent native-backed instrument pointers.");
            var gauges = owner.gameObject.AddComponent<FortressRoundGauges>();
            gauges.aircraft = owner;
            gauges.engines = ordered;
            gauges.pointers = indices.Select(i => nodes[i]).ToArray();
            gauges.rest = indices.Select(i => model.Nodes[i].Rotation).ToArray();
            gauges.axes = indices.Select(i => model.Nodes[i].Axis.normalized).ToArray();
            Plugin.Log.LogInfo("Fortress analog instruments: six independent pointers; TAS, MSL, climb, left/right RPM and capacitor.");
        }

        private void LateUpdate()
        {
            if (aircraft == null || pointers?.Length != Count || rest?.Length != Count || axes?.Length != Count ||
                engines?.Length != 2 || aircraft.CockpitRB() == null) return;
            var body = aircraft.CockpitRB();
            float tas = (body.velocity - aircraft.GetWindVelocity()).magnitude * 3.6f;
            SetAngle(0, tas);
            SetAngle(1, aircraft.GlobalPosition().y * .001f);
            SetAngle(2, body.velocity.y);
            SetAngle(3, EnginePercent(engines[0]));
            SetAngle(4, EnginePercent(engines[1]));
            SetAngle(5, (aircraft.GetPowerSupply()?.GetCharge() ?? 0f) * 100f);
        }

        private static float EnginePercent(Turbofan engine) =>
            engine == null || engine.GetMaxRPM() <= 0f ? 0f : engine.GetRPM() * 100f / engine.GetMaxRPM();

        private void SetAngle(int dial, float value)
        {
            if (pointers[dial] == null || !float.IsFinite(value)) return;
            pointers[dial].localRotation = Rotation(dial, value);
        }

        private Quaternion Rotation(int dial, float value) =>
            rest[dial] * Quaternion.AngleAxis(-Sweep * Mathf.InverseLerp(Minimum[dial], Maximum[dial], value), axes[dial]);

        internal bool TryMeasure(int dial, float nativeValue, out float degrees, out float error)
        {
            degrees = error = float.NaN;
            if (pointers?.Length != Count || rest?.Length != Count || axes?.Length != Count || pointers[dial] == null ||
                !float.IsFinite(nativeValue)) return false;
            var actual = pointers[dial].localRotation;
            var rotation = Quaternion.Inverse(rest[dial]) * actual;
            float along = Vector3.Dot(new Vector3(rotation.x, rotation.y, rotation.z), axes[dial]);
            degrees = Mathf.Repeat(-2f * Mathf.Atan2(along, rotation.w) * Mathf.Rad2Deg + .001f, 360f) - .001f;
            error = Quaternion.Angle(actual, Rotation(dial, nativeValue));
            return pointers[dial].GetComponentsInChildren<MeshRenderer>().Any(renderer => renderer.enabled &&
                renderer.sharedMaterial?.name == "DFB_Gauge_Needle");
        }
    }
}
