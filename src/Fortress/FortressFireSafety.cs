using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

namespace DFB.Fortress
{
    // Visual-geometry ray queries do not add physics colliders or alter hangar fit.
    public sealed class FortressFireSafety : MonoBehaviour
    {
        [SerializeField] private Aircraft aircraft;
        [SerializeField] private Transform[] pivots;
        private static ModelAsset preparedModel;
        private static Task<MeshTree[]> preparation;
        private static RotorSweep[] rotorSweeps;
        private Entry[] entries;
        private bool reportedFailure;
        private readonly Dictionary<(Transform Turret, Vector3 Origin, Vector3 Direction), bool> boreResults =
            new Dictionary<(Transform, Vector3, Vector3), bool>();
        private int frame = -1;
        private float fixedTime;
        private bool fixedStep;
        private int poseSample;
        private readonly struct RotorSweep
        {
            internal readonly int Pivot;
            internal readonly Vector3 Axis;
            internal readonly float Minimum, Maximum, RadiusSquared;

            internal RotorSweep(int pivot, Vector3 axis, float minimum, float maximum, float radius)
            {
                Pivot = pivot;
                Axis = axis;
                Minimum = minimum;
                Maximum = maximum;
                RadiusSquared = radius * radius;
            }

            internal bool Hit(Vector3 point, Vector3 direction, float near, float far)
            {
                float axialPosition = Vector3.Dot(point, Axis);
                float axialRate = Vector3.Dot(direction, Axis);
                if (Mathf.Abs(axialRate) < 1e-8f)
                {
                    if (axialPosition < Minimum || axialPosition > Maximum) return false;
                }
                else
                {
                    float a = (Minimum - axialPosition) / axialRate;
                    float b = (Maximum - axialPosition) / axialRate;
                    near = Mathf.Max(near, Mathf.Min(a, b));
                    far = Mathf.Min(far, Mathf.Max(a, b));
                    if (near > far) return false;
                }
                var radial = point - axialPosition * Axis;
                var rate = direction - axialRate * Axis;
                float closest = rate.sqrMagnitude > 1e-9f
                    ? Mathf.Clamp(-Vector3.Dot(radial, rate) / rate.sqrMagnitude, near, far)
                    : near;
                return (radial + rate * closest).sqrMagnitude <= RadiusSquared;
            }
        }
        private sealed class Entry
        {
            internal Transform Transform, Turret;
            internal MeshTree Tree;
            internal int Frame = -1;
            internal Matrix4x4 Inverse;
        }
        private sealed class MeshSnapshot
        {
            internal int Index;
            internal Vector3[] Vertices;
            internal int[] Indices;
        }
        internal void Configure(Aircraft owner, Transform[] nodes)
        {
            aircraft = owner; pivots = nodes;
            var model = AircraftRegistry.Model;
            if (preparedModel == model && preparation != null) return;
            var snapshots = new List<MeshSnapshot>();
            var rotatingBounds = new Dictionary<int, (float Minimum, float Maximum, float RadiusSquared)>();
            for (int i = 0; i < model.Nodes.Count; i++)
            {
                var node = model.Nodes[i];
                if (node.Mesh == null || IsStore(model, i)) continue;
                int rotor = RotatingAncestor(model, i, out var toRotor);
                if (rotor >= 0)
                {
                    var axis = model.Nodes[rotor].Axis.normalized;
                    if (!rotatingBounds.TryGetValue(rotor, out var bounds))
                        bounds = (float.PositiveInfinity, float.NegativeInfinity, 0f);
                    foreach (var vertex in node.Mesh.vertices)
                    {
                        var point = toRotor.MultiplyPoint3x4(vertex);
                        float axial = Vector3.Dot(point, axis);
                        bounds.Minimum = Mathf.Min(bounds.Minimum, axial);
                        bounds.Maximum = Mathf.Max(bounds.Maximum, axial);
                        bounds.RadiusSquared = Mathf.Max(bounds.RadiusSquared, (point - axial * axis).sqrMagnitude);
                    }
                    rotatingBounds[rotor] = bounds;
                    continue;
                }
                // Unity mesh buffers are copied on the main thread during registration.
                snapshots.Add(new MeshSnapshot { Index = i, Vertices = node.Mesh.vertices, Indices = node.Mesh.triangles });
            }
            var derivedSweeps = new List<RotorSweep>(rotatingBounds.Count);
            foreach (var item in rotatingBounds)
            {
                var bounds = item.Value;
                derivedSweeps.Add(new RotorSweep(item.Key, model.Nodes[item.Key].Axis.normalized, bounds.Minimum - .02f,
                    bounds.Maximum + .02f, Mathf.Sqrt(bounds.RadiusSquared) + .03f));
            }
            rotorSweeps = derivedSweeps.ToArray();
            preparedModel = model;
            int count = model.Nodes.Count;
            preparation = Task.Run(() =>
            {
                var trees = new MeshTree[count];
                foreach (var snapshot in snapshots)
                {
                    trees[snapshot.Index] = new MeshTree(snapshot.Vertices, snapshot.Indices);
                    snapshot.Vertices = null; snapshot.Indices = null;
                }
                return trees;
            });
        }
        private static bool IsStore(ModelAsset model, int index)
        {
            for (int p = index; p >= 0; p = model.Nodes[p].Parent)
                if (model.Nodes[p].Kind == 11) return true;
            return false;
        }

