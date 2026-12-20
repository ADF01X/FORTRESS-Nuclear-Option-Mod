using System;
using System.Linq;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed class FortressOutboardTail : MonoBehaviour
    {
        internal const int AerodynamicCentreKind = 27;
        private const float MaximumForcePerFin = 7500f;
        [SerializeField] private Aircraft owner;
        [SerializeField] private AeroPart horizontalTail;
        [SerializeField] private Transform[] centres;
        [SerializeField] private float[] areas;

        internal static void Configure(Aircraft aircraft, ModelAsset model, Transform[] nodes)
        {
            var stations = model.Nodes.Select((node, index) => (node, index))
                .Where(item => item.node.Kind == AerodynamicCentreKind).ToArray();
            if (stations.Length != 2 || stations.Any(item => item.node.Parameter <= 0f))
                throw new InvalidOperationException("Fortress requires two outboard fin lift centres.");
            var tail = aircraft.gameObject.AddComponent<FortressOutboardTail>();
            tail.owner = aircraft;
            tail.horizontalTail = aircraft.GetComponentsInChildren<AeroPart>(true).Single(part => part.name == "hstab");
            tail.centres = stations.Select(item => nodes[item.index]).ToArray();
            tail.areas = stations.Select(item => item.node.Parameter).ToArray();
            Plugin.Log.LogInfo($"Fortress outboard tail: two linked NACA 0012 fins;areas_m2={tail.areas[0]:F2},{tail.areas[1]:F2}.");
        }

        internal static float SideForce(float forward, float side, float rudder, float density, float area)
        {
            if (forward <= 5f || density <= 0f || !float.IsFinite(forward + side + rudder + density)) return 0f;
            float slip = Math.Clamp(side / forward, -.28f, .28f);
            // The symmetric section has zero neutral side force. Sideslip and rudder input
            // both produce a restoring lateral load at the rear of the aircraft.
            float coefficient = -.44f * slip - .27f * Math.Clamp(rudder, -1f, 1f);
            float force = .5f * density * forward * forward * area * coefficient;
            return Math.Clamp(force, -MaximumForcePerFin, MaximumForcePerFin);
        }

        private void FixedUpdate()
        {
            if (owner == null || owner.disabled || !owner.LocalSim || horizontalTail == null ||
                horizontalTail.IsDetached() || horizontalTail.rb == null || horizontalTail.rb.isKinematic)
                return;
            float airBlend = Mathf.InverseLerp(2f, 9f, owner.radarAlt);
            if (airBlend <= 0f) return;
            var body = horizontalTail.rb;
            var frame = owner.transform;
            var wind = owner.GetWindVelocity();
            float command = owner.GetInputs()?.yaw ?? 0f;
            for (int i = 0; i < centres.Length; i++)
            {
                Vector3 position = centres[i].position;
                Vector3 flow = frame.InverseTransformDirection(body.GetPointVelocity(position) - wind);
                float force = SideForce(flow.z, flow.x, command, owner.airDensity, areas[i]);
                body.AddForceAtPosition(frame.right * (airBlend * force), position);
            }
        }
    }
}
