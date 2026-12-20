using System;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    // Reuse the game's raycast suspension, brakes, steering, sounds and gear state.
    // Only the transforms and physical dimensions belong to this new airframe.
    internal static class NativeLandingGear
    {
        internal static Vector3[] UnloadedTyreBottoms { get; private set; } = Array.Empty<Vector3>();
        private static object Read(LandingGear g, string name) => AccessTools.Field(typeof(LandingGear), name).GetValue(g);
        private static void Set(LandingGear g, string name, object value) => AccessTools.Field(typeof(LandingGear), name).SetValue(g, value);
        private static void EmptyArray(LandingGear g, string name)
        {
            var field = AccessTools.Field(typeof(LandingGear), name);
            field.SetValue(g, Array.CreateInstance(field.FieldType.GetElementType(), 0));
        }
        internal static void Configure(Aircraft owner, Transform[] nodes)
        {
            var model = AircraftRegistry.Model;
            if (!model.Nodes.Any(n => n.Kind == 13)) return;
            var stock = owner.GetComponentsInChildren<LandingGear>(true);
            if (stock.Length != 3) throw new InvalidOperationException("Expected three native suspension components.");
            var tyreBottoms = new Vector3[stock.Length];
            int contactIndex = 0;
            foreach (var g in stock)
            {
                bool nose = (bool)Read(g, "steering");
                var oldWheels = (Transform[])Read(g, "wheels");
                string role = nose ? "Nose" : owner.transform.InverseTransformPoint(g.transform.position).x < 0 ? "Main_Port" : "Main_Starboard";
                int index = model.Nodes.FindIndex(n => n.Kind == 13 && n.Name == "LG_" + role + "_Pivot");
                if (index < 0) throw new InvalidOperationException("Missing gear pivot " + role);
                var data = model.Nodes[index]; var root = nodes[index];
                var basis = new GameObject("DFB_" + role + "_NativeBasis").transform;
                basis.SetParent(g.transform.parent, false); basis.position = root.position;
                basis.rotation = owner.transform.rotation * Quaternion.FromToRotation(Vector3.right, data.Axis * Mathf.Sign(data.Parameter));
                var hinge = new GameObject("DFB_" + role + "_NativeHinge").transform;
                hinge.SetParent(basis, false); root.SetParent(hinge, true);
                var bogie = nodes.First(t => t.name == "LG_" + role + "_Bogie");
                var wheels = nodes.Where(t => t.name.StartsWith("LG_" + role + "_Wheel_", StringComparison.Ordinal)).ToArray();
                float travel = nose ? .8f : 1f, radius = (nose ? 11f : 14f) * (100f / 2140f);
                var stop = new GameObject("DFB_" + role + "_BumpStop").transform;
                stop.SetParent(root, false); stop.position = bogie.position + owner.transform.up * (travel - radius);
                tyreBottoms[contactIndex++] = owner.transform.InverseTransformPoint(stop.position - stop.up * travel);
                var oldCollider = Read(g, "gearCollider") as Collider;
                if (oldCollider != null) oldCollider.enabled = false;
                var collider = root.gameObject.AddComponent<CapsuleCollider>();
                var originalLength = (nose ? 91f : 84f) * (100f / 2140f);
                var shortening = Mathf.Clamp(originalLength + root.InverseTransformPoint(bogie.position).y, 0f, .5f);
                collider.radius = nose ? .18f : .24f; collider.height = 2.7f - shortening;
                collider.center = new Vector3(0, -1.7f + shortening * .5f, 0); collider.direction = 1; collider.enabled = false;
                Set(g, "gearCollider", collider); Set(g, "gearHinge", hinge);
                var motion = nose ? new Vector3(0, 10f, model.Nodes.Any(n=>n.Kind==2)?72f:92f) : new Vector3(0, 14f, 0);
                var marker=model.Nodes.FirstOrDefault(n=>n.Name=="LG_"+role+"_Stow_Vector");
                var frameMotion=marker!=null?marker.Position:motion*(100f/2140f);
                var localMotion=basis.InverseTransformDirection(owner.transform.TransformDirection(frameMotion));
                bool stagedNose=nose && !model.Nodes.Any(n=>n.Kind==2);
                Set(g, "hingeFoldMotion", stagedNose ? Vector3.zero : localMotion);
                if(stagedNose)g.gameObject.AddComponent<FortressGearTravel>().Configure(hinge,localMotion,basis.InverseTransformDirection(owner.transform.up));
                Set(g, "foldDegrees", Mathf.Abs(data.Parameter)); Set(g, "foldSpeed", 24f);
                Set(g, "bumpStop", stop.gameObject); Set(g, "castPoint", stop);
                Set(g, "unsprung", bogie.gameObject); Set(g, "axle", bogie); Set(g, "wheels", wheels);
                Set(g, "strutRotationTransform", bogie); Set(g, "strutRotation", 0f);
                Set(g, "suspensionTravel", travel); Set(g, "wheelRadius", radius);
                Set(g, "springRate", nose ? 700000f : 1200000f); Set(g, "dampingRate", nose ? 160000f : 300000f);
                Set(g, "maxCompression", nose ? .7f : .85f); Set(g, "mass", nose ? 800f : 2400f);
                Set(g, "frictionCoef", nose ? 1f : 1.1f); Set(g, "contactArea", nose ? .22f : 1.2f);
                Set(g, "rollingResistance", nose ? .015f : .012f); Set(g, "steeringLock", 42f);
                EmptyArray(g, "joints"); EmptyArray(g, "movingParts");
                // The new wheel markers have no particle component. Retain the native dust effect explicitly.
                var dust = Read(g, "dust") as Component;
                if (dust == null)
                {
                    dust = oldWheels.SelectMany(t => t.GetComponents<Component>()).FirstOrDefault(c => c != null && c.GetType().Name == "ParticleSystem");
                }
                if (dust != null) { dust.transform.SetParent(bogie, false); dust.transform.localPosition = Vector3.down * radius; Set(g, "dust", dust); }
                else throw new InvalidOperationException("Native gear dust effect missing: " + role);
                var doors = new System.Collections.Generic.List<LandingGear.GearDoor>();
                for (int i = 0; i < nodes.Length; i++)
                {
                    var n = model.Nodes[i]; if (n.Kind != 15) continue;
                    bool belongs = nose ? n.Name.Contains("Nose_") : role == "Main_Port" ? n.Name.Contains("Main_-1_") : n.Name.Contains("Main_1_");
                    if (!belongs) continue;
                    var travelDatum = nose ? model.Nodes.FirstOrDefault(node => node.Name == n.Name + "_Slide_Travel") : null;
                    doors.Add(travelDatum == null ? new LandingGear.GearDoor { transform = nodes[i], closedAngle = n.Rotation.eulerAngles,
                        openAngle = n.Rotation.eulerAngles + n.Axis * n.Parameter } :
                        FortressNoseDoorSlide.Bind(nodes[i], travelDatum.Position));
                }
                Set(g, "gearDoors", doors);
                int slidingLeaves = doors.Count(door => door.transform.GetComponent<FortressNoseDoorSlide>() != null);
                Plugin.Log.LogInfo($"Fortress gear {role}: {wheels.Length} wheels, radius {radius:F3}, travel {travel}, " +
                    $"doors {doors.Count}, pocket leaves {slidingLeaves}");
            }
            UnloadedTyreBottoms = tyreBottoms;
        }
    }
}
