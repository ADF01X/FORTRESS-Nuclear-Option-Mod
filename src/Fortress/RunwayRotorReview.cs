using System;
using System.Collections;
using System.Linq;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private const float RotorTestTimeoutSeconds = 12f;

        private sealed class RotorSample
        {
            internal ModelAsset.Node Node;
            internal Transform Pivot, Drive;
            internal Vector3 Axis, Position, DrivePosition;
            internal Quaternion Previous, DriveRotation;
            internal float SignedDegrees;
        }

        private static float SignedRotorStep(Quaternion previous, Quaternion current, Vector3 axis, out float axisError)
        {
            var rotation = Quaternion.Inverse(previous) * current;
            var vector = new Vector3(rotation.x, rotation.y, rotation.z);
            float projection = Vector3.Dot(vector, axis);
            axisError = (vector - projection * axis).magnitude;
            if (rotation.w < 0f) projection = -projection;
            return 2f * Mathf.Atan2(projection, Mathf.Abs(rotation.w)) * Mathf.Rad2Deg;
        }

        private static bool RotorRootsStable(RotorSample sample) =>
            sample.Pivot != null && sample.Drive != null && sample.Pivot.parent == sample.Drive &&
            (sample.Pivot.localPosition - sample.Position).sqrMagnitude < 1e-8f &&
            (sample.Drive.localPosition - sample.DrivePosition).sqrMagnitude < 1e-8f &&
            Quaternion.Angle(sample.Drive.localRotation, sample.DriveRotation) < .1f;

        private RotorSample[] FindReviewRotors(Aircraft fixture)
        {
            var model = AircraftRegistry.Model;
            if (!IsUnownedReviewAircraft(fixture) || model == null) return Array.Empty<RotorSample>();

            var transforms = fixture.GetComponentsInChildren<Transform>(true).ToLookup(transform => transform.name);
            var nodes = model.Nodes.Where(node => node.Kind == 1).ToLookup(node => node.Name);
            if (nodes.Count != 12) return Array.Empty<RotorSample>();

            var rotors = new RotorSample[12];
            for (int engine = 1; engine <= 6; engine++)
            {
                for (int stage = 0; stage < 2; stage++)
                {
                    string rotorName = $"Engine_{engine:00}_Rotor_{(stage == 0 ? "Front" : "Rear")}";
                    if (nodes[rotorName].Count() != 1 || transforms[rotorName].Count() != 1)
                        return Array.Empty<RotorSample>();

                    var node = nodes[rotorName].Single();
                    var pivot = transforms[rotorName].Single();
                    var drive = pivot.parent;
                    int index = (engine - 1) * 2 + stage;
                    if (drive == null || node.Parameter != (stage == 0 ? 1f : -1f) ||
                        Mathf.Abs(node.Axis.sqrMagnitude - 1f) > .002f ||
                        (stage == 1 && rotors[index - 1].Drive != drive) ||
                        (pivot.localPosition - node.Position).sqrMagnitude > 1e-6f ||
                        pivot.GetComponentInChildren<MeshFilter>(true) == null)
                        return Array.Empty<RotorSample>();

                    rotors[index] = new RotorSample
                    {
                        Node = node, Pivot = pivot, Drive = drive, Axis = node.Axis.normalized,
                        Position = pivot.localPosition, DrivePosition = drive.localPosition,
                        Previous = pivot.localRotation, DriveRotation = drive.localRotation
                    };
                }
            }

            return rotors;
        }

        private IEnumerator VerifyRotorMotion(Action<bool> completed)
        {
            var fixture = aircraft;
            var rotors = FindReviewRotors(fixture);
            var motion = fixture != null ? fixture.GetComponent<FortressPropellerMotion>() : null;
            if (rotors.Length != 12 || motion == null)
            {
                Record("rotor_motion", "FAIL: same unowned aircraft or paired coaxial model nodes unavailable");
                completed(false);
                yield break;
            }

            var endOfFrame = new WaitForEndOfFrame();
            float deadline = Time.realtimeSinceStartup + RotorTestTimeoutSeconds;
            int previousFrame = -1, measured = 0, skipped = 0;
            float maxRpmRatio = 0f;
            string error = null;
            while (measured < 3 && Time.realtimeSinceStartup < deadline)
            {
                yield return endOfFrame;
                if (!IsUnownedReviewAircraft(fixture) || fixture.disabled)
                {
                    error = "unowned review aircraft identity or availability changed";
                    break;
                }

                float rpmRatio = 0f;
                foreach (var engine in fixture.engineStates)
                {
                    if (engine == null) continue;
                    float ratio = engine.GetRPMRatio();
                    if (float.IsFinite(ratio)) rpmRatio = Mathf.Max(rpmRatio, ratio);
                }
                rpmRatio = Mathf.Clamp01(rpmRatio);
                maxRpmRatio = Mathf.Max(maxRpmRatio, rpmRatio);

                float upperStep = rotors.Max(sample => motion.VisualRpmAt(sample.Pivot)) * 6f * Time.deltaTime;
                bool measurable = Time.frameCount == previousFrame + 1 && upperStep > 0f &&
                                  upperStep < 150f && upperStep >= 1.5f;
                if (!measurable) skipped++;

                foreach (var sample in rotors)
                {
                    if (!RotorRootsStable(sample))
                    {
                        error = sample.Node.Name + " moved off its coaxial support";
                        break;
                    }

                    var current = sample.Pivot.localRotation;
                    if (measurable)
                    {
                        float expected = motion.VisualRpmAt(sample.Pivot) * (6f * Time.deltaTime) * sample.Node.Parameter;
                        float actual = SignedRotorStep(sample.Previous, current, sample.Axis, out float axisError);
                        if (!float.IsFinite(actual) || actual * expected <= 0f || axisError > .003f ||
                            Mathf.Abs(actual - expected) > Mathf.Max(.65f, Mathf.Abs(expected) * .045f))
                        {
                            error = $"{sample.Node.Name} signed step {actual:F2}° vs native RPM prediction {expected:F2}°;axis_error={axisError:F5}";
                            break;
                        }
                        sample.SignedDegrees += actual;
                    }
                    sample.Previous = current;
                }

                if (error != null) break;
                if (measurable) measured++;
                previousFrame = Time.frameCount;
            }

            bool passed = measured == 3 && error == null;
            if (passed)
            {
                string turns = string.Join(",", rotors.Select(sample => $"{sample.Node.Name}:{sample.SignedDegrees:+0.0;-0.0}"));
                Record("rotor_motion", $"PASS_NATIVE_ENGINESTATE_COUNTER_ROTATION;rotors=12;coaxial_drives=6;" +
                    $"fixture={fixture.GetInstanceID()};observed_frames={measured};max_rpm_ratio={maxRpmRatio:F3};" +
                    $"visual_multiplier={FortressPropellerMotion.VisualMultiplier:F2};signed_deg={turns}");
                var audio = fixture.GetComponent<FortressPropellerAudio>();
                string proof = "Fortress propeller audio unavailable";
                bool audioPassed = audio != null && audio.TryReadLiveAudio(false, out _, out proof);
                Record("native_propeller_audio", $"{(audioPassed ? "PASS_A19_EXTERNAL_SIX_NATIVE_RPM_EMITTERS" : "FAIL")};{proof}");
            }
            else
            {
                if (error == null) error = "too few unaliased moving frames while the stock engines were running";
                Record("rotor_motion", $"FAIL: {error};observed_frames={measured};skipped_frames={skipped};" +
                    $"max_rpm_ratio={maxRpmRatio:F3}");
            }

            completed(passed);
        }
    }
}
