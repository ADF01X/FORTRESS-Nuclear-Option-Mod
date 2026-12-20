using UnityEngine;

namespace DFB.Fortress
{
    public sealed class FortressNoseDoorSlide : MonoBehaviour
    {
        private const float DriveAngle = 90f;
        private const float InitialLift = 3.4f * 100f / 2140f;
        [SerializeField] private Transform panel;
        [SerializeField] private Vector3 home, stroke;

        internal static LandingGear.GearDoor Bind(Transform panel, Vector3 stroke)
        {
            var command = new GameObject(panel.name + "_Actuator").transform;
            command.SetParent(panel.parent, false);
            var linkage = command.gameObject.AddComponent<FortressNoseDoorSlide>();
            linkage.panel = panel;
            linkage.home = panel.localPosition;
            linkage.stroke = stroke;
            return new LandingGear.GearDoor { transform = command, closedAngle = Vector3.zero,
                openAngle = Vector3.right * DriveAngle };
        }

        internal Transform Panel => panel;
        internal Vector3 ClosedPosition => home;
        internal Vector3 StowedPosition => home + stroke;

        private void LateUpdate()
        {
            if (panel == null) return;
            float opening = Mathf.Clamp01(Mathf.DeltaAngle(0f, transform.localEulerAngles.x) / DriveAngle);
            float initial = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0f, .21f, opening));
            float slide = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(.21f, .86f, opening));
            float seat = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(.56f, 1f, opening));
            panel.localPosition = home + new Vector3(stroke.x * slide,
                InitialLift * initial + (stroke.y - InitialLift) * seat, stroke.z * seat);
        }
    }
}