        private static int RotatingAncestor(ModelAsset model, int index, out Matrix4x4 toRotor)
        {
            toRotor = Matrix4x4.identity;
            // Most visual meshes are stationary. Only build a transform for rotating ones.
            int rotor = index;
            while (rotor >= 0 && model.Nodes[rotor].Kind != 1) rotor = model.Nodes[rotor].Parent;
            if (rotor < 0) return -1;
            for (int p = index; p != rotor; p = model.Nodes[p].Parent)
            {
                var node = model.Nodes[p];
                toRotor = Matrix4x4.TRS(node.Position, node.Rotation, node.Scale) * toRotor;
            }
            return rotor;
        }
        internal bool GeometryReady => preparation != null && preparation.Status == TaskStatus.RanToCompletion;
        private bool Prepare()
        {
            // A trigger query never waits for construction of the detailed model's acceleration data.
            if (!GeometryReady)
            {
                if (preparation != null && preparation.IsFaulted && !reportedFailure)
                {
                    reportedFailure = true;
                    Plugin.Log.LogError("Fortress visual clearance preparation failed: " + preparation.Exception);
                }
                return false;
            }
            var trees = preparation.Result;
            var entriesList = new List<Entry>(); var model = AircraftRegistry.Model;
            for (int i = 0; i < model.Nodes.Count; i++)
            {
                if (trees[i] == null) continue;
                Transform turret = null;
                for (int p = i; p >= 0; p = model.Nodes[p].Parent)
                    if (model.Nodes[p].Kind == 3 || model.Nodes[p].Kind == NativeBattery.RearYawKind) { turret = pivots[p]; break; }
                entriesList.Add(new Entry { Transform = pivots[i], Turret = turret, Tree = trees[i] });
            }
            entries = entriesList.ToArray();
            return true;
        }
        internal bool ClearBore(Vector3 origin, Vector3 direction, Transform ownTurret)
        {
            if (aircraft == null || aircraft.disabled || pivots == null || AircraftRegistry.Model == null) return false;
            if (entries == null && !Prepare()) return false;
            bool inFixedStep = Time.inFixedTimeStep;
            int currentFrame = Time.frameCount;
            float currentFixedTime = Time.fixedTime;
            if (frame != currentFrame || fixedTime != currentFixedTime || fixedStep != inFixedStep)
            {
                frame = currentFrame;
                fixedTime = currentFixedTime;
                fixedStep = inFixedStep;
                poseSample++;
                boreResults.Clear();
            }
            var key = (ownTurret, origin, direction);
            if (!boreResults.TryGetValue(key, out bool clear))
            {
                clear = TraceBore(origin, direction, ownTurret);
                boreResults.Add(key, clear);
            }
            return clear;
        }

        private bool TraceBore(Vector3 origin, Vector3 direction, Transform ownTurret)
        {
            foreach (var entry in entries)
            {
                if (entry.Transform == null || !entry.Transform.gameObject.activeInHierarchy ||
                    (ownTurret != null && entry.Turret == ownTurret)) continue;
                if (entry.Frame != poseSample)
                {
                    entry.Inverse = entry.Transform.worldToLocalMatrix;
                    entry.Frame = poseSample;
                }
                var point = entry.Inverse.MultiplyPoint3x4(origin);
                var vector = entry.Inverse.MultiplyVector(direction);
                if (entry.Tree.Hit(point, vector, .03f, 150f)) return false;
            }
            foreach (var rotor in rotorSweeps)
            {
                var pivot = pivots[rotor.Pivot];
                if (pivot != null && rotor.Hit(pivot.InverseTransformPoint(origin), pivot.InverseTransformVector(direction), .03f, 150f))
                    return false;
            }
            return true;
        }
        internal Rigidbody Body => aircraft != null ? aircraft.rb : null;

