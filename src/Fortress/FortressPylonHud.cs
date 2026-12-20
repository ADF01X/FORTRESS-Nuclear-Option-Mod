using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace DFB.Fortress
{
    internal static class FortressPylonHud
    {
        private static readonly System.Reflection.FieldInfo Sets = AccessTools.Field(typeof(PylonIndicator), "pylonElementSets");
        private static readonly System.Reflection.FieldInfo ScreenOwner = AccessTools.Field(typeof(TacScreen), "aircraft");

        internal static void BeforeStart(PylonIndicator __instance)
        {
            if (!GameManager.GetLocalAircraft(out var aircraft) || aircraft == null ||
                aircraft.definition?.jsonKey != AircraftRegistry.Key) return;

            // The Darkreach indicator belongs to Cockpit's native tactical
            // display, which is instantiated after local aircraft handoff.
            var screen = __instance.GetComponentInParent<TacScreen>(true);
            if (screen != null && ScreenOwner?.GetValue(screen) is Aircraft owner && owner != aircraft) return;

            var stations = aircraft.weaponManager.hardpointSets.SelectMany(set => set.hardpoints)
                .Where(hardpoint => hardpoint.HardpointIndex >= 0)
                .GroupBy(hardpoint => hardpoint.HardpointIndex)
                .ToDictionary(group => group.Key, group => group.First());
            if (stations.Count == 0) return;
            int count = stations.Keys.Max() + 1;
            if (Sets == null) throw new InvalidOperationException("The native pylon HUD no longer exposes its element sets.");
            var current = (Array)Sets.GetValue(__instance);
            if (current != null && current.Length >= count) return;

            ConfigureIndicator(__instance, aircraft.transform, stations, count);
            Plugin.Log.LogInfo($"Configured Fortress native pylon HUD with {count} indexed indicators on {__instance.name}.");
        }

        private static void ConfigureIndicator(PylonIndicator indicator, Transform aircraft, Dictionary<int, Hardpoint> stations, int count)
        {
            var elementType = Sets.FieldType.GetElementType();
            var imagesField = AccessTools.Field(elementType, "pylonImages");
            var textsField = AccessTools.Field(elementType, "pylonTexts");
            if (imagesField == null || textsField == null)
                throw new InvalidOperationException("The native pylon HUD element structure is unsupported.");

            var original = ((Array)Sets.GetValue(indicator))?.Cast<object>().Where(set => set != null).ToArray()
                ?? Array.Empty<object>();
            var images = original.SelectMany(set => (Image[])imagesField.GetValue(set) ?? Array.Empty<Image>())
                .Where(image => image != null).Distinct().ToArray();
            var texts = original.SelectMany(set => (TextMeshProUGUI[])textsField.GetValue(set) ?? Array.Empty<TextMeshProUGUI>())
                .Where(label => label != null).Distinct().ToArray();

            var parent = indicator.GetComponentInParent<RectTransform>(true);
            if (parent == null) throw new InvalidOperationException("Fortress native pylon HUD has no RectTransform.");
            var sampleImage = images.FirstOrDefault(image => image.sprite != null) ?? images.FirstOrDefault();
            var sampleText = texts.FirstOrDefault(text => text.font != null);
            var panelBounds = GraphicBounds(parent, images.Cast<Graphic>().Concat(texts));
            float fontSize = sampleText == null ? 15f : sampleText.fontSize * parent.InverseTransformVector(
                sampleText.transform.TransformVector(Vector3.up)).magnitude;
            fontSize = Mathf.Max(fontSize, 1f);
            int columns = (count + 1) / 2;
            float cellWidth = Mathf.Clamp(panelBounds.size.x / columns, fontSize * 2.15f, fontSize * 3.2f);
            float cellHeight = fontSize * 2.35f;
            var panel = CreateRect("Fortress Pylon Status", parent, (Vector2)panelBounds.center,
                new Vector2(cellWidth * columns, cellHeight * 2f), parent.pivot);

            var wing = stations.Where(pair => pair.Key >= 7 && pair.Key <= 14 && pair.Value.transform != null)
                .Select(pair => (index: pair.Key, x: aircraft.InverseTransformPoint(pair.Value.transform.position).x))
                .OrderBy(pair => pair.x).ToArray();
            var wingOrder = wing.Select((station, position) => (station.index, position))
                .ToDictionary(pair => pair.index, pair => pair.position);
            var left = wing.Where(pair => pair.x < 0f).Reverse().Select(pair => pair.index).ToArray();
            var right = wing.Where(pair => pair.x >= 0f).Select(pair => pair.index).ToArray();

            var replacements = Array.CreateInstance(elementType, count);
            for (int index = 0; index < count; index++)
            {
                string label;
                int row, column;
                if (count == 16 && wingOrder.Count == 8)
                {
                    bool isWing = wingOrder.TryGetValue(index, out var position);
                    row = isWing ? 0 : 1;
                    column = isWing ? position : index == 15 ? 7 : index;
                    int port = Array.IndexOf(left, index);
                    int starboard = Array.IndexOf(right, index);
                    label = isWing ? (port >= 0 ? $"L{port + 1}" : $"R{starboard + 1}") : index == 15 ? "GUN" : $"B{index + 1}";
                }
                else
                {
                    row = index / columns;
                    column = index % columns;
                    label = (index + 1).ToString();
                }
                var cell = CreateRect($"Station {index} {label}", panel,
                    new Vector2((column + .5f - columns * .5f) * cellWidth, (.5f - row) * cellHeight),
                    new Vector2(cellWidth, cellHeight), new Vector2(.5f, .5f));
                float markerSize = fontSize * .59f;
                var marker = CreateRect("Marker", cell, new Vector2(0f, fontSize * .54f),
                    Vector2.one * markerSize, new Vector2(.5f, .5f)).gameObject.AddComponent<Image>();
                marker.sprite = sampleImage?.sprite;
                marker.preserveAspect = true;
                marker.raycastTarget = false;
                marker.color = MarkerColor(sampleImage);
                var text = CreateRect("Label", cell, new Vector2(0f, -fontSize * .43f),
                    new Vector2(cellWidth, fontSize * 1.28f), new Vector2(.5f, .5f)).gameObject.AddComponent<TextMeshProUGUI>();
                if (sampleText != null)
                {
                    text.font = sampleText.font;
                    text.fontSharedMaterial = sampleText.fontSharedMaterial;
                    text.color = sampleText.color;
                }
                text.text = label;
                text.fontSize = fontSize * .8f;
                text.alignment = TextAlignmentOptions.Center;
                text.raycastTarget = false;

                var element = Activator.CreateInstance(elementType, nonPublic: true);
                imagesField.SetValue(element, new[] { marker });
                textsField.SetValue(element, new[] { text });
                replacements.SetValue(element, index);
            }
            foreach (var image in images) image.enabled = false;
            foreach (var label in texts) label.enabled = false;
            Sets.SetValue(indicator, replacements);
        }

        private static Bounds GraphicBounds(RectTransform parent, IEnumerable<Graphic> graphics)
        {
            var corners = new Vector3[4];
            var bounds = new Bounds();
            bool empty = true;
            foreach (var graphic in graphics)
            {
                graphic.rectTransform.GetWorldCorners(corners);
                foreach (var corner in corners)
                {
                    var point = parent.InverseTransformPoint(corner);
                    if (empty) { bounds = new Bounds(point, Vector3.zero); empty = false; }
                    else bounds.Encapsulate(point);
                }
            }
            return bounds;
        }

        private static RectTransform CreateRect(string name, RectTransform parent, Vector2 position, Vector2 size, Vector2 anchor)
        {
            var rect = (RectTransform)new GameObject(name, typeof(RectTransform)).transform;
            rect.SetParent(parent, false);
            rect.gameObject.layer = parent.gameObject.layer;
            rect.anchorMin = rect.anchorMax = anchor;
            rect.pivot = new Vector2(.5f, .5f);
            rect.anchoredPosition = position;
            rect.sizeDelta = size;
            return rect;
        }

        private static Color MarkerColor(Image sample)
        {
            if (sample == null) return new Color(.4f, 1f, .62f);
            Color.RGBToHSV(sample.color, out var hue, out var saturation, out var value);
            var color = Color.HSVToRGB(hue, Mathf.Max(saturation, .65f), Mathf.Max(value, .6f));
            color.a = Mathf.Max(sample.color.a, .65f);
            return color;
        }
    }
}
