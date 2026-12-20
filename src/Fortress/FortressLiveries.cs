using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed class FortressLiveries : MonoBehaviour
    {
        private sealed class PaletteFile
        {
            public int Version { get; set; }
            public Palette[] Palettes { get; set; }
        }

        private sealed class Palette
        {
            public int? Index { get; set; }
            public string Key { get; set; }
            public string Title { get; set; }
            public Dictionary<string, Paint> Materials { get; set; }
            public Dictionary<string, Paint> Trim { get; set; }
            public byte[] PatternPng { get; set; }
            [JsonIgnore] internal Texture2D Pattern;
        }

        private sealed class Paint
        {
            public float[] Rgb { get; set; }
            public float? Roughness { get; set; }
            public float? Metallic { get; set; }
            public byte[] PatternPng { get; set; }
            [JsonIgnore] internal Texture2D Pattern;
        }

        private static readonly int BaseColor = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorProperty = Shader.PropertyToID("_Color");
        private static readonly int Metallic = Shader.PropertyToID("_Metallic");
        private static readonly int Smoothness = Shader.PropertyToID("_Smoothness");
        private static readonly int Glossiness = Shader.PropertyToID("_Glossiness");
        private static readonly int BaseMap = Shader.PropertyToID("_BaseMap");
        private static readonly int MainTex = Shader.PropertyToID("_MainTex");
        private const string WreckFinishPrefix = "DFB_Livery_Wreck_";
        private const string AuxiliaryUndersideFinish = "DFB_Livery_Cloud_Grey_Underside";
        private const string DefaultKey = "ice_oxide";
        private const string TrimMarker = "_OxideTrim_";
        private static readonly Dictionary<(Material Base, bool Patterned, string Trim), Material[]> variants = new();
        private static Palette[] palettes;
        private static Dictionary<int, int> palettePositions;
        private static int defaultPosition;
        private static ConfigEntry<string> lastSelected;

        [SerializeField] private MeshRenderer[] surfaces;
        [SerializeField] private Material[] baseFinishes;
        [SerializeField] private bool[] patternedSkin;
        [SerializeField] private string[] trimFinishes;
        private int appliedIndex = -1;

        internal static void Install(Harmony harmony, ConfigFile config)
        {
            lastSelected = config.Bind("Fortress Liveries", "LastSelected", DefaultKey,
                "Paint scheme remembered when you choose a FORTRESS livery in the aircraft loadout menu.");
            harmony.Patch(AccessTools.Method(typeof(LiveryBehaviour), nameof(LiveryBehaviour.SetKey)),
                prefix: new HarmonyMethod(typeof(FortressLiveries), nameof(SetNativePaint)));
            harmony.Patch(AccessTools.Method(typeof(LoadoutSelector), nameof(LoadoutSelector.LoadDefaults)),
                prefix: new HarmonyMethod(typeof(FortressLiveries), nameof(RestorePlayerPreference)));
            harmony.Patch(AccessTools.Method(typeof(LoadoutSelector), nameof(LoadoutSelector.SelectLivery)),
                postfix: new HarmonyMethod(typeof(FortressLiveries), nameof(RememberPlayerPreference)));
            harmony.Patch(AccessTools.Method(typeof(LoadoutSelector), nameof(LoadoutSelector.GetLiveryOptions)),
                postfix: new HarmonyMethod(typeof(FortressLiveries), nameof(ShowFactionNeutralLiveries)));
        }

        internal static void Configure(Aircraft aircraft, AircraftParameters parameters, Transform[] nodes)
        {
            using (var stream = FortressEmbeddedAssets.Open(FortressEmbeddedAssets.LiveriesFile))
            using (var reader = new StreamReader(stream))
                palettes = ReadPalettes(reader.ReadToEnd());
            palettePositions = palettes.Select((style, position) => (Index: style.Index.Value, Position: position))
                .ToDictionary(entry => entry.Index, entry => entry.Position);
            defaultPosition = Array.FindIndex(palettes, style => style.Key == DefaultKey);

            var finishes = new HashSet<string>(palettes.SelectMany(style => style.Materials.Keys), StringComparer.Ordinal);
            var trim = new HashSet<string>(palettes.Where(style => style.Trim != null).SelectMany(style => style.Trim.Keys),
                StringComparer.Ordinal);
            var paintable = nodes.Select(node => node.GetComponent<MeshRenderer>())
                .Where(renderer => renderer != null && renderer.sharedMaterial != null &&
                    (finishes.Contains(renderer.sharedMaterial.name) || trim.Contains(TrimFinish(renderer.name)))).ToArray();
            var existing = new HashSet<string>(paintable.Select(renderer => renderer.sharedMaterial.name), StringComparer.Ordinal);
            var missing = finishes.Except(existing).ToArray();
            if (missing.Length != 0)
                throw new InvalidDataException("Fortress liveries refer to missing model finishes: " + string.Join(", ", missing));

            var livery = aircraft.gameObject.AddComponent<FortressLiveries>();
            livery.surfaces = paintable;
            livery.baseFinishes = paintable.Select(renderer => renderer.sharedMaterial).ToArray();
            livery.patternedSkin = paintable.Select(renderer =>
                renderer.name.Contains("_LiverySkin_", StringComparison.Ordinal)).ToArray();
            livery.trimFinishes = paintable.Select(renderer => TrimFinish(renderer.name)).ToArray();
            var missingTrim = trim.Except(livery.trimFinishes).ToArray();
            if (missingTrim.Length != 0)
                throw new InvalidDataException("Fortress liveries refer to missing trim: " + string.Join(", ", missingTrim));
            if (palettes.Any(style => style.PatternPng != null) && !livery.patternedSkin.Any(projected => projected))
                throw new InvalidDataException("Fortress model is missing its paint atlas surfaces.");
            // The game serializes built-in liveries by numeric slot. Retired slots resolve to the default.
            parameters.liveries = Enumerable.Range(0, palettes[palettes.Length - 1].Index.Value + 1)
                .Select(index => new AircraftParameters.Livery { name = palettes[PalettePosition(index)].Title, faction = null })
                .ToList();
            livery.ApplyPalette(defaultPosition);
            Plugin.Log.LogInfo($"Fortress liveries: {string.Join(" / ", palettes.Select(style => style.Title))}; " +
                $"paint_batches={paintable.Length};atlas_batches={livery.patternedSkin.Count(projected => projected)};" +
                $"material_finishes={existing.Count};native_loadout_selection=True.");
        }

        private static Palette[] ReadPalettes(string content)
        {
            var file = JsonConvert.DeserializeObject<PaletteFile>(content);
            bool Unit(float value) => float.IsFinite(value) && value >= 0f && value <= 1f;
            bool ValidPaint(Paint paint) => paint?.Rgb?.Length == 3 && paint.Rgb.All(Unit) &&
                Unit(paint.Roughness ?? 0f) && Unit(paint.Metallic ?? 0f);
            bool ValidPattern(byte[] png) => png == null ||
                (png.Length >= 33 && png.Length <= 2000000 && png[0] == 137 && png[1] == 80 && png[2] == 78 && png[3] == 71);
            if (file?.Version != 1 || file.Palettes == null || file.Palettes.Length < 2 ||
                file.Palettes.Any(style => string.IsNullOrWhiteSpace(style?.Key) || string.IsNullOrWhiteSpace(style.Title) ||
                    style.Materials == null || style.Materials.Count == 0 ||
                    style.Materials.Values.Any(paint => !ValidPaint(paint)) ||
                    (style.Trim?.Any(entry => string.IsNullOrWhiteSpace(entry.Key) || !ValidPaint(entry.Value) ||
                        !ValidPattern(entry.Value.PatternPng)) ?? false) ||
                    !ValidPattern(style.PatternPng)) ||
                file.Palettes.Select(style => style.Key).Distinct(StringComparer.Ordinal).Count() != file.Palettes.Length ||
                !file.Palettes.Any(style => style.Key == DefaultKey))
                throw new InvalidDataException("Invalid embedded Fortress livery palettes.");

            for (int position = 0; position < file.Palettes.Length; position++)
                file.Palettes[position].Index ??= position;
            var indices = file.Palettes.Select(style => style.Index.Value).ToArray();
            if (indices[0] < 0 || !indices.Zip(indices.Skip(1), (previous, next) => previous < next).All(ordered => ordered))
                throw new InvalidDataException("Fortress built-in livery slots must be nonnegative, unique, and ordered.");
            return file.Palettes;
        }

        private static IEnumerable<Palette> MenuPalettes() =>
            palettes.Where((_, index) => index != defaultPosition).Prepend(palettes[defaultPosition]);

        private static void ShowFactionNeutralLiveries(List<(LiveryKey key, string label)> resultsList, AircraftDefinition aircraft)
        {
            if (palettePositions == null || aircraft != AircraftRegistry.Definition) return;
            resultsList.RemoveAll(option => option.key.Type == LiveryKey.KeyType.Builtin);
            resultsList.InsertRange(0, MenuPalettes().Select(style => (new LiveryKey(style.Index.Value), style.Title)));
        }

        private static bool SetNativePaint(Aircraft ___aircraft, LiveryKey key)
        {
            var paint = ___aircraft != null ? ___aircraft.GetComponent<FortressLiveries>() : null;
            if (paint == null) return true;
            bool embedded = key.Type == LiveryKey.KeyType.Builtin;
            // Custom liveries are painted by the game on the model's original finishes.
            paint.ApplyPalette(embedded ? PalettePosition(key.Index) : -1);
            return !embedded;
        }

        private static int PalettePosition(int index) => palettePositions.TryGetValue(index, out int position) ? position : defaultPosition;

        private static string TrimFinish(string name)
        {
            int marker = name.IndexOf(TrimMarker, StringComparison.Ordinal);
            if (marker < 0) return "";
            int start = marker + TrimMarker.Length;
            int end = name.IndexOf('_', start);
            return end > start ? name.Substring(start, end - start) : "";
        }

        private void ApplyPalette(int position)
        {
            if (position == appliedIndex) return;
            for (int i = 0; i < surfaces.Length; i++)
                if (surfaces[i] != null)
                    surfaces[i].sharedMaterial = Finish(baseFinishes[i], position, patternedSkin[i], trimFinishes[i], out _);
            appliedIndex = position;
        }

        private static Texture2D PatternFor(byte[] png, ref Texture2D cached, string title)
        {
            if (cached != null) return cached;
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, true, false)
            {
                name = "FORTRESS " + title,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Trilinear,
                anisoLevel = 4
            };
            if (!ImageConversion.LoadImage(texture, png, true))
            {
                Destroy(texture);
                throw new InvalidDataException("Unreadable Fortress paint texture: " + title);
            }
            return cached = texture;
        }

        private static Material Finish(Material original, int index, bool projectedSkin, string trim, out Texture2D map)
        {
            map = null;
            if (index < 0) return original;
            bool debris = original.name.StartsWith(WreckFinishPrefix, StringComparison.Ordinal);
            var name = debris ? original.name.Substring(WreckFinishPrefix.Length) : original.name;
            var palette = palettes[index];
            Paint paint = null;
            bool hasTrim = palette.Trim?.TryGetValue(trim, out paint) ?? false;
            if (!hasTrim && !palette.Materials.TryGetValue(name, out paint)) return original;
            if (hasTrim && paint.PatternPng != null)
                map = PatternFor(paint.PatternPng, ref paint.Pattern, palette.Title + " " + trim);
            if (!hasTrim && projectedSkin && UsesPattern(palette, name))
                map = PatternFor(palette.PatternPng, ref palette.Pattern, palette.Title);
            var cacheKey = (original, map != null, hasTrim ? trim : "");
            if (!variants.TryGetValue(cacheKey, out var choices))
                variants.Add(cacheKey, choices = new Material[palettes.Length]);
            if (choices[index] != null) return choices[index];

            var material = new Material(original) { name = original.name + "." + palette.Key };
            int colorId = material.HasProperty(BaseColor) ? BaseColor : ColorProperty;
            var baseColor = material.GetColor(colorId);
            float minimum = debris ? .048f : 0f, span = debris ? .40f : 1f;
            var color = new Color(minimum + span * paint.Rgb[0], minimum + span * paint.Rgb[1],
                minimum + span * paint.Rgb[2], baseColor.a);
            if (map != null)
            {
                if (material.HasProperty(BaseMap)) material.SetTexture(BaseMap, map);
                if (material.HasProperty(MainTex)) material.SetTexture(MainTex, map);
                float tone = debris ? .46f : 1f;
                color = new Color(tone, tone, tone, baseColor.a);
            }
            if (material.HasProperty(BaseColor)) material.SetColor(BaseColor, color);
            if (material.HasProperty(ColorProperty)) material.SetColor(ColorProperty, color);
            if (!debris && paint.Metallic.HasValue && material.HasProperty(Metallic))
                material.SetFloat(Metallic, paint.Metallic.Value);
            if (!debris && paint.Roughness.HasValue)
            {
                if (material.HasProperty(Smoothness)) material.SetFloat(Smoothness, 1f - paint.Roughness.Value);
                if (material.HasProperty(Glossiness)) material.SetFloat(Glossiness, 1f - paint.Roughness.Value);
            }
            return choices[index] = material;
        }

        private static bool UsesPattern(Palette palette, string finish) =>
            palette.PatternPng != null && (finish != AuxiliaryUndersideFinish ||
                palette.Key is "prism_ribs" or "survey_hazard" or "cargo_sand");

        private static void RestorePlayerPreference(Aircraft ___aircraft, List<(LiveryKey key, string label)> ___liveryOptions)
        {
            if (___aircraft == null || ___aircraft.GetComponent<FortressLiveries>() == null) return;
            if (GameManager.aircraftCustomization.TryGetValue(___aircraft.definition, out var existing))
            {
                FortressDirectionalJammers.IncludeFixedEquipment(existing.loadout);
                return;
            }
            var parameters = ___aircraft.GetAircraftParameters();
            var saved = palettes.FirstOrDefault(style => style.Key == lastSelected.Value);
            var key = new LiveryKey(saved?.Index ?? palettes[defaultPosition].Index.Value);
            int row = ___liveryOptions.FindIndex(option => option.key.Equals(key));
            GameManager.aircraftCustomization.Add(___aircraft.definition,
                new AircraftCustomization(parameters.DefaultPlayerLoadout, parameters.DefaultFuelLevel, Mathf.Max(0, row)));
        }

        private static void RememberPlayerPreference(LoadoutSelector __instance, Aircraft ___aircraft)
        {
            if (___aircraft == null || ___aircraft.GetComponent<FortressLiveries>() == null) return;
            var selected = __instance.CurrentLivery;
            if (selected.Type != LiveryKey.KeyType.Builtin || !palettePositions.TryGetValue(selected.Index, out int position)) return;
            __instance.SaveDefaults();
            lastSelected.Value = palettes[position].Key;
        }

        internal static void PaintDebris(Transform section, LiveryKey key)
        {
            if (key.Type != LiveryKey.KeyType.Builtin) return;
            int position = PalettePosition(key.Index);
            foreach (var renderer in section.GetComponentsInChildren<MeshRenderer>(true))
                if (renderer.sharedMaterial != null) renderer.sharedMaterial = Finish(renderer.sharedMaterial, position,
                    renderer.name.Contains("_LiverySkin_", StringComparison.Ordinal), "", out _);
        }

        internal static string[] AvailableTitles() => MenuPalettes().Select(style => style.Title).ToArray();
        internal static int[] AvailableIndices() => MenuPalettes().Select(style => style.Index.Value).ToArray();
        internal static bool HasPattern(int index) => palettes[PalettePosition(index)].PatternPng != null;

        internal bool VerifyPaint(int index, out int recolored) => VerifyPaint(index, out recolored, out _);

        internal bool VerifyPaint(int index, out int recolored, out int textured)
        {
            index = PalettePosition(index);
            recolored = textured = 0;
            for (int i = 0; i < surfaces.Length; i++)
            {
                var original = baseFinishes[i];
                var expected = Finish(original, index, patternedSkin[i], trimFinishes[i], out var map);
                if (surfaces[i] == null || surfaces[i].sharedMaterial != expected) return false;
                if (original != expected) recolored++;
                if (map != null)
                {
                    int slot = expected.HasProperty(BaseMap) ? BaseMap : MainTex;
                    if (!expected.HasProperty(slot) || expected.GetTexture(slot) != map) return false;
                    textured++;
                }
            }
            return true;
        }
    }
}