        private sealed class MeshTree
        {
            private struct Triangle { internal Vector3 A, E1, E2, Min, Max, Center; }
            private sealed class Branch { internal Vector3 Min, Max; internal int Start, Count; internal Branch Left, Right; }
            private readonly Triangle[] triangles;
            private readonly Branch root;
            internal MeshTree(Vector3[] vertices, int[] indices)
            {
                triangles = new Triangle[indices.Length / 3];
                for (int i = 0; i < triangles.Length; i++)
                {
                    var a = vertices[indices[i * 3]]; var b = vertices[indices[i * 3 + 1]]; var c = vertices[indices[i * 3 + 2]];
                    triangles[i] = new Triangle { A = a, E1 = b - a, E2 = c - a,
                        Min = Vector3.Min(a, Vector3.Min(b, c)), Max = Vector3.Max(a, Vector3.Max(b, c)), Center = (a + b + c) / 3 };
                }
                root = Build(0, triangles.Length);
            }
            private Branch Build(int start, int count)
            {
                var min = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
                var max = -min;
                for (int i = start; i < start + count; i++) { min = Vector3.Min(min, triangles[i].Min); max = Vector3.Max(max, triangles[i].Max); }
                var branch = new Branch { Min = min, Max = max, Start = start, Count = count };
                if (count <= 12) return branch;
                var extent = max - min; int axis = extent.x > extent.y ? (extent.x > extent.z ? 0 : 2) : (extent.y > extent.z ? 1 : 2);
                int half = count / 2;
                Partition(start, start + count - 1, start + half, axis);
                branch.Left = Build(start, half); branch.Right = Build(start + half, count - half); branch.Count = 0;
                return branch;
            }
            private void Partition(int low, int high, int middle, int axis)
            {
                while (low < high)
                {
                    float pivot = triangles[low + (high - low) / 2].Center[axis];
                    int left = low, right = high;
                    while (left <= right)
                    {
                        while (left <= high && triangles[left].Center[axis] < pivot) left++;
                        while (right >= low && triangles[right].Center[axis] > pivot) right--;
                        if (left > right) break;
                        var swap = triangles[left]; triangles[left] = triangles[right]; triangles[right] = swap;
                        left++; right--;
                    }
                    if (middle <= right) high = right;
                    else if (middle >= left) low = left;
                    else return;
                }
            }
            internal bool Hit(Vector3 origin, Vector3 direction, float near, float far) => Hit(root, origin, direction, near, far);
            private bool Hit(Branch branch, Vector3 o, Vector3 d, float near, float far)
            {
                float t0 = near, t1 = far;
                for (int axis = 0; axis < 3; axis++)
                {
                    if (Mathf.Abs(d[axis]) < 1e-9f) { if (o[axis] < branch.Min[axis] || o[axis] > branch.Max[axis]) return false; continue; }
                    float a = (branch.Min[axis] - o[axis]) / d[axis], b = (branch.Max[axis] - o[axis]) / d[axis];
                    if (a > b) { float swap = a; a = b; b = swap; }
                    t0 = Mathf.Max(t0, a); t1 = Mathf.Min(t1, b); if (t1 < t0) return false;
                }
                if (branch.Left != null) return Hit(branch.Left, o, d, near, far) || Hit(branch.Right, o, d, near, far);
                for (int i = branch.Start; i < branch.Start + branch.Count; i++)
                {
                    var triangle = triangles[i]; Vector3 p = Vector3.Cross(d, triangle.E2); float determinant = Vector3.Dot(triangle.E1, p);
                    if (Mathf.Abs(determinant) < 1e-9f) continue;
                    float inverse = 1f / determinant; Vector3 offset = o - triangle.A; float u = Vector3.Dot(offset, p) * inverse;
                    if (u < 0 || u > 1) continue;
                    Vector3 q = Vector3.Cross(offset, triangle.E1); float v = Vector3.Dot(d, q) * inverse;
                    if (v < 0 || u + v > 1) continue;
                    float distance = Vector3.Dot(triangle.E2, q) * inverse;
                    if (distance > near && distance < far) return true;
                }
                return false;
            }
        }
    }
}
