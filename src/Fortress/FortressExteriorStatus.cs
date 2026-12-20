using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace DFB.Fortress
{
    // Reuse the native lower-right diagram and its existing damage subscriptions.
    // A second StatusDisplay would also create a second damage-warning source.
    public sealed class FortressExteriorStatus : MonoBehaviour
    {
        [SerializeField] private Aircraft owner;
        [SerializeField] private StatusDisplay display;
        [SerializeField] private Image outline;

        internal static void Install(Harmony harmony) => harmony.Patch(
            AccessTools.Method(typeof(StatusDisplay), nameof(StatusDisplay.Initialize)),
            postfix: new HarmonyMethod(typeof(FortressExteriorStatus), nameof(Initialize)));

        private static void Initialize(StatusDisplay __instance, Aircraft aircraft, Image ___aircraftBackground)
        {
            if (aircraft == null || AircraftRegistry.Definition == null || aircraft.definition != AircraftRegistry.Definition ||
                __instance == null || ___aircraftBackground?.sprite?.name != "Fortress plan view") return;
            var status = __instance.GetComponent<FortressExteriorStatus>() ?? __instance.gameObject.AddComponent<FortressExteriorStatus>();
            status.owner = aircraft;
            status.display = __instance;
            status.outline = ___aircraftBackground;
        }

        private void LateUpdate()
        {
            var camera = SceneSingleton<CameraStateManager>.i;
            var anchor = SceneSingleton<FlightHud>.i?.statusAnchor;
            if (owner == null || owner.disabled || owner.HasEjected() || display == null || outline == null ||
                !GameManager.IsLocalAircraft(owner) || camera == null || camera.followingUnit != owner ||
                (camera.currentState != camera.chaseState && camera.currentState != camera.orbitState) ||
                anchor == null || !anchor.gameObject.activeInHierarchy || !transform.IsChildOf(anchor)) return;

            // Native DisplayDamage keeps the real part masks current and prevents
            // the undamaged outline from fading away after ten seconds.
            display.DisplayDamage();
            outline.color = Color.white;
        }
    }
}
