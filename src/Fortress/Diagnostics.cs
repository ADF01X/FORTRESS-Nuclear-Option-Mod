using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class Diagnostics
    {
        [Serializable] internal class Report
        {
            public string gameVersion, unityVersion;
            public List<Definition> aircraft = new List<Definition>();
            public List<Definition> hangars = new List<Definition>();
        }
        [Serializable] internal class Definition
        {
            public string key, name;
            public Vector3 declaredDimensions, rendererSize;
            public List<string> allowedAircraft = new List<string>();
            public List<Node> nodes = new List<Node>();
        }
        [Serializable] internal class Node
        {
            public string path;
            public Vector3 position, rotation, scale;
            public List<string> components = new List<string>();
            public Vector3 meshSize;
        }
        private static string PathOf(Transform t, Transform root)
        {
            if (t == root) return "$";
            return PathOf(t.parent, root) + "/" + t.name;
        }
        private static Definition Describe(UnitDefinition def, bool detailed)
        {
            var row = new Definition { key = def.jsonKey, name = def.unitName,
                declaredDimensions = new Vector3(def.width, def.height, def.length) };
            if (!def.unitPrefab) return row;
            var root = def.unitPrefab.transform;
            var bounds = new Bounds(); bool first = true;
            foreach (var mf in def.unitPrefab.GetComponentsInChildren<MeshFilter>(true))
            {
                if (!mf.sharedMesh) continue;
                var b = mf.sharedMesh.bounds;
                for (int mask = 0; mask < 8; mask++)
                {
                    var p = b.center + Vector3.Scale(b.extents, new Vector3((mask & 1) == 0 ? -1 : 1,
                        (mask & 2) == 0 ? -1 : 1, (mask & 4) == 0 ? -1 : 1));
                    p = root.InverseTransformPoint(mf.transform.TransformPoint(p));
                    if (first) { bounds = new Bounds(p, Vector3.zero); first = false; } else bounds.Encapsulate(p);
                }
            }
            row.rendererSize = bounds.size;
            var hangar = def.unitPrefab.GetComponentInChildren<Hangar>(true);
            if (hangar != null)
            {
                var allowed = AccessTools.Field(typeof(Hangar), "availableAircraft").GetValue(hangar) as AircraftDefinition[];
                if (allowed != null) row.allowedAircraft = allowed.Where(a => a != null).Select(a => a.jsonKey).ToList();
            }
            if (detailed)
            foreach (var t in def.unitPrefab.GetComponentsInChildren<Transform>(true))
            {
                var mf = t.GetComponent<MeshFilter>();
                row.nodes.Add(new Node { path = PathOf(t, root), position = root.InverseTransformPoint(t.position),
                    rotation = t.localEulerAngles, scale = t.localScale,
                    components = t.GetComponents<Component>().Where(c => c != null).Select(c => c.GetType().Name).ToList(),
                    meshSize = mf != null && mf.sharedMesh != null ? mf.sharedMesh.bounds.size : Vector3.zero });
            }
            return row;
        }
        internal static void Write(Encyclopedia enc)
        {
            var report = new Report { gameVersion = Application.version, unityVersion = Application.unityVersion };
            foreach (var a in enc.aircraft)
            {
                bool bomber = (a.unitName ?? "").ToLowerInvariant().Contains("darkreach") || a.jsonKey == "Bomber1";
                report.aircraft.Add(Describe(a, bomber));
            }
            foreach (var def in Encyclopedia.Lookup.Values)
                if (def.unitPrefab != null && def.unitPrefab.GetComponentInChildren<Hangar>(true) != null)
                    report.hangars.Add(Describe(def, true));
            File.WriteAllText(Path.Combine(Plugin.DirectoryPath, "game-dimensions.json"), JsonUtility.ToJson(report, true));
            Plugin.Log.LogInfo($"Inspected {report.aircraft.Count} aircraft and {report.hangars.Count} hangar definitions.");
        }
    }
}
