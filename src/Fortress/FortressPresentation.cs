using System;
using System.IO;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace DFB.Fortress
{
    internal static class FortressPresentation
    {
        private static ConfigEntry<float> price, durability;
        private static Sprite bombIcon;
        internal static float AirframePriceMillions => price?.Value ?? .25f;
        private const float DefaultDamageToleranceFactor = 25f;
        private static readonly (float Pierce, float Blast) InternalDamageFloors = (10f, 8f);
        internal static float DamageToleranceFactor => durability?.Value ?? DefaultDamageToleranceFactor;
        private const string Name = "FORTRESS";
        private const string Code = "FORTRESS";
        internal const string AirframeDescription = "<b>Heavy bomber</b>\nA true fortress in the sky.\n\n" +
            "Inspired by Dima Fedotov’s animated short <i>Fortress</i>, with visual reference to his <i>Last Day of War</i>.";
        internal static Sprite SelectionArt { get; private set; }

        internal static void BindSettings(ConfigFile config)
        {
            price = config.Bind("Fortress Balance", "AirframePriceMillions", .25f,
                new ConfigDescription("Fortress airframe purchase price, in millions of game currency.", new AcceptableValueRange<float>(.001f, 10f)));
            durability = config.Bind("Fortress Balance", "DamageToleranceMultiplier", DefaultDamageToleranceFactor,
                new ConfigDescription("Fortress-only structure, engine and pilot armor tolerance. Native full health remains 100.",
                    new AcceptableValueRange<float>(1f, DefaultDamageToleranceFactor)));
            var durabilityMigrated = config.Bind("Fortress Config Migration", "DamageTolerance25Migrated", false,
                "Records the one-time upgrade from previous default armor tolerance values.");
            if (!durabilityMigrated.Value)
            {
                if (durability.Value == 4f || durability.Value == 8f || durability.Value == 10f || durability.Value == 16f)
                    durability.Value = DefaultDamageToleranceFactor;
                durabilityMigrated.Value = true;
            }
        }

        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(AircraftSelectionMenu), nameof(AircraftSelectionMenu.DisplayInfo), new[] { typeof(WeaponMount) }),
                postfix: new HarmonyMethod(typeof(FortressPresentation), nameof(ShowSelectionArt)));
            harmony.Patch(AccessTools.Method(typeof(AircraftSelectionButton), nameof(AircraftSelectionButton.Initialize)),
                postfix: new HarmonyMethod(typeof(FortressPresentation), nameof(ShowInventoryArt)));
            harmony.Patch(AccessTools.Method(typeof(WeaponStatus), nameof(WeaponStatus.UpdateDisplay), new[] { typeof(WeaponStation) }),
                postfix: new HarmonyMethod(typeof(FortressPresentation), nameof(ScaleFlightBombIcon)));
        }

        internal static void Configure(AircraftDefinition definition, Aircraft aircraft)
        {
            var partArmor = AccessTools.Field(typeof(UnitPart), "armorProperties");
            var engineArmor = AccessTools.Field(typeof(Turbofan), "armorProperties");
            var pilotArmor = AccessTools.Field(typeof(Pilot), "armorProperties");
            if (partArmor?.FieldType != typeof(ArmorProperties) || engineArmor?.FieldType != typeof(ArmorProperties) ||
                pilotArmor?.FieldType != typeof(ArmorProperties))
                throw new InvalidOperationException("Native Fortress armor fields are unavailable.");

            var parts = aircraft.GetComponentsInChildren<UnitPart>(true).Where(part => part.GetArmorProperties() != null).ToArray();
            var engines = aircraft.GetComponentsInChildren<Turbofan>(true);
            var pilot = aircraft.pilots?.SingleOrDefault();
            if (parts.Length == 0 || engines.Length != 2 || engines.Any(engine => engine.GetArmorProperties() == null) ||
                pilot == null || pilot.GetArmorProperties() == null)
                throw new InvalidOperationException("Fortress structure, engine or pilot armor is incomplete.");

            // The native HUD and repair paths keep 100 as full health. Resistance
            // comes from each Fortress part's private copy of the armor settings.
            foreach (var part in parts) partArmor.SetValue(part, ReinforcedArmor(part.GetArmorProperties(), DamageFloors(part)));
            foreach (var engine in engines) engineArmor.SetValue(engine, ReinforcedArmor(engine.GetArmorProperties(), InternalDamageFloors));
            pilotArmor.SetValue(pilot, ReinforcedArmor(pilot.GetArmorProperties(), InternalDamageFloors));
            FortressDurability.ConfigureImpact(parts);

            float donorPrice = definition.value;
            definition.value = AirframePriceMillions;
            definition.code = Code;
            definition.unitName = Name;
            definition.aircraftParameters.aircraftName = Name;
            SelectionArt = CreateIcon(LoadIconTexture("FortressSelection", "DFB_Fortress_Selection", 256),
                definition.mapIcon, "DFB_Fortress_Selection");
            var mapTexture = LoadIconTexture("FortressMap", "DFB_Fortress_Map", 128);
            definition.mapIcon = CreateIcon(mapTexture, definition.mapIcon, "DFB_Fortress_Map");
            definition.friendlyIcon = CreateIcon(mapTexture, definition.friendlyIcon, "DFB_Fortress_Friendly");
            definition.hostileIcon = CreateIcon(mapTexture, definition.hostileIcon, "DFB_Fortress_Hostile");

            definition.description = AirframeDescription;

            Plugin.Log.LogInfo($"Fortress selection {Name}, icon={SelectionArt.name}, " +
                $"price=${definition.value:F2}m (donor ${donorPrice:F2}m), armor={DamageToleranceFactor:F1}x " +
                $"pierce/blast/fire tolerance on {parts.Length} structural parts, {engines.Length} engines and one pilot.");
            Plugin.Log.LogInfo($"Fortress asset icons map={definition.mapIcon.name}, friendly={definition.friendlyIcon.name}, " +
                $"hostile={definition.hostileIcon.name}, native_orientation={definition.mapOrient}, native_scale={definition.mapIconSize}");
        }

        private static void ShowInventoryArt(AircraftSelectionButton __instance, Image ___image)
        {
            if (__instance.definition?.jsonKey == AircraftRegistry.Key && ___image != null && SelectionArt != null)
                ___image.sprite = SelectionArt;
        }

        private static void ShowSelectionArt(AircraftSelectionMenu __instance, WeaponMount mount,
            GameObject ___weaponImageArea, Image ___weaponImage)
        {
            ScaleBombIcon(___weaponImage, IsFilmBomb(mount?.info));
            if (mount != null || ___weaponImageArea == null || ___weaponImage == null) return;
            var selected = __instance.GetSelectedType();
            if (selected == null || selected.jsonKey != AircraftRegistry.Key || SelectionArt == null) return;
            ___weaponImage.sprite = SelectionArt;
            ___weaponImageArea.SetActive(true);
        }

        private static bool IsFilmBomb(WeaponInfo info) => info != null &&
            (info.weaponName == PayloadRegistry.NuclearBombDisplayName || info.weaponName == PayloadRegistry.ConventionalBombDisplayName);

        private static void ScaleFlightBombIcon(WeaponStation weaponStation, Image ___weaponImage) =>
            ScaleBombIcon(___weaponImage, IsFilmBomb(weaponStation?.WeaponInfo));

        private static void ScaleBombIcon(Image image, bool bomb)
        {
            if (image == null) return;
            var scale = image.GetComponent<FortressWeaponIconScale>();
            if (bomb && scale == null) scale = image.gameObject.AddComponent<FortressWeaponIconScale>();
            if (scale != null) scale.ShowBomb(bomb);
        }

        internal static (float Pierce, float Blast) DamageFloors(UnitPart part)
        {
            string name = part.name;
            // These exposed parts either carry the nose or feed damage into the native engines.
            return name == "nose" || name.StartsWith("intake_", StringComparison.Ordinal) ||
                name.StartsWith("engine_", StringComparison.Ordinal) || name.StartsWith("nacelle_", StringComparison.Ordinal)
                ? (12f, 10f) : (8f, 5f);
        }

        private static ArmorProperties ReinforcedArmor(ArmorProperties stock, (float Pierce, float Blast) floors) => new ArmorProperties
        {
            pierceArmor = stock.pierceArmor,
            blastArmor = stock.blastArmor,
            fireArmor = stock.fireArmor,
            overpressureLimit = stock.overpressureLimit * FortressDurability.OverpressureToleranceMultiplier,
            pierceTolerance = DamageToleranceFactor * Mathf.Max(floors.Pierce, stock.pierceTolerance),
            blastTolerance = DamageToleranceFactor * Mathf.Max(floors.Blast, stock.blastTolerance),
            fireTolerance = DamageToleranceFactor * Mathf.Max(.01f, stock.fireTolerance)
        };

        internal static Sprite BayBombIcon(Sprite stock)
        {
            if (bombIcon == null)
                bombIcon = CreateIcon(LoadIconTexture("FortressBomb", "DFB_Fortress_Bomb", 512, 256), stock, "DFB_Fortress_Bomb");
            return bombIcon;
        }

        private static Texture2D LoadIconTexture(string resource, string name, int width, int height = 0)
        {
            if (height == 0) height = width;
            using var stream = typeof(FortressPresentation).Assembly.GetManifestResourceStream("DFB.Fortress." + resource)
                ?? throw new InvalidDataException("Missing embedded icon " + resource);
            using var data = new MemoryStream();
            stream.CopyTo(data);
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, true);
            if (!texture.LoadImage(data.ToArray(), true) || texture.width != width || texture.height != height)
            {
                UnityEngine.Object.Destroy(texture);
                throw new InvalidDataException("Invalid embedded icon " + resource);
            }
            texture.name = name;
            texture.filterMode = FilterMode.Trilinear;
            texture.wrapMode = TextureWrapMode.Clamp;
            return texture;
        }

        private static Sprite CreateIcon(Texture2D texture, Sprite stock, string name)
        {
            var icon = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), new Vector2(.5f, .5f),
                stock != null ? stock.pixelsPerUnit : 100f, 0, SpriteMeshType.FullRect);
            icon.name = name;
            return icon;
        }
    }

    public sealed class FortressWeaponIconScale : MonoBehaviour
    {
        private Vector3 nativeScale;
        private void Awake() => nativeScale = transform.localScale;
        internal void ShowBomb(bool bomb) => transform.localScale = nativeScale * (bomb ? .72f : 1f);
    }
}
