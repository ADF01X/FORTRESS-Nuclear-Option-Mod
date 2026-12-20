using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace DFB.Fortress
{
    internal static class FortressStatusDiagram
    {
        private const string ResourceName = "DFB.Fortress.FortressStatus";

        internal static void Configure(AircraftParameters parameters, Aircraft aircraft, Transform templates)
        {
            GameObject template = null;
            Texture2D outline = null;
            Texture2D atlas = null;
            var sprites = new List<Sprite>();
            try
            {
                var stockTemplate = parameters.StatusDisplay;
                if (stockTemplate == null) throw new InvalidOperationException("Missing stock aircraft status template.");
                using var stream = typeof(FortressStatusDiagram).Assembly.GetManifestResourceStream(ResourceName)
                    ?? throw new InvalidDataException("The Fortress status diagram resource is missing.");
                using var asset = new BinaryReader(stream, Encoding.ASCII);
                if (new string(asset.ReadChars(8)) != "DFBSTAT1")
                    throw new InvalidDataException("Invalid Fortress status diagram.");
                outline = ReadTexture(asset, "DFB_Fortress_Status_Outline");
                atlas = ReadTexture(asset, "DFB_Fortress_Status_Masks");
                int regionCount = asset.ReadInt32();
                if (regionCount < 1 || regionCount > 64) throw new InvalidDataException("Invalid status mask count.");

                template = UnityEngine.Object.Instantiate(stockTemplate, templates, false);
                template.name = "StatusDisplay_DFB_Fortress";
                var display = template.GetComponent<StatusDisplay>();
                var backgroundField = AccessTools.Field(typeof(StatusDisplay), "aircraftBackground");
                var regionsField = AccessTools.Field(typeof(StatusDisplay), "statusDisplays");
                if (display == null || !(backgroundField?.GetValue(display) is Image background) ||
                    !(regionsField?.GetValue(display) is List<PartStatusDisplay> oldRegions))
                    throw new InvalidOperationException("The native status display layout was not found.");

                float units = background.sprite != null ? background.sprite.pixelsPerUnit : 100f;
                var outlineSprite = SpriteFor(outline, new Rect(0, 0, outline.width, outline.height), "Fortress plan view", units);
                sprites.Add(outlineSprite);
                background.sprite = outlineSprite;
                background.overrideSprite = null;
                background.type = Image.Type.Simple;
                background.preserveAspect = false;

                var nativeParts = aircraft.GetComponentsInChildren<UnitPart>(true)
                    .Select(part => part.gameObject.name).ToHashSet(StringComparer.Ordinal);
                var thresholds = oldRegions.Where(region => region?.partImage != null)
                    .GroupBy(region => region.partImage.gameObject.name, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.First().redStatusThreshold, StringComparer.Ordinal);
                var regions = new List<PartStatusDisplay>(regionCount);
                var names = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < regionCount; i++)
                {
                    string name = new string(asset.ReadChars(asset.ReadByte()));
                    int x = asset.ReadUInt16(), y = asset.ReadUInt16();
                    int width = asset.ReadUInt16(), height = asset.ReadUInt16();
                    int left = asset.ReadUInt16(), top = asset.ReadUInt16();
                    if (!nativeParts.Contains(name) || !names.Add(name) || width == 0 || height == 0 ||
                        x + width > atlas.width || y + height > atlas.height ||
                        left + width > outline.width || top + height > outline.height)
                        throw new InvalidDataException("Invalid or unmapped Fortress status mask: " + name);

                    var region = new GameObject(name, typeof(RectTransform), typeof(Image));
                    var image = region.GetComponent<Image>();
                    var sprite = SpriteFor(atlas, new Rect(x, atlas.height - y - height, width, height), "Fortress " + name, units);
                    sprites.Add(sprite);
                    image.sprite = sprite;
                    image.material = background.material;
                    image.raycastTarget = false;
                    image.color = new Color(1f, 1f, 0f, 0f);
                    var rect = image.rectTransform;
                    rect.SetParent(background.rectTransform, false);
                    rect.anchorMin = new Vector2((float)left / outline.width, 1f - (float)(top + height) / outline.height);
                    rect.anchorMax = new Vector2((float)(left + width) / outline.width, 1f - (float)top / outline.height);
                    rect.offsetMin = rect.offsetMax = Vector2.zero;
                    string thresholdName = name == aircraft.name ? "Darkreach" : name;
                    regions.Add(new PartStatusDisplay
                    {
                        partImage = image,
                        redStatusThreshold = thresholds.TryGetValue(thresholdName, out float threshold) ? threshold : 30f,
                        displayCondition = 1f
                    });
                }
                if (asset.BaseStream.ReadByte() != -1) throw new InvalidDataException("Unexpected data after the Fortress status regions.");
                foreach (var region in oldRegions)
                    if (region?.partImage != null && region.partImage != background)
                        region.partImage.gameObject.SetActive(false);
                regionsField.SetValue(display, regions);
                parameters.StatusDisplay = template;
                Plugin.Log.LogInfo($"Fortress native status diagram installed: {regions.Count} mapped parts, six depicted engines, artwork from supplied plan view.");
            }
            catch (Exception error)
            {
                if (template != null) UnityEngine.Object.Destroy(template);
                foreach (var sprite in sprites) UnityEngine.Object.Destroy(sprite);
                if (atlas != null) UnityEngine.Object.Destroy(atlas);
                if (outline != null) UnityEngine.Object.Destroy(outline);
                Plugin.Log.LogWarning("Fortress native status diagram unavailable: " + error.Message);
            }
        }

        private static Texture2D ReadTexture(BinaryReader asset, string name)
        {
            int byteCount = asset.ReadInt32();
            if (byteCount <= 0 || byteCount > 262144) throw new InvalidDataException("Invalid size for " + name);
            var bytes = asset.ReadBytes(byteCount);
            if (byteCount != bytes.Length) throw new EndOfStreamException(name);
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!texture.LoadImage(bytes, true) || texture.width != 512 || texture.height != 512)
            {
                UnityEngine.Object.Destroy(texture);
                throw new InvalidDataException("Invalid texture " + name);
            }
            texture.name = name;
            texture.filterMode = FilterMode.Bilinear;
            texture.wrapMode = TextureWrapMode.Clamp;
            return texture;
        }

        private static Sprite SpriteFor(Texture2D texture, Rect rect, string name, float pixelsPerUnit)
        {
            var sprite = Sprite.Create(texture, rect, new Vector2(.5f, .5f), pixelsPerUnit, 0, SpriteMeshType.FullRect);
            sprite.name = name;
            return sprite;
        }
    }
}
