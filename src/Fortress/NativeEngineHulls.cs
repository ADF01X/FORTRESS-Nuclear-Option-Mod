using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class NativeEngineHulls
    {
        private const float CadToMeters = 100f / 2140f;
        private const float DriveStation = 24.5f;
        private const int Sides = 16;
        // The front of the visible nacelle has an open prop-shaft intake. The hull
        // begins behind the opening and sits inside the original CAD outer wall.
        private static readonly (float Station, float Radius)[] Sections =
        {
            (86.0f, 15.0f), (93.0f, 21.0f), (188.0f, 21.0f), (197.0f, 14.0f)
        };

        internal static void Configure(Aircraft aircraft, Transform[] nodes)
        {
            var drives = nodes.Where(node => node.name.StartsWith("Engine_", StringComparison.Ordinal) &&
                node.name.EndsWith("_Contra_Drive", StringComparison.Ordinal)).ToArray();
            if (drives.Length != 6) throw new InvalidOperationException("Expected six Fortress coaxial drive anchors.");

            var native = aircraft.GetComponentsInChildren<Turbofan>(true);
            var partField = AccessTools.Field(typeof(Turbofan), "part");
            if (native.Length != 2 || partField == null)
                throw new InvalidOperationException("Expected two native engine damage and thrust groups.");
            var nativeParts = aircraft.GetComponentsInChildren<UnitPart>(true);
            var meshes = new List<(UnitPart Part, MeshCollider Source, Mesh[] Hulls)>();
            var auxiliary = new List<MeshCollider>();
            foreach (var engine in native)
            {
                var part = (UnitPart)partField.GetValue(engine);
                if (part == null || (part.name != "engine_L" && part.name != "engine_R"))
                    throw new InvalidOperationException("Unexpected native engine owner.");
                float side = part.name.EndsWith("_L", StringComparison.Ordinal) ? -1f : 1f;
                var source = EnabledMesh(part);
                var stations = drives.Where(node => side * aircraft.transform.InverseTransformPoint(node.position).x > 0f)
                    .OrderBy(node => Mathf.Abs(aircraft.transform.InverseTransformPoint(node.position).x)).ToArray();
                if (stations.Length != 3 || side * aircraft.transform.InverseTransformPoint(part.transform.position).x <= 0f)
                    throw new InvalidOperationException("Fortress engine stations are misassigned: " + part.name);
                string sideName = side < 0f ? "L" : "R";
                auxiliary.Add(EnabledMesh(nativeParts.Single(p => p.name == "nacelle_" + sideName)));
                auxiliary.Add(EnabledMesh(nativeParts.Single(p => p.name == "nozzle_" + sideName)));
                meshes.Add((part, source, stations.Select(drive => MakeHull(aircraft, part, drive)).ToArray()));
            }
            if (meshes.Select(group => group.Part).Distinct().Count() != 2 || auxiliary.Distinct().Count() != 4)
                throw new InvalidOperationException("The native engine and its visual shell owners overlap.");

            foreach (var group in meshes)
            {
                for (int i = 0; i < group.Hulls.Length; i++)
                {
                    // Preserve the existing primary collider instance and keep every new
                    // collider on the same GameObject as the native IDamageable.
                    var collider = i == 0 ? group.Source : group.Part.gameObject.AddComponent<MeshCollider>();
                    collider.enabled = false;
                    collider.sharedMaterial = group.Source.sharedMaterial;
                    collider.contactOffset = group.Source.contactOffset;
                    collider.cookingOptions = group.Source.cookingOptions;
                    collider.convex = true;
                    collider.sharedMesh = group.Hulls[i];
                    collider.enabled = true;
                    Plugin.Log.LogInfo($"Fortress engine hull {collider.sharedMesh.name}: owner={group.Part.name}, " +
                        $"layer={collider.gameObject.layer}, enabled={collider.enabled}, convex={collider.convex}, " +
                        $"collider={collider.GetInstanceID()}, assigned_mesh={group.Hulls[i].GetInstanceID()}, native_mesh={collider.sharedMesh.GetInstanceID()}");
                }
            }
            var retiredOwners = auxiliary.Select(collider => collider.gameObject).ToArray();
            foreach (var collider in auxiliary)
            {
                Plugin.Log.LogInfo($"Fortress removing donor engine shell {collider.name}: model={collider.sharedMesh.name}, " +
                    $"collider={collider.GetInstanceID()}, enabled={collider.enabled}");
                collider.enabled = false;
                // Only destroy the collider component on our private template. Unity can
                // restore the colocated MeshFilter mesh when sharedMesh is set to null.
                UnityEngine.Object.DestroyImmediate(collider);
            }
            var inventory = meshes.Select(group => new
            {
                Owner = group.Part.name,
                Colliders = group.Part.GetComponents<MeshCollider>(),
                Expected = group.Hulls.Select(hull => hull.GetInstanceID()).OrderBy(id => id).ToArray()
            }).ToArray();
            foreach (var entry in inventory)
            {
                string actual = string.Join("; ", entry.Colliders.Select(collider =>
                    $"{collider.GetInstanceID()}={collider.sharedMesh?.name ?? "<none>"}" +
                    $"/{collider.sharedMesh?.GetInstanceID() ?? 0}/enabled:{collider.enabled}"));
                Plugin.Log.LogInfo($"Fortress post-assignment engine owner {entry.Owner}: {actual}");
            }
            foreach (var owner in retiredOwners)
                Plugin.Log.LogInfo($"Fortress retired engine owner {owner.name}: remaining_mesh_colliders={owner.GetComponents<MeshCollider>().Length}");
            if (inventory.Any(entry => entry.Colliders.Length != 3 || !entry.Colliders
                    .Where(collider => collider.enabled && collider.convex && collider.sharedMesh != null)
                    .Select(collider => collider.sharedMesh.GetInstanceID()).OrderBy(id => id).SequenceEqual(entry.Expected)) ||
                retiredOwners.Any(owner => owner.GetComponents<MeshCollider>().Length != 0))
                throw new InvalidOperationException("Fortress native engine hull replacement is incomplete.");
            Plugin.Log.LogInfo("Fortress engine collision: six visible nacelle hulls; two donor main meshes replaced and four donor nacelle/nozzle meshes retired.");
        }

        private static MeshCollider EnabledMesh(UnitPart part) =>
            part.GetComponents<MeshCollider>().Single(collider => collider.enabled && collider.sharedMesh != null);

        private static Mesh MakeHull(Aircraft aircraft, UnitPart part, Transform drive)
        {
            var front = drive.Find(drive.name.Replace("_Contra_Drive", "_Rotor_Front"));
            var rear = drive.Find(drive.name.Replace("_Contra_Drive", "_Rotor_Rear"));
            if (front == null || rear == null) throw new InvalidOperationException("Missing drive axis: " + drive.name);
            Vector3 forward = (front.position - rear.position).normalized;
            Vector3 up = aircraft.transform.up;
            Vector3 right = Vector3.Cross(up, forward).normalized;
            if (Vector3.Dot(forward, aircraft.transform.forward) < .9999f ||
                Vector3.Cross(forward, drive.position - rear.position).sqrMagnitude > .000001f)
                throw new InvalidOperationException("Invalid drive alignment: " + drive.name);

            var vertices = new Vector3[Sections.Length * Sides];
            var triangles = new List<int>(360);
            for (int ring = 0; ring < Sections.Length; ring++)
            {
                var section = Sections[ring];
                Vector3 center = drive.position - forward * ((section.Station - DriveStation) * CadToMeters);
                for (int point = 0; point < Sides; point++)
                {
                    float angle = 2f * Mathf.PI * point / Sides;
                    Vector3 radial = Mathf.Cos(angle) * right + Mathf.Sin(angle) * up;
                    vertices[ring * Sides + point] = part.transform.InverseTransformPoint(center + radial * (section.Radius * CadToMeters));
                }
            }
            for (int ring = 0; ring < Sections.Length - 1; ring++)
            {
                for (int point = 0; point < Sides; point++)
                {
                    int a = ring * Sides + point;
                    int b = ring * Sides + (point + 1) % Sides;
                    triangles.AddRange(new[] { a, a + Sides, b, b, a + Sides, b + Sides });
                }
            }
            int last = (Sections.Length - 1) * Sides;
            for (int point = 1; point < Sides - 1; point++)
            {
                triangles.AddRange(new[] { 0, point, point + 1, last, last + point + 1, last + point });
            }
            var hull = new Mesh { name = drive.name.Replace("_Contra_Drive", "_Nacelle_Hull") };
            hull.vertices = vertices;
            hull.SetTriangles(triangles, 0);
            hull.RecalculateBounds();
            return hull;
        }
    }
}
