using System;
using System.Collections.Generic;
using HarmonyLib;
using Rewired;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class FortressThrottle
    {
        internal const string ActionName = "Throttle";
        private const string ModifierName = "Axis Modifier";
        private static readonly List<ActionElementMap> BoundAxisMaps = new List<ActionElementMap>();
        private static readonly bool trace = Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-throttle-trace") >= 0;
        internal static int RestoredEdges { get; private set; }

        internal static void Install(Harmony harmony)
        {
            var native = AccessTools.Method(typeof(PilotPlayerState), "PlayerThrottleAxis1Controls");
            if (native == null) throw new MissingMethodException(nameof(PilotPlayerState), "PlayerThrottleAxis1Controls");
            harmony.Patch(native, postfix: new HarmonyMethod(typeof(FortressThrottle), nameof(RestoreAbsoluteThrottleEdge)));
        }

        // A large input step landing in the middle of the axis meets neither stock update branch.
        private static bool MissedAbsoluteEdge(float previous, float current) =>
            Mathf.Abs(current - previous) >= .5f && Mathf.Abs(current) <= .5f;

        private static bool IsAnalogDevice(ControllerType type) =>
            type == ControllerType.Joystick || type == ControllerType.Custom;

        private static bool ArrivedAtZero(ActionElementMap map, float previous)
        {
            if (!map.enabled || !IsAnalogDevice(map.controllerMap.controllerType) ||
                !(map.controllerMap.controller is ControllerWithAxes controller)) return false;

            float before = controller.GetAxisRawPrev(map.elementIndex);
            float current = controller.GetAxisRaw(map.elementIndex);
            if (map.axisRange != AxisRange.Full)
            {
                float sign = map.axisRange == AxisRange.Positive ? 1f : -1f;
                before = Mathf.Max(0f, before * sign);
                current = Mathf.Max(0f, current * sign);
                if (map.axisContribution == Pole.Negative) before = -before;
            }
            if (map.invert) before = -before;
            return Mathf.Abs(current) < .12f && Mathf.Abs(before) >= .25f && Mathf.Sign(before) == Mathf.Sign(previous);
        }

        private static bool IsAbsoluteControllerSample(Player player, float previous, float current)
        {
            var sources = player.GetCurrentInputSources(ActionName);
            if (sources == null) return false;
            if (sources.Count > 0)
            {
                foreach (var source in sources)
                    if (!IsAnalogDevice(source.controllerType) || source.actionElementMap?.elementType != ControllerElementType.Axis)
                        return false;
                return true;
            }

            // Rewired can omit a source exactly at zero. Confirm that the mapped physical axis actually
            // moved to neutral, so releasing a keyboard throttle key still retains the chosen setting.
            if (Mathf.Abs(current) > .0001f) return false;
            BoundAxisMaps.Clear();
            player.controllers.maps.GetAxisMapsWithAction(ActionName, true, BoundAxisMaps);
            bool confirmed = BoundAxisMaps.Exists(map => ArrivedAtZero(map, previous));
            BoundAxisMaps.Clear();
            return confirmed;
        }

        private static void RestoreAbsoluteThrottleEdge(Pilot ___pilot, Player ___player, ControlInputs ___controlInputs,
            bool ___collective, ref float ___simulatedThrottle)
        {
            var aircraft = ___pilot != null ? ___pilot.aircraft : null;
            if (aircraft == null || aircraft.disabled || AircraftRegistry.Definition == null ||
                ((Unit)aircraft).definition != AircraftRegistry.Definition ||
                aircraft.Player == null || !GameManager.IsLocalAircraft(aircraft) || !GameManager.flightControlsEnabled ||
                !Application.isFocused || PlayerSettings.throttleUseRelative || ___player == null ||
                ___controlInputs == null || ___player.GetButton(ModifierName)) return;

            float previous = Mathf.Clamp(___player.GetAxisRawPrev(ActionName), -1f, 1f);
            float current = Mathf.Clamp(___player.GetAxisRaw(ActionName), -1f, 1f);
            if (!MissedAbsoluteEdge(previous, current) || !IsAbsoluteControllerSample(___player, previous, current)) return;

            float before = ___controlInputs.throttle;
            ___simulatedThrottle = current;
            float demand = PlayerSettings.throttleUseNegative ? .5f * (current + 1f) : current;
            if (___collective && PlayerSettings.invertCollective) demand = 1f - demand;
            ___controlInputs.throttle = Mathf.Clamp01(demand);
            if (Mathf.Abs(___controlInputs.throttle - before) <= .001f) return;
            RestoredEdges++;
            if (trace)
                Plugin.Log.LogInfo($"Fortress throttle restored absolute axis edge: raw={previous:F3}->{current:F3};" +
                    $"native={before:F3};corrected={___controlInputs.throttle:F3};physical_axis=True.");
        }
    }
}
