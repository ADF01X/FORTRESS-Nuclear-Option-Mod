using System;
using System.Collections;
using System.Linq;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private float? parkedCanardDemand;

        private IEnumerator VerifyNativeForeplaneMotion(Action<bool> completed)
        {
            var fixture = aircraft;
            var animator = fixture.GetComponent<AirframeAnimator>();
            var nodes = AircraftRegistry.Model.Nodes.Where(node => node.Kind == 9).OrderBy(node => node.Name).ToArray();
            var transforms = fixture.GetComponentsInChildren<Transform>(true).ToLookup(transform => transform.name);
            var pivotCounts = nodes.Select(node => transforms[node.Name].Count()).ToArray();
            var foreplanes = nodes.Select((node, index) => pivotCounts[index] == 1 ? transforms[node.Name].First() : null).ToArray();
            // The game's complex-physics setup unparents AeroParts when it creates their rigidbodies.
            var liftParts = fixture.GetAllParts().OfType<AeroPart>().Where(part => part != null &&
                part.parentUnit == fixture && !part.IsDetached() && (part.name == "intake_R" || part.name == "intake_L")).ToArray();
            var visibleSkins = foreplanes.Select(pivot => pivot == null ? 0 :
                pivot.GetComponentsInChildren<MeshRenderer>().Count(renderer => renderer.enabled)).ToArray();
            var nativeBindings = foreplanes.Select(pivot => pivot == null ? 0 :
                liftParts.Count(part => part.LiftNormal == pivot)).ToArray();
            var fixedSkins = nodes.Select(node =>
            {
                string prefix = "Canard_Fixed_Root_" + node.Name.Substring(node.Name.LastIndexOf('_') + 1) + "_";
                return AircraftRegistry.Model.Nodes.Where(part => part.Parent == 0 &&
                        part.Mesh != null && part.Name.StartsWith(prefix, StringComparison.Ordinal))
                    .SelectMany(part => transforms[part.Name])
                    .Where(part => part.TryGetComponent<MeshRenderer>(out var renderer) && renderer.enabled).ToArray();
            }).ToArray();
            bool requiresFixedPair = envelopeReview || fixedSkins.Any(skins => skins.Length > 0);
            var staticSkins = fixedSkins.SelectMany(skins => skins).ToArray();
            var staticLocations = staticSkins.Select(skin => skin.localPosition).ToArray();
            var staticRotations = staticSkins.Select(skin => skin.localRotation).ToArray();
            bool animatorReady = animator != null && animator.isActiveAndEnabled;
            bool valid = animatorReady && fixture.LocalSim && nodes.Length == 2 &&
                liftParts.Length == 2 && liftParts.Select(part => part.name).Distinct().Count() == 2 &&
                visibleSkins.All(count => count > 0) && nativeBindings.All(count => count == 1) &&
                (!requiresFixedPair || fixedSkins.All(skins => skins.Length > 0) &&
                    staticSkins.All(skin => foreplanes.All(pivot => pivot != null && !skin.IsChildOf(pivot))));
            if (!valid)
            {
                string bindings = string.Join(",", liftParts.Select(part => $"{part.name}:{part.LiftNormal?.name ?? "(none)"}"));
                Record("native_foreplane_motion", $"FAIL;animator_active={animatorReady};local_sim={fixture.LocalSim};" +
                    $"nodes={nodes.Length};pivot_matches={string.Join(",", pivotCounts)};visible_skin_counts={string.Join(",", visibleSkins)};" +
                    $"native_lift_bindings={string.Join(",", nativeBindings)};owned_aero_parts={bindings};" +
                    $"fixed_batches={string.Join(",", fixedSkins.Select(skins => skins.Length))}");
                completed(false);
                yield break;
            }

            var neutralPositions = foreplanes.Select(pivot => pivot.localPosition).ToArray();
            float worstTravelSeconds = 2f * nodes.Max(node => Mathf.Abs(node.Parameter)) / AirframeAnimator.CanardSpeedDegPerSecond;
            try
            {
                foreach (float demand in new[] { -1f, 1f, 0f })
                {
                    parkedCanardDemand = demand;
                    float deadline = Time.realtimeSinceStartup + Mathf.Max(2f, worstTravelSeconds + .75f);
                    bool followed = false;
                    float[] angles = new float[2];
                    float filtered = 0f;
                    do
                    {
                        yield return new WaitForFixedUpdate();
                        if (aircraft != fixture || !CanUseParkedFixture()) break;
                        filtered = animator.LastCanardPitchInput;
                        bool bothAligned = true;
                        for (int i = 0; i < foreplanes.Length; i++)
                        {
                            var pivot = foreplanes[i];
                            var node = nodes[i];
                            angles[i] = SignedRotorStep(node.Rotation, pivot.localRotation, node.Axis.normalized, out float axisError);
                            bothAligned &= Mathf.Abs(angles[i] - filtered * node.Parameter) < .7f &&
                                (pivot.localPosition - neutralPositions[i]).sqrMagnitude < 1e-8f && axisError < .003f;
                        }
                        for (int i = 0; i < staticSkins.Length; i++)
                            bothAligned &= (staticSkins[i].localPosition - staticLocations[i]).sqrMagnitude < 1e-8f &&
                                Quaternion.Angle(staticSkins[i].localRotation, staticRotations[i]) < .05f;
                        bool sufficientCommand = demand == 0f ? Mathf.Abs(filtered) < .06f :
                            filtered * demand > .33f && angles.All(angle => Mathf.Abs(angle) > 5f);
                        followed = bothAligned && sufficientCommand && Mathf.Abs(angles[0] - angles[1]) < .05f;
                    } while (!followed && Time.realtimeSinceStartup < deadline);
                    Record("native_foreplane_pose", $"raw_pitch={demand:F1};native_filtered_pitch={filtered:F3};" +
                        $"left_deg={angles[0]:F3};right_deg={angles[1]:F3};radar_alt_m={fixture.radarAlt:F2};followed={followed}");
                    if (!followed) { valid = false; break; }
                }
            }
            finally { parkedCanardDemand = null; }
            Record("native_foreplane_motion", $"{(valid ? "PASS_TWO_VISIBLE_PIVOTS_AND_NATIVE_LIFT" : "FAIL")};" +
                $"limits_deg={Mathf.Abs(nodes[0].Parameter):F1}/{Mathf.Abs(nodes[1].Parameter):F1};full_commands_and_center_checked=True;" +
                $"fixed_batches={string.Join(",", fixedSkins.Select(skins => skins.Length))};fixed_batch_motion_check={requiresFixedPair && valid}");
            completed(valid);
        }
    }
}
