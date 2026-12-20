using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using NuclearOption.UI;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private static T SelectionField<T>(object menu, string name) where T : class =>
            AccessTools.Field(menu.GetType(), name)?.GetValue(menu) as T;

        private IEnumerator VerifyNativeSelection(Player pilot, Action<bool> completed)
        {
            var gui = SceneSingleton<GameplayUI>.i;
            var map = SceneSingleton<DynamicMap>.i;
            var definition = AircraftRegistry.Definition;
            var mission = NetworkSceneSingleton<MissionManager>.i;
            if (!IsPilotReviewScene() || pilot == null || !pilot.IsLocalPlayer || !pilot.IsServer ||
                pilot.Aircraft != null || gui == null || map == null || plan.Airbase?.CurrentHQ == null ||
                definition == null || mission == null || gui.gameplayCanvas.GetComponentInChildren<AircraftSelectionMenu>(true) != null)
            {
                Record("aircraft_selection", "FAIL: isolated unoccupied native selection UI unavailable");
                completed(false);
                yield break;
            }

            var join = SceneSingleton<LeaderboardMenu>.i;
            if (join != null && LeaderboardMenu.IsOpen() &&
                AccessTools.Field(typeof(LeaderboardMenu), "currentMode").GetValue(join) is MenuMode mode && mode == MenuMode.Join)
                join.Close();
            bool mapWasMaximized = DynamicMap.mapMaximized;
            var previewAirbase = plan.Airbase;
            if (!previewAirbase.HasStorage())
                previewAirbase = FindObjectsOfType<Airbase>().Where(airbase => airbase.IsServer && airbase.BuiltIn &&
                    !airbase.disabled && !airbase.AttachedAirbase && airbase.CurrentHQ == plan.Airbase.CurrentHQ &&
                    airbase.HasStorage() && airbase.CanSpawnAircraft(definition))
                    .OrderBy(airbase => airbase.name, StringComparer.Ordinal).FirstOrDefault();
            float initialEscalation = mission.NetworkcurrentEscalation;
            float initialTacticalRank = mission.NetworktacticalMinRank, initialStrategicRank = mission.NetworkstrategicMinRank;
            int initialWarheads = previewAirbase != null ? previewAirbase.GetWarheads() : 0;
            int temporaryWarheads = 0;
            bool eligibilityStaged = false;
            AircraftSelectionMenu menu = null;
            AircraftInventoryMenu inventory = null;
            string failure = null;
            string proof = "";
            try
            {
                try
                {
                    if (previewAirbase == null || !previewAirbase.HasStorage())
                        throw new InvalidOperationException("The disposable mission has no suitable friendly native warhead storage.");
                    if (pilot.HQ != previewAirbase.CurrentHQ) pilot.SetFaction(previewAirbase.CurrentHQ);
                    eligibilityStaged = true;
                    mission.NetworkcurrentEscalation = Mathf.Max(initialEscalation,
                        Mathf.Max(mission.tacticalThreshold, mission.strategicThreshold));
                    mission.NetworktacticalMinRank = Mathf.Min(initialTacticalRank, pilot.PlayerRank);
                    mission.NetworkstrategicMinRank = Mathf.Min(initialStrategicRank, pilot.PlayerRank);
                    if (initialWarheads < PayloadRegistry.BayMountCount)
                    {
                        try { previewAirbase.AddWarheads(PayloadRegistry.BayMountCount - initialWarheads); }
                        finally { temporaryWarheads = Mathf.Max(0, previewAirbase.GetWarheads() - initialWarheads); }
                    }
                    var bay = definition.unitPrefab.GetComponent<Aircraft>().weaponManager.hardpointSets[0];
                    var store = bay.weaponOptions.FirstOrDefault(PayloadRegistry.IsOneTonNuclearMount);
                    bool eligible = store != null && WeaponChecker.MountAllowedNuclear(store, bay, previewAirbase, pilot, pilot.HQ);
                    Record("selection_nuclear_eligibility", $"{(eligible ? "PASS_NATIVE_STRATEGIC_ELIGIBILITY" : "FAIL")};" +
                        $"airbase={previewAirbase.name};stock_before={initialWarheads};stock_preview={previewAirbase.GetWarheads()};" +
                        $"escalation_before={initialEscalation:F2};escalation_preview={mission.currentEscalation:F2};" +
                        $"tactical_threshold={mission.tacticalThreshold:F2};strategic_threshold={mission.strategicThreshold:F2};" +
                        $"pilot_rank={pilot.PlayerRank};tactical_min_rank={mission.tacticalMinRank:F0};strategic_min_rank={mission.strategicMinRank:F0}");
                    if (!eligible) throw new InvalidOperationException("Native strategic eligibility declined the temporary review loadout.");
                    gui.SelectAirbase(previewAirbase);
                    gui.SelectAircraft();
                    menu = gui.gameplayCanvas.GetComponentInChildren<AircraftSelectionMenu>(true);
                    inventory = menu != null ? SelectionField<AircraftInventoryMenu>(menu, "aircraftInventoryMenu") : null;
                    if (inventory == null || !menu.CanFlyAircraft(definition))
                        throw new InvalidOperationException("Fortress is unavailable in the native airfield selection list.");
                    if (!inventory.gameObject.activeSelf) menu.AircraftManagementToggle();
                    inventory.SetSelectedType(definition);
                    var loadout = SelectionField<LoadoutSelector>(menu, "loadoutSelector");
                    var selectors = loadout != null ? SelectionField<List<WeaponSelector>>(loadout, "weaponSelectors") : null;
                    if (selectors?.Count != PayloadRegistry.LoadoutSetCount)
                        throw new InvalidOperationException("The native Fortress loadout dropdowns are incomplete.");
                    if (selectors[PayloadRegistry.JammingSetIndex].gameObject.activeSelf)
                        throw new InvalidOperationException("Fixed Fortress ECM appeared as a selectable loadout row.");
                    selectors[0].SetValue(store);
                    for (int i = 1; i <= PayloadRegistry.WingMountCount; i++) selectors[i].SetValue(null);
                    if (selectors[0].GetValue() != store)
                        throw new InvalidOperationException("The native bay dropdown did not select its eligible strategic store.");
                    // Explicit preview update avoids the dropdown SaveDefaults event.
                    loadout.UpdateWeapons(respawnWeapons: true);
                }
                catch (Exception exception) { failure = exception.Message; }

                if (failure == null)
                {
                    // Let the native preview camera settle to its size-dependent distance before capture.
                    float previewReady = Time.realtimeSinceStartup + 1.25f;
                    while (menu != null && Time.realtimeSinceStartup < previewReady) yield return null;
                    if (menu == null || inventory == null || menu.GetSelectedType() != definition || pilot.Aircraft != null)
                        failure = "native selection preview closed or changed";
                    else
                    {
                        string title = SelectionField<TMP_Text>(menu, "aircraftName")?.text;
                        string specs = SelectionField<TMP_Text>(menu, "info")?.text;
                        var price = SelectionField<TMP_Text>(inventory, "buyLabel");
                        var icon = SelectionField<Image>(menu, "weaponImage");
                        var iconPanel = SelectionField<GameObject>(menu, "weaponImageArea");
                        var camera = SceneSingleton<CameraStateManager>.i;
                        bool visible = menu.isActiveAndEnabled && gui.gameplayCanvas.enabled && camera != null &&
                                       camera.currentState == camera.selectionState;
                        var inventoryItems = inventory.GetComponentsInChildren<AircraftSelectionButton>(true);
                        var tile = Array.Find(inventoryItems, button => button.definition == definition);
                        var tileImage = tile != null ? SelectionField<Image>(tile, "image") : null;
                        bool tileMatches = tileImage != null && tileImage.isActiveAndEnabled &&
                                           tileImage.sprite == FortressPresentation.SelectionArt;
                        bool ownIcon = icon != null && iconPanel != null && icon.isActiveAndEnabled && iconPanel.activeInHierarchy &&
                                       icon.sprite == FortressPresentation.SelectionArt && icon.sprite?.texture?.name == "DFB_Fortress_Selection";
                        bool ownPrice = price != null && price.isActiveAndEnabled &&
                                        price.text == $"Purchase for\n${definition.value}m" &&
                                        Mathf.Abs(definition.value - FortressPresentation.AirframePriceMillions) < .0001f;
                        bool speedSpec = Mathf.Abs(definition.aircraftInfo.maxSpeed - FortressPerformance.SeaLevelEstimateKilometersPerHour) < .05f;
                        bool ownText = title == definition.unitName && specs == definition.description &&
                                       specs == FortressPresentation.AirframeDescription;
                        var preview = SelectionField<Aircraft>(menu, "previewAircraft");
                        var baySet = preview?.weaponManager?.hardpointSets.FirstOrDefault();
                        var nuclear = baySet?.weaponOptions.FirstOrDefault(PayloadRegistry.IsOneTonNuclearMount);
                        var conventional = baySet?.weaponOptions.FirstOrDefault(PayloadRegistry.IsOneTonConventionalMount);
                        int bayCount = baySet?.hardpoints.Count ?? 0;
                        int mountedNuclear = baySet?.hardpoints.Count(point => PayloadRegistry.IsOneTonNuclearMount(point.GetMount().WeaponMount)) ?? 0;
                        int loadedNuclear = preview?.weaponStations.Where(station => station.WeaponInfo == nuclear?.info)
                            .Sum(station => station.Ammo) ?? 0;
                        float mountedNuclearKg = baySet?.hardpoints.Where(point => PayloadRegistry.IsOneTonNuclearMount(point.GetMount().WeaponMount))
                            .Sum(point => point.GetMount().WeaponMount.mass) ?? 0f;
                        var defaultLoadout = definition.aircraftParameters.DefaultPlayerLoadout?.mounts;
                        bool nuclearFirst = defaultLoadout?.Count == PayloadRegistry.LoadoutSetCount &&
                                            PayloadRegistry.IsOneTonNuclearMount(defaultLoadout[0].WeaponMount) &&
                                            defaultLoadout.Skip(1).Take(PayloadRegistry.WingMountCount).All(mount => mount.MountType == MountType.Empty);
                        string grossWeight = SelectionField<TMP_Text>(menu, "grossWeight")?.text;
                        string payloadWeight = SelectionField<TMP_Text>(menu, "loadoutWeight")?.text;
                        bool ownMass = nuclearFirst && baySet?.name == PayloadRegistry.CentralBayName &&
                                       bayCount == PayloadRegistry.BayMountCount && nuclear != null && conventional != null &&
                                       mountedNuclear == bayCount && loadedNuclear == bayCount &&
                                       Mathf.Abs(mountedNuclearKg - bayCount * PayloadRegistry.NuclearBombMassKg) < .01f &&
                                       grossWeight?.EndsWith(" / " + UnitConverter.WeightReading(definition.aircraftInfo.maxWeight), StringComparison.Ordinal) == true;
                        string perRound = null, conventionalRound = null;
                        if (ownMass)
                        {
                            try
                            {
                                menu.DisplayInfo(nuclear);
                                perRound = SelectionField<TMP_Text>(menu, "info")?.text;
                                menu.DisplayInfo(conventional);
                                conventionalRound = SelectionField<TMP_Text>(menu, "info")?.text;
                                ownMass = perRound?.Contains("Individual mounted mass 1 t (1,000 kg)") == true &&
                                          conventionalRound?.Contains("Individual mounted mass 1 t (1,000 kg)") == true;
                            }
                            catch (Exception exception)
                            {
                                ownMass = false;
                                perRound = "native inspection failed: " + exception.Message;
                            }
                            finally { menu.DisplayInfo(null); }
                        }
                        Record("selection_payload_mass", $"{(ownMass ? "PASS_ONE_TON_MOUNTS_AND_TAKEOFF_LIMIT" : "FAIL")};" +
                            $"bay_groups=1;matching_bays={(nuclear == null ? 0 : bayCount)};label={PayloadRegistry.NuclearBombDisplayName};" +
                            $"full_bay_kg={(nuclear?.mass ?? 0f) * bayCount:F0};native_inspection={perRound};" +
                            $"conventional_bays_kg={(conventional?.mass ?? 0f) * bayCount:F0};conventional_inspection={conventionalRound};" +
                            $"nuclear_first_default={nuclearFirst};native_preview_nuclear_stores={mountedNuclear};" +
                            $"native_preview_nuclear_rounds={loadedNuclear};native_preview_nuclear_kg={mountedNuclearKg:F0};" +
                            $"max_takeoff_kg={definition.aircraftInfo.maxWeight:F0};gross_weight_readout={grossWeight};" +
                            $"total_payload_readout={payloadWeight};native_preview_payload_kg={preview?.weaponManager?.GetCurrentMass():F0}");
                        float BundlePrice(WeaponMount mount) => mount == null ? float.PositiveInfinity :
                            bayCount * (mount.emptyCost + mount.info.costPerRound * mount.ammo);
                        float nuclearPrice = BundlePrice(nuclear), conventionalPrice = BundlePrice(conventional);
                        var jammerSet = preview?.weaponManager?.hardpointSets.ElementAtOrDefault(PayloadRegistry.JammingSetIndex);
                        int fixedJammers = jammerSet?.hardpoints.Count(point =>
                            point.GetMount().WeaponMount == FortressDirectionalJammers.FixedMount) ?? 0;
                        if (fixedJammers != FortressDirectionalJammers.PodCount)
                            throw new InvalidOperationException("The native loadout preview did not mount all eight fixed ECM emitters.");
                        float jammerPrice = jammerSet?.mount.WeaponMount == null ? 0f :
                            jammerSet.hardpoints.Count * jammerSet.mount.WeaponMount.emptyCost;
                        float nativePayloadPrice = preview?.weaponManager?.GetCurrentValue(includeCargo: true) ?? float.PositiveInfinity;
                        string nativeCostLabel = SelectionField<TMP_Text>(menu, "loadoutValue")?.text;
                        bool ownPayloadPrices = ownMass && nuclearPrice < definition.value && conventionalPrice < definition.value &&
                            Mathf.Abs(nuclearPrice - conventionalPrice) < .000001f &&
                            Mathf.Abs(nativePayloadPrice - nuclearPrice - jammerPrice) < .000001f &&
                            nativeCostLabel == UnitConverter.ValueReading(nativePayloadPrice);
                        Record("selection_payload_price", $"{(ownPayloadPrices ? "PASS_EIGHT_STORES_BELOW_AIRFRAME" : "FAIL")};" +
                            $"airframe_m={definition.value:F6};nuclear_full_bay_m={nuclearPrice:F6};" +
                            $"conventional_full_bay_m={conventionalPrice:F6};fixed_jammers_m={jammerPrice:F6};native_selection_payload_m={nativePayloadPrice:F6};" +
                            $"native_payload_label={nativeCostLabel};bays={bayCount};native_preview_nuclear_stores={mountedNuclear}");
                        proof = $"title={title};description_matches={ownText};native_speed_spec_matches={speedSpec};" +
                                $"icon={(ownIcon ? icon.sprite.name : "unverified")};inventory_icon={tileMatches};" +
                            $"price_millions={definition.value:F2};native_purchase_label={price?.text?.Replace('\n', ' ')};visible={visible}";
                        if (!visible || !ownText || !speedSpec || !ownIcon || !tileMatches || !ownPrice || !ownMass || !ownPayloadPrices)
                            failure = "native selection description, price, artwork or aircraft data did not match";
                        else if (!Application.isBatchMode && Application.isFocused)
                        {
                            yield return new WaitForEndOfFrame();
                            if (menu != null && menu.GetSelectedType() == definition && Application.isFocused)
                                CaptureSelectionFrame();
                        }
                    }
                }
            }
            finally
            {
                try
                {
                    if (menu == null) menu = gui.gameplayCanvas.GetComponentInChildren<AircraftSelectionMenu>(true);
                    if (menu != null) menu.ReturnToMap();
                    if (mapWasMaximized) map.Maximize();
                    else map.Minimize();
                    gui.SetActiveCanvas(GameplayUI.ActiveCanvas.Gameplay);
                }
                catch (Exception exception)
                {
                    failure = "native return to map failed: " + exception.Message;
                    if (menu != null) Destroy(menu.gameObject);
                    gui.CloseJoinMenu();
                }
                finally
                {
                    if (eligibilityStaged && IsPilotReviewScene() && NetworkSceneSingleton<MissionManager>.i == mission)
                    {
                        mission.NetworkcurrentEscalation = initialEscalation;
                        mission.NetworktacticalMinRank = initialTacticalRank;
                        mission.NetworkstrategicMinRank = initialStrategicRank;
                        if (previewAirbase != null && temporaryWarheads > 0) previewAirbase.RemoveWarheads(temporaryWarheads);
                        bool restoredEligibility = previewAirbase != null && previewAirbase.GetWarheads() == initialWarheads &&
                            mission.NetworkcurrentEscalation == initialEscalation && mission.NetworktacticalMinRank == initialTacticalRank &&
                            mission.NetworkstrategicMinRank == initialStrategicRank;
                        Record("selection_nuclear_eligibility_restore",
                            $"{(restoredEligibility ? "PASS_NATIVE_REVIEW_SETTINGS_RESTORED" : "FAIL")};" +
                            $"stock_before={initialWarheads};stock_restored={previewAirbase?.GetWarheads()};" +
                            $"escalation_before={initialEscalation:F2};escalation_restored={mission.currentEscalation:F2};" +
                            $"tactical_min_rank_before={initialTacticalRank:F0};tactical_min_rank_restored={mission.tacticalMinRank:F0};" +
                            $"strategic_min_rank_before={initialStrategicRank:F0};strategic_min_rank_restored={mission.strategicMinRank:F0}");
                        if (!restoredEligibility) failure = "isolated selection eligibility was not restored";
                    }
                }
            }

            yield return null;
            bool restored = menu == null && gui.gameplayCanvas.enabled && !gui.menuCanvas.enabled && pilot.Aircraft == null;
            if (!restored) failure = "selection view did not close before the pilot handoff";
            Record("aircraft_selection", $"{(failure == null ? "PASS_NATIVE_NAME_ART_PRICE" : "FAIL: " + failure)};{proof};native_close={restored}");
            completed(failure == null);
        }

        private void CaptureSelectionFrame()
        {
            var args = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(args, ScreenshotArgument);
            if (index < 0 || index + 1 >= args.Length) return;
            Texture2D rendered = null;
            try
            {
                var path = Path.GetFullPath(args[index + 1]);
                if (!string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase) ||
                    !Directory.Exists(Path.GetDirectoryName(path)))
                    throw new IOException("selection capture requires a report directory and PNG path");
                path = Path.Combine(Path.GetDirectoryName(path), Path.GetFileNameWithoutExtension(path) + "_selection.png");
                rendered = ScreenCapture.CaptureScreenshotAsTexture();
                var png = rendered != null ? rendered.EncodeToPNG() : null;
                if (png == null || png.Length < 1024) throw new IOException("native selection frame unavailable");
                File.WriteAllBytes(path, png);
                Record("selection_screenshot", $"{path};resolution={rendered.width}x{rendered.height}");
            }
            catch (Exception exception) { Record("selection_screenshot", "not saved: " + exception.Message); }
            finally { if (rendered != null) Destroy(rendered); }
        }
    }
}
