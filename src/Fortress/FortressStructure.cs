using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed class FortressStructure : MonoBehaviour
    {
        private const float FrameForce = 6f, FrameTorque = 8f;
        private const float EngineForce = 8f, EngineTorque = 10f;
        private const float HealthyJointMargin = 1.2f;
        private const float NativeJointScale = 10f;
        [SerializeField] private Aircraft owner;
        private readonly List<(Collider A, Collider B, UnitPart PartA, UnitPart PartB)> ignored =
            new List<(Collider, Collider, UnitPart, UnitPart)>();
        private readonly List<(UnitPart Part, Action<UnitPart.OnApplyDamage> Handler)> damageHooks =
            new List<(UnitPart, Action<UnitPart.OnApplyDamage>)>();
        private readonly List<(Turbofan Engine, Action Handler)> engineHooks = new List<(Turbofan, Action)>();
        private UnitPart[] parts;
        private int events;
        private float nextContactReview;

        internal static void Configure(Aircraft aircraft)
        {
            var definition = (AircraftDefinition)aircraft.definition;
            float minimumForce = definition.aircraftInfo.maxWeight * Physics.gravity.magnitude *
                FortressFlightEnvelope.LoadLimitG * HealthyJointMargin / NativeJointScale;
            int reinforced = 0;
            foreach (var part in aircraft.GetComponentsInChildren<AeroPart>(true))
            {
                bool dedicatedGear = part.name == "gearbay_L" || part.name == "gearbay_R" || part.name == "cockpit";
                if (part.Joints == null) continue;
                bool engine = part.name.StartsWith("engine_", StringComparison.Ordinal);
                float force = dedicatedGear ? 1f : engine ? EngineForce : FrameForce;
                float torque = dedicatedGear ? 1f : engine ? EngineTorque : FrameTorque;
                var native = part.Joints;
                var joints = new PartJoint[native.Length];
                for (int i = 0; i < joints.Length; i++)
                {
                    var joint = native[i];
                    var anchor = joint.anchor != null ? joint.anchor.position : part.transform.position;
                    var parent = joint.connectedPart != null ? joint.connectedPart.transform.position : part.transform.position;
                    float arm = Mathf.Max(1f, Vector3.Distance(anchor, parent));
                    joints[i] = new PartJoint
                    {
                        connectedPart = joint.connectedPart, tensor = joint.tensor,
                        solverIterations = Math.Max(14, joint.solverIterations),
                        breakForce = Mathf.Max(joint.breakForce * force, minimumForce),
                        breakTorque = Mathf.Max(joint.breakTorque * torque, minimumForce * arm),
                        anchor = joint.anchor, breakSound = joint.breakSound
                    };
                    reinforced++;
                }
                part.Joints = joints;
            }
            foreach (var body in aircraft.GetComponentsInChildren<Rigidbody>(true))
                body.solverVelocityIterations = Math.Max(4, body.solverVelocityIterations);
            aircraft.gameObject.AddComponent<FortressStructure>().owner = aircraft;
            Plugin.Log.LogInfo($"Fortress finite structure: healthy_load_g={FortressFlightEnvelope.LoadLimitG:F1};" +
                $"reinforced_joints={reinforced};minimum_native_break_force_n={minimumForce * NativeJointScale:F0};" +
                $"rated_mass_kg={definition.aircraftInfo.maxWeight:F0};margin={HealthyJointMargin:F2};" +
                "gear_own_reinforcement_retained=True;own_contact_filter_restored_on_detachment=True;damage_timeline=True");
        }

        private void Start()
        {
            if (owner == null || owner.definition != AircraftRegistry.Definition) return;
            // Native AeroPart bodies leave the aircraft Transform hierarchy
            // after spawning. Use its registered live parts for contact pairs.
            parts = owner.GetAllParts().Where(part => part != null && part.parentUnit == owner).ToArray();
            var colliders = parts.SelectMany(part => part.GetComponentsInChildren<Collider>(true))
                .Concat(owner.GetComponentsInChildren<Collider>(true)).Distinct()
                .Where(collider => collider.enabled && !collider.isTrigger).ToArray();
            for (int i = 0; i < colliders.Length; i++)
            for (int j = i + 1; j < colliders.Length; j++)
            {
                var a = colliders[i]; var b = colliders[j];
                if (a.attachedRigidbody == b.attachedRigidbody || Physics.GetIgnoreCollision(a, b)) continue;
                var pa = a.GetComponentInParent<UnitPart>();
                var pb = b.GetComponentInParent<UnitPart>();
                if ((pa != null && pa.parentUnit != owner) || (pb != null && pb.parentUnit != owner)) continue;
                Physics.IgnoreCollision(a, b, true);
                ignored.Add((a, b, pa, pb));
            }
            foreach (var part in parts)
            {
                var captured = part;
                Action<UnitPart.OnApplyDamage> handler = damage => Note("part_damage", captured,
                    $"pierce={damage.pierceDamage:F2};blast={damage.blastDamage:F2};fire={damage.fireDamage:F2};impact={damage.impactDamage:F2}");
                part.onApplyDamage += handler;
                damageHooks.Add((part, handler));
                part.onJointBroken += JointBroken;
                part.OnDetach += Detached;
            }
            foreach (var engine in owner.engineStates.OfType<Turbofan>())
            {
                var captured = engine;
                Action handler = () => Note("engine_damage", AccessTools.Field(typeof(Turbofan), "part").GetValue(captured) as UnitPart,
                    $"engine_hp={(float)AccessTools.Field(typeof(Turbofan), "hitPoints").GetValue(captured):F2}");
                engine.OnEngineDamage += handler;
                engineHooks.Add((engine, handler));
            }
        }

        private void Note(string kind, UnitPart part, string detail)
        {
            if (events++ >= 96 || owner == null) return;
            var body = owner.CockpitRB();
            var flow = body != null ? owner.transform.InverseTransformDirection(body.velocity - owner.GetWindVelocity()) : Vector3.zero;
            Plugin.Log.LogInfo($"Fortress failure timeline: tick={Time.fixedTime:F3};frame={Time.frameCount};event={kind};" +
                $"part={part?.name};hp={part?.hitPoints:F2};g={owner.gForce:F2};speed_m_s={flow.magnitude:F2};" +
                $"alpha_deg={Mathf.Atan2(-flow.y, flow.z) * Mathf.Rad2Deg:F2};{detail}");
        }

        private void JointBroken(UnitPart part) => Note("joint_broken", part, "finite_joint=True");
        private void Detached(UnitPart part)
        {
            Note("part_detached", part, "restoring_debris_contacts=True");
            RestoreDebrisContacts(part);
        }

        private void LateUpdate()
        {
            if (Time.time < nextContactReview) return;
            nextContactReview = Time.time + .1f;
            RestoreDebrisContacts(null);
        }

        private void RestoreDebrisContacts(UnitPart detached)
        {
            for (int i = ignored.Count - 1; i >= 0; i--)
            {
                var pair = ignored[i];
                if (!(detached != null && (pair.PartA == detached || pair.PartB == detached)) &&
                    !(pair.PartA != null && pair.PartA.IsDetached()) && !(pair.PartB != null && pair.PartB.IsDetached())) continue;
                if (pair.A != null && pair.B != null) Physics.IgnoreCollision(pair.A, pair.B, false);
                ignored.RemoveAt(i);
            }
        }

        private void OnDestroy()
        {
            foreach (var hook in damageHooks) if (hook.Part != null) hook.Part.onApplyDamage -= hook.Handler;
            if (parts != null) foreach (var part in parts)
                if (part != null) { part.onJointBroken -= JointBroken; part.OnDetach -= Detached; }
            foreach (var hook in engineHooks) if (hook.Engine != null) hook.Engine.OnEngineDamage -= hook.Handler;
            foreach (var pair in ignored)
                if (pair.A != null && pair.B != null) Physics.IgnoreCollision(pair.A, pair.B, false);
        }
    }
}
