using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using NuclearOption.Jobs;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class FortressFixedCanardLift
    {
        private delegate void NativeAeroMath(ref AeroJob_Math job, ref AeroPartFields fields,
            ref JobTransformValues.ReadOnly liftTransform, int otherTransformIndex);

        private sealed class Section
        {
            internal Aircraft Aircraft;
            internal Transform Hinge;
            internal Quaternion NeutralRotation;
            internal float MovingFraction;
            internal bool Reported;
        }

        private static readonly ConditionalWeakTable<AeroPart, Section> sections =
            new ConditionalWeakTable<AeroPart, Section>();
        private static AccessTools.FieldRef<JobManager, AeroJobSettings> jobSettings;
        private static AccessTools.FieldRef<JobManager, PtrAllocation<JobSharedFields>> jobFields;
        private static NativeAeroMath calculate;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var kernel = AccessTools.DeclaredMethod(typeof(AeroJob_Math), "Execute", new[]
                {
                    typeof(AeroPartFields).MakeByRefType(), typeof(JobTransformValues.ReadOnly).MakeByRefType(),
                    typeof(int)
                });
                if (kernel == null) throw new MissingMethodException(typeof(AeroJob_Math).FullName, "Execute");
                var execute = (NativeAeroMath)kernel.CreateDelegate(typeof(NativeAeroMath));
                jobSettings = AccessTools.FieldRefAccess<JobManager, AeroJobSettings>("aeroJob");
                jobFields = AccessTools.FieldRefAccess<JobManager, PtrAllocation<JobSharedFields>>("shared");
                harmony.Patch(AccessTools.DeclaredMethod(typeof(AeroPart), nameof(AeroPart.ApplyJobFields)),
                    postfix: new HarmonyMethod(typeof(FortressFixedCanardLift), nameof(ApplyFixedSection)));
                harmony.Patch(AccessTools.DeclaredMethod(typeof(AeroPart), nameof(AeroPart.UpdateJobFields)),
                    postfix: new HarmonyMethod(typeof(FortressFixedCanardLift), nameof(SetMovingArea)));
                calculate = execute;
                Plugin.Log.LogInfo("Fortress canard sections: original rigidbodies and aerodynamic job kernel prepared.");
            }
            catch (Exception error)
            {
                calculate = null;
                Plugin.Log.LogWarning($"Fortress canard area split unavailable. Keeping native total area on the moving part. {error.Message}");
            }
        }

        internal static void Bind(Aircraft aircraft, AeroPart part, Transform hinge, Quaternion neutralRotation,
            float movingFraction)
        {
            sections.Remove(part);
            sections.Add(part, new Section
            {
                Aircraft = aircraft, Hinge = hinge, NeutralRotation = neutralRotation, MovingFraction = movingFraction
            });
        }

        private static bool TryGetDrySection(AeroPart part, PtrAllocation<AeroPartFields> allocation,
            out Section section, out AeroJobSettings jobs, out PtrAllocation<JobSharedFields> shared,
            out LevelInfo level)
        {
            section = null; jobs = null; shared = default; level = null;
            if (calculate == null || !sections.TryGetValue(part, out section) ||
                section.Aircraft == null || !section.Aircraft.LocalSim || part.rb == null || part.IsDetached() ||
                section.Hinge == null || section.Hinge.parent == null || !allocation.IsCreated)
                return false;

            ref AeroPartFields fields = ref allocation.Ref();
            if (fields.submergedAmount > 0f || section.Hinge.position.GlobalY() <= fields.collisionExtents.y)
                return false;

            var manager = SceneSingleton<JobManager>.i;
            level = NetworkSceneSingleton<LevelInfo>.i;
            if (manager == null || level == null || !LevelInfo.airDensityChart.IsCreated) return false;
            jobs = jobSettings(manager);
            shared = jobFields(manager);
            return jobs != null && jobs.liftCharts.IsCreated && jobs.dragCharts.IsCreated && shared.IsCreated;
        }

        private static void SetMovingArea(AeroPart __instance, PtrAllocation<AeroPartFields> ___JobFields)
        {
            try
            {
                if (TryGetDrySection(__instance, ___JobFields, out var section, out _, out _, out _))
                    ___JobFields.Ref().wingArea *= section.MovingFraction;
            }
            catch (Exception error)
            {
                DisableAreaSplit(nameof(SetMovingArea), error);
            }
        }

        private static void ApplyFixedSection(AeroPart __instance, PtrAllocation<AeroPartFields> ___JobFields)
        {
            try
            {
                ApplyFixedSectionCore(__instance, ___JobFields);
            }
            catch (Exception error)
            {
                DisableAreaSplit(nameof(ApplyFixedSection), error);
            }
        }

        private static void DisableAreaSplit(string stage, Exception error)
        {
            if (calculate == null) return;
            calculate = null;
            Plugin.Log.LogError($"Fortress canard area split failed in {stage}. Restoring native total area on the next tick. {error}");
        }

        private static void ApplyFixedSectionCore(AeroPart part, PtrAllocation<AeroPartFields> allocation)
        {
            if (!TryGetDrySection(part, allocation, out var section, out var jobs, out var shared, out var level))
                return;

            var moving = allocation.Ref();
            float fixedArea = part.WingArea - moving.wingArea;
            if (fixedArea <= 0f ||
                !IndexLink.BurstGetTransformIndex(moving.liftTransformIndex, out int liftIndex)) return;
            int otherIndex = 0;
            if (moving.airflowChanneling > 0f &&
                !IndexLink.BurstGetTransformIndex(moving.otherTransformIndex, out otherIndex)) return;

            // The original NativeArray handles and fields are read after the job's Complete.
            // A local value represents the fixed skin using the same force application point.
            var fixedPose = jobs.transformValues[liftIndex];
            fixedPose.Rotation = section.Hinge.parent.rotation * section.NeutralRotation;
            var readOnlyPose = MemoryMarshal.Cast<JobTransformValues, JobTransformValues.ReadOnly>(
                MemoryMarshal.CreateSpan(ref fixedPose, 1))[0];
            var fixedFields = moving;
            fixedFields.wingArea = fixedArea;
            fixedFields.dragArea = 0f; // Native fuselage drag, mass, and water effects stay with the original part.
            fixedFields.mass = 0f;
            fixedFields.buoyancy = 0f;
            var native = new AeroJob_Math
            {
                liftCharts = jobs.liftCharts,
                dragCharts = jobs.dragCharts,
                airDensityChart = LevelInfo.airDensityChart,
                transformValues = jobs.transformValues,
                shared = shared,
                windVelocity = level.GetWind(),
                windTurbulence = level.GetTurbulence()
            };
            calculate(ref native, ref fixedFields, ref readOnlyPose, otherIndex);
            if (fixedFields.hasForce == JobForceType.Force || fixedFields.hasForce == JobForceType.ForceAndTorque)
                part.rb.AddForce(fixedFields.force);
            if (fixedFields.hasForce == JobForceType.ForceAndTorque)
                part.rb.AddTorque(fixedFields.torque);

            if (section.Reported || moving.hasForce == JobForceType.NoForce ||
                fixedFields.hasForce == JobForceType.NoForce) return;
            float angle = Quaternion.Angle(section.Hinge.rotation, fixedPose.Rotation);
            if (angle < 2f) return;
            section.Reported = true;
            Plugin.Log.LogInfo($"Fortress canard sections on {part.name}: total_m2={part.WingArea:F5};" +
                $"fixed_m2={fixedArea:F5};moving_m2={moving.wingArea:F5};normal_difference_deg={angle:F2};" +
                $"fixed_force_n={fixedFields.force.magnitude:F2};moving_force_n={moving.force.magnitude:F2};" +
                $"airfoil_id={moving.airfoilID};effectiveness={moving.wingEffectiveness:F4};rigidbody_id={part.rb.GetInstanceID()}.");
        }
    }
}
