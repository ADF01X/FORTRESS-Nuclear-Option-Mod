using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using NuclearOption.UIStyleSystem;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace DFB.Fortress
{
    public sealed class FortressCockpitDisplays : MonoBehaviour
    {
        private const float ModelScale = 100f / 2140f;
        private const float RefreshSeconds = .12f;
        private const int RadarMarks = 24;
        private const float RadarContactDiameter = 6f;
        private const float StoresCenter = 58f, StoresWidth = 326f;
        private const float StoresPlanCenter = 84f;
        private const float RadarCenter = -62f, RadarWidth = 300f;
        private const float RadarRadius = 94f;
        private static readonly Vector2 RadarPlotCenter = new Vector2(RadarCenter,-6f);
        private static readonly string[] AnchorNames = { "Cockpit_MFD_Loadout", "Cockpit_MFD_Airframe", "Cockpit_MFD_Radar" };
        private static readonly string[] Titles = { "STORES", "AIRFRAME", "RADAR" };
        private static readonly string[] BankCaptions = { "AA", "GND", "N PD", "A PD" };
        private static readonly Color Ink = new Color(.63f, .91f, .98f, 1f);
        private static readonly Color Dim = new Color(.28f, .48f, .55f, 1f);
        private static readonly Color Grid = new Color(.12f, .25f, .30f, 1f);
        private static readonly Color Ready = new Color(.48f, .95f, .70f, 1f);
        private static readonly Color Warning = new Color(1f, .69f, .32f, 1f);
        private static readonly Color Damage = new Color(1f, .32f, .33f, 1f);

        private static ConfigEntry<KeyboardShortcut> radarRangeShortcut;

        internal static string HighlightedShortcut(string shortcut) => $"<color=#FFD166><b>({shortcut})</b></color>";

        [SerializeField] private Aircraft owner;
        [SerializeField] private Transform[] anchors;
        private RectTransform[] panels;
        private Canvas[] canvases;
        private Image[] backgrounds;
        private TMP_Text[] headings;
        private TMP_Text[] wingSlots, bankSlots;
        private (TMP_Text name, TMP_Text count)[] storeManifest;
        private readonly Dictionary<WeaponInfo, int> bayStoreTypes = new Dictionary<WeaponInfo, int>();
        private readonly Dictionary<WeaponInfo, int> pylonStoreTypes = new Dictionary<WeaponInfo, int>();
        private Image[] radarMarks;
        private Sprite radarContactDot;
        private readonly HashSet<Unit> plottedRadarUnits = new HashSet<Unit>();
        private Image[] bayTiles, wingTiles;
        private TMP_Text bayTotal, jammerStatus, statusFooter, radarRangeLabel, radarFooter;
        private readonly int[] bankAmmo = new int[BankCaptions.Length];
        private readonly int[] bankGuns = new int[BankCaptions.Length];
        private readonly HashSet<Weapon> currentWeapons = new HashSet<Weapon>();
        private Dictionary<int, Hardpoint> nativeHardpoints;
        private Image outline, storesOutline;
        private readonly List<(Image image, UnitPart part)> masks = new List<(Image, UnitPart)>();
        private TargetDetector optical;
        private FortressRadarTerrain radarTerrain;
        private readonly Vector2[] radarContacts = new Vector2[RadarMarks];
        private float nextRefresh;
        private int refreshes, tracked, nativeStationCount, statusParts;
        private int bayAmmo, loadedBayPositions, fittedJammers;
        private bool radarDataReady;
        private readonly Vector3[] corners = new Vector3[4];

        internal static void BindSettings(ConfigFile config)
        {
            radarRangeShortcut = config.Bind("Cockpit", "RadarRangeKey", new KeyboardShortcut(KeyCode.F9),
                "Increase the cockpit radar radius in 10 km steps from 10 to 100 km.");
        }

        internal static void Configure(Aircraft aircraft, Transform[] nodes)
        {
            var displays = aircraft.gameObject.AddComponent<FortressCockpitDisplays>();
            displays.owner = aircraft;
            displays.anchors = AnchorNames.Select(name => nodes.FirstOrDefault(node => node.name == name)).ToArray();
        }

        private void LateUpdate()
        {
            var camera = SceneSingleton<CameraStateManager>.i;
            bool show = owner != null && !owner.disabled && FortressCockpit.IsCabinView(camera, owner) &&
                GameManager.GetLocalAircraft(out var local) && local == owner;
            if (!show)
            {
                SetVisible(false);
                return;
            }
            if (panels == null) Build(camera.mainCamera);
            SetVisible(true);
            radarTerrain.Update(owner.transform.GlobalPosition(), owner.transform.forward);
            bool zoomChanged = radarRangeShortcut?.Value.IsDown() == true;
            if (zoomChanged) radarTerrain.AdvanceViewRange();
            if (Time.unscaledTime < nextRefresh)
            {
                if (zoomChanged) RefreshRadar();
                else
                    for (int i = 0; i < tracked; i++) UpdateRadarMark(i);
                return;
            }
            nextRefresh = Time.unscaledTime + RefreshSeconds;
            RefreshStores();
            RefreshAirframe();
            RefreshRadar();
            refreshes++;
        }

        private void SetVisible(bool visible)
        {
            if (canvases == null) return;
            foreach (var canvas in canvases)
                if (canvas != null && canvas.enabled != visible) canvas.enabled = visible;
        }

        private void OnDisable() => SetVisible(false);

        private void Build(Camera camera)
        {
            panels = new RectTransform[3];
            canvases = new Canvas[3];
            backgrounds = new Image[3];
            headings = new TMP_Text[3];
            for (int i = 0; i < panels.Length; i++)
            {
                var go = new GameObject("Fortress " + Titles[i] + " display", typeof(RectTransform), typeof(Canvas));
                var panel = go.GetComponent<RectTransform>();
                panel.SetParent(owner.transform, false);
                panel.localPosition = anchors[i] != null ? owner.transform.InverseTransformPoint(anchors[i].position) :
                    new Vector3((i-1)*12f, 32.4f, -339f) * ModelScale;
                panel.localRotation = Quaternion.Euler(12f, 0f, 0f);
                panel.localPosition -= panel.localRotation * Vector3.forward * .012f;
                panel.localScale = Vector3.one * (11.4f * ModelScale / 480f);
                panel.sizeDelta = new Vector2(480f, 269.5f);
                panels[i] = panel;
                var canvas = go.GetComponent<Canvas>();
                canvas.renderMode = RenderMode.WorldSpace;
                canvas.worldCamera = camera;
                canvases[i] = canvas;

                backgrounds[i] = Block(panel, "Glass", Vector2.zero, panel.sizeDelta, new Color(.023f,.044f,.055f,1f));
                // Keep live content clear of the native minimap and status diagram in the outer lower corners.
                float contentCenter = i == 0 ? StoresCenter + 46f : i == 2 ? RadarCenter : 0f;
                float contentWidth = i == 0 ? StoresWidth - 92f : i == 2 ? RadarWidth : 424f;
                headings[i] = Text(panel, "Heading", Titles[i], new Vector2(contentCenter,111f), new Vector2(contentWidth,38f),
                    29f, Ink, TextAlignmentOptions.Left);
                Block(panel, "Header rule", new Vector2(contentCenter,89f), new Vector2(contentWidth,2f), Grid);
            }
            BuildStores(panels[0]);
            BuildAirframe(panels[1]);
            BuildRadar(panels[2]);
            Plugin.Log.LogInfo($"Fortress world-space cockpit displays initialized (authored anchors {anchors.Count(anchor => anchor != null)}/3).");
        }

        private static RectTransform Element(Transform parent, string name, Vector2 position, Vector2 size)
        {
            var rect = (RectTransform)new GameObject(name, typeof(RectTransform)).transform;
            rect.SetParent(parent, false);
            rect.anchorMin = rect.anchorMax = new Vector2(.5f, .5f);
            rect.anchoredPosition = position;
            rect.sizeDelta = size;
            return rect;
        }

        internal static Image Block(Transform parent, string name, Vector2 position, Vector2 size, Color color)
        {
            var image = Element(parent, name, position, size).gameObject.AddComponent<Image>();
            image.raycastTarget = false;
            image.color = color;
            return image;
        }

        internal static TMP_Text Text(Transform parent, string name, string value, Vector2 position, Vector2 size, float fontSize,
                                     Color color, TextAlignmentOptions alignment = TextAlignmentOptions.Center)
        {
            var label = Element(parent, name, position, size).gameObject.AddComponent<TextMeshProUGUI>();
            label.raycastTarget = false;
            if (label.font == null) label.font = SceneSingleton<FlightHud>.i?.GetComponentInChildren<TMP_Text>(true)?.font;
            label.fontSize = fontSize;
            label.enableWordWrapping = false;
            label.overflowMode = TextOverflowModes.Truncate;
            label.alignment = alignment;
            label.color = color;
            label.text = value;
            return label;
        }

        private void BuildStores(Transform panel)
        {
            nativeHardpoints = owner.weaponManager.hardpointSets.SelectMany(set => set.hardpoints)
                .Where(hardpoint => (uint)hardpoint.HardpointIndex < PayloadRegistry.PhysicalStoreCount)
                .GroupBy(hardpoint => hardpoint.HardpointIndex).ToDictionary(group => group.Key, group => group.First());
            nativeStationCount = nativeHardpoints.Count;
            var status = owner.definition.aircraftParameters.StatusDisplay?.GetComponent<StatusDisplay>();
            storesOutline = Block(panel, "Fortress store positions plan view", new Vector2(StoresPlanCenter,3f),
                new Vector2(284f,306f), new Color(.32f,.56f,.62f,1f));
            storesOutline.sprite = StatusOutline(status)?.sprite;
            storesOutline.enabled = storesOutline.sprite != null;
            bayTiles = new Image[PayloadRegistry.BayMountCount];
            wingSlots = new TMP_Text[PayloadRegistry.WingMountCount];
            wingTiles = new Image[wingSlots.Length];
            bankSlots = new TMP_Text[BankCaptions.Length];
            BuildStoreManifest(panel);
            jammerStatus = Text(panel, "Mounted Fortress ECM emitters", "JAM ×0", new Vector2(StoresCenter+121f,111f),
                new Vector2(84f,32f), 20f, Dim, TextAlignmentOptions.Right);

            Text(panel, "Bay group", "CENTRAL BAY", new Vector2(StoresPlanCenter+80f,63f), new Vector2(144f,28f),
                19f, Ink, TextAlignmentOptions.Left);
            bayTotal = Text(panel, "Central bay load remaining", "", new Vector2(StoresPlanCenter+86f,38f),
                new Vector2(122f,28f), 22f, Ready, TextAlignmentOptions.Left);
            Block(panel, "Bay location line", new Vector2(StoresPlanCenter+17f,23f), new Vector2(18f,2f), Dim);
            for (int index = 0; index < bayTiles.Length; index++)
            {
                var point = new Vector2(StoresPlanCenter,56f-index*79.2f/(PayloadRegistry.BayMountCount-1));
                bayTiles[index] = Block(panel, "Physical bay light", point, new Vector2(14f,7f), Grid);
            }
            Text(panel, "Left wing", "L", new Vector2(StoresPlanCenter-109f,12f), new Vector2(24f,25f), 20f, Ink);
            Text(panel, "Right wing", "R", new Vector2(StoresPlanCenter+109f,12f), new Vector2(24f,25f), 20f, Ink);
            for (int index = 0; index < wingSlots.Length; index++)
            {
                bool right = index < wingSlots.Length / 2;
                int fromRoot = index % 4;
                string label = $"{(right ? 'R' : 'L')}{fromRoot + 1}";
                float x = StoresPlanCenter + (right ? 1f : -1f) * (68f + fromRoot*14f);
                wingTiles[index] = Block(panel, label + " pylon light", new Vector2(x,-8f + fromRoot*1.3f),
                    new Vector2(8f,15f), Grid);
                wingSlots[index] = Text(panel, label + " pylon count", "", new Vector2(x,-26f), new Vector2(16f,21f), 15f, Dim);
            }
            Block(panel, "Cannon bank divider", new Vector2(StoresCenter+36f,-80f), new Vector2(StoresWidth-72f,2f), Grid);
            for (int index = 0; index < BankCaptions.Length; index++)
            {
                string label = BankCaptions[index];
                float x = StoresCenter + 40f + (index - 1.5f) * 70f;
                Text(panel, label + " cannon bank", label, new Vector2(x,-94f), new Vector2(68f,20f), 15f, Ink);
                bankSlots[index] = Text(panel, label + " round count", "-", new Vector2(x,-113f), new Vector2(68f,24f), 18f, Dim);
            }
        }

        private void BuildStoreManifest(Transform panel)
        {
            const float positionCenter = -211f, nameCenter = -139f, countCenter = -77f;
            Text(panel, "Stores list station heading", "POS", new Vector2(positionCenter,93f), new Vector2(36f,21f),
                16f, Ink, TextAlignmentOptions.Left);
            Text(panel, "Stores list item heading", "PAYLOAD", new Vector2(nameCenter,93f), new Vector2(100f,21f),
                16f, Ink, TextAlignmentOptions.Left);
            Text(panel, "Stores list count heading", "QTY", new Vector2(countCenter,93f), new Vector2(24f,21f),
                16f, Ink, TextAlignmentOptions.Right);
            Block(panel, "Stores list header rule", new Vector2(-147f,80f), new Vector2(166f,1.5f), Grid);
            Block(panel, "Stores list divider", new Vector2(-58f,3f), new Vector2(1.5f,190f), Grid);
            storeManifest = new (TMP_Text name, TMP_Text count)[1 + wingSlots.Length];
            int wingSideCount = wingSlots.Length / 2;
            for (int row = 0; row < storeManifest.Length; row++)
            {
                float y = 68f - row * 17.2f;
                string position = row == 0 ? "BAY" :
                    $"{(row <= wingSideCount ? 'L' : 'R')}{(row - 1) % wingSideCount + 1}";
                Text(panel, position + " list position", position, new Vector2(positionCenter,y), new Vector2(36f,18f),
                    16f, Ink, TextAlignmentOptions.Left);
                var name = Text(panel, position + " loaded payload", "", new Vector2(nameCenter,y), new Vector2(100f,18f),
                    17f, Ink, TextAlignmentOptions.Left);
                name.enableAutoSizing = true;
                name.fontSizeMin = 11.5f;
                name.fontSizeMax = 17f;
                name.overflowMode = TextOverflowModes.Ellipsis;
                name.richText = false;
                var count = Text(panel, position + " payload remaining", "", new Vector2(countCenter,y), new Vector2(24f,18f),
                    16f, Ready, TextAlignmentOptions.Right);
                storeManifest[row] = (name, count);
            }
        }

        private void BuildAirframe(Transform panel)
        {
            outline = Block(panel, "Native Fortress silhouette", Vector2.zero, new Vector2(308f,308f), Ready);
            var status = owner.definition.aircraftParameters.StatusDisplay?.GetComponent<StatusDisplay>();
            var regions = status == null ? null : AccessTools.Field(typeof(StatusDisplay), "statusDisplays")?.GetValue(status) as List<PartStatusDisplay>;
            outline.sprite = StatusOutline(status)?.sprite;
            outline.enabled = outline.sprite != null;
            if (regions != null && outline.enabled)
            {
                foreach (var region in regions)
                {
                    var source = region?.partImage;
                    if (source == null || source.sprite == null || owner.partLookup == null) continue;
                    var part = owner.partLookup.FirstOrDefault(candidate => candidate != null && candidate.name == source.name);
                    if (part == null) continue;
                    var mask = Block(outline.transform, source.name, Vector2.zero, Vector2.zero, Color.clear);
                    mask.sprite = source.sprite;
                    mask.rectTransform.anchorMin = source.rectTransform.anchorMin;
                    mask.rectTransform.anchorMax = source.rectTransform.anchorMax;
                    mask.rectTransform.offsetMin = mask.rectTransform.offsetMax = Vector2.zero;
                    masks.Add((mask, part));
                }
            }
            Block(panel, "Footer rule", new Vector2(0f,-83f), new Vector2(424f,2f), Grid);
            statusFooter = Text(panel, "Airframe health and fuel", "", new Vector2(0f,-103f), new Vector2(424f,33f), 20f, Ink, TextAlignmentOptions.Left);
        }

        private void BuildRadar(Transform panel)
        {
            const float radius = RadarRadius;
            var viewport = Element(panel, "Terrain viewport", RadarPlotCenter, Vector2.one * (radius * 2f));
            var nativeRaster = Element(viewport, "Native geographic terrain", Vector2.zero, Vector2.zero).gameObject.AddComponent<RawImage>();
            nativeRaster.raycastTarget = false;
            var outlineFallback = Block(viewport, "Native terrain linework fallback", Vector2.zero, Vector2.zero, Color.white);
            radarTerrain = new FortressRadarTerrain(nativeRaster, outlineFallback, viewport.gameObject.AddComponent<RectMask2D>(), radius);
            Block(panel, "Radar north-south", RadarPlotCenter, new Vector2(1.5f, radius*2f), Grid);
            Block(panel, "Radar east-west", RadarPlotCenter, new Vector2(radius*2f,1.5f), Grid);
            DrawRangeRing(radius, Dim);
            DrawRangeRing(radius*.5f, Grid);
            radarMarks = new Image[RadarMarks];
            radarContactDot = CreateRadarContactDot();
            for (int i = 0; i < radarMarks.Length; i++)
            {
                radarMarks[i] = Block(panel, "Radar contact dot " + i, RadarPlotCenter,
                    Vector2.one * RadarContactDiameter, Ready);
                radarMarks[i].sprite = radarContactDot;
                radarMarks[i].enabled = false;
            }
            var ownIcon = Block(panel, "Native own-aircraft icon", RadarPlotCenter, Vector2.one * 20f, Color.white);
            ownIcon.sprite = owner.definition.mapIcon;
            ownIcon.preserveAspect = true;
            radarRangeLabel = Text(panel, "Terrain view radius", "", new Vector2(RadarCenter+42f,111f),
                new Vector2(RadarWidth-84f,30f), 19f, Ink, TextAlignmentOptions.Right);
            radarFooter = Text(panel, "Sensor capability and visible tracks", "", new Vector2(RadarCenter,-113f),
                new Vector2(RadarWidth,23f), 16f, Ink);
            optical = owner.GetComponentInChildren<FortressOpticalDetector>(true);

            void DrawRangeRing(float ringRadius, Color color)
            {
                const int sides = 32;
                float chord = ringRadius * 2f * Mathf.Tan(Mathf.PI / sides);
                for (int i = 0; i < sides; i++)
                {
                    float angle = Mathf.PI*2f*i/sides;
                    var direction = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
                    var line = Block(panel, "Range ring", RadarPlotCenter + direction*ringRadius,
                        new Vector2(chord+.2f,1.6f), color);
                    line.rectTransform.localRotation = Quaternion.Euler(0f,0f,angle*Mathf.Rad2Deg+90f);
                }
            }
        }

        private static Image StatusOutline(StatusDisplay status) => status == null ? null :
            AccessTools.Field(typeof(StatusDisplay), "aircraftBackground")?.GetValue(status) as Image;

        private void RefreshStores()
        {
            bayAmmo = loadedBayPositions = 0;
            bayStoreTypes.Clear();
            bool bayFitted = false;
            var hardpoints = owner.weaponManager?.HardpointsIndexes;
            currentWeapons.Clear();
            foreach (var station in owner.weaponStations)
                foreach (var weapon in station.Weapons)
                    if (weapon != null) currentWeapons.Add(weapon);
            for (int index = 0; index < bayTiles.Length; index++)
            {
                int ammo = ReadStore(PayloadRegistry.BayStation(index), bayStoreTypes, out bool fitted);
                bayFitted |= fitted;
                bayTiles[index].color = StoreLight(ammo, fitted);
                bayAmmo += ammo;
                if (ammo > 0) loadedBayPositions++;
            }
            bayTotal.text = $"{bayAmmo:00} LEFT";
            bayTotal.color = bayAmmo > 0 ? Ready : Warning;
            WriteManifestRow(0, bayStoreTypes, bayAmmo, bayFitted);
            int wingSideCount = wingSlots.Length / 2;
            for (int index = 0; index < wingSlots.Length; index++)
            {
                pylonStoreTypes.Clear();
                int ammo = ReadStore(PayloadRegistry.FirstWingStation + index, pylonStoreTypes, out bool fitted);
                wingTiles[index].color = StoreLight(ammo, fitted);
                WriteCount(wingSlots[index], ammo, fitted);
                int row = index < wingSideCount ? index + wingSideCount + 1 : index - wingSideCount + 1;
                WriteManifestRow(row, pylonStoreTypes, ammo, fitted);
            }
            Array.Clear(bankAmmo, 0, bankAmmo.Length);
            Array.Clear(bankGuns, 0, bankGuns.Length);
            if (hardpoints != null && hardpoints.TryGetValue(PayloadRegistry.PhysicalStoreCount, out var guns))
                foreach (var weapon in guns)
                {
                    if (weapon == null || !currentWeapons.Remove(weapon)) continue;
                    int bank = weapon?.info?.name switch
                    {
                        NativeBattery.UpperInfoKey => 0,
                        NativeBattery.LowerInfoKey => 1,
                        NativeBattery.NoseInfoKey => 2,
                        NativeBattery.RearInfoKey => 3,
                        _ => -1,
                    };
                    if (bank < 0) continue;
                    bankGuns[bank]++;
                    bankAmmo[bank] += Mathf.Max(0, weapon.GetAmmoTotal());
                }
            for (int index = 0; index < bankSlots.Length; index++)
                WriteCount(bankSlots[index], bankAmmo[index], bankGuns[index] > 0);
            fittedJammers = currentWeapons.Count(weapon => weapon is JammingPod);
            jammerStatus.text = $"JAM ×{fittedJammers}";
            jammerStatus.color = fittedJammers > 0 ? Ready : Dim;

            int ReadStore(int station, Dictionary<WeaponInfo, int> types, out bool fitted)
            {
                var mount = nativeHardpoints.TryGetValue(station, out var hardpoint) ? hardpoint.GetMount().WeaponMount : null;
                fitted = mount != null;
                int ammo = 0;
                bool foundLiveType = false;
                if (hardpoints != null && hardpoints.TryGetValue(station, out var weapons))
                    foreach (var weapon in weapons)
                    {
                        if (weapon == null || !currentWeapons.Remove(weapon)) continue;
                        fitted = true;
                        int rounds = Mathf.Max(0, weapon.GetAmmoTotal());
                        ammo += rounds;
                        if (weapon.info == null) continue;
                        types.TryGetValue(weapon.info, out int previous);
                        types[weapon.info] = previous + rounds;
                        foundLiveType = true;
                    }
                if (!foundLiveType && mount?.info != null && !types.ContainsKey(mount.info))
                    types.Add(mount.info, 0);
                return ammo;
            }
        }

        private void WriteManifestRow(int row, Dictionary<WeaponInfo, int> types, int ammo, bool fitted)
        {
            var (name, count) = storeManifest[row];
            name.text = types.Count switch
            {
                0 => fitted ? "FITTED" : "—",
                1 => PayloadName(types.Keys.First()),
                _ => string.Join(" / ", types.Select(item => $"{PayloadName(item.Key)} ×{item.Value}"))
            };
            name.color = fitted ? Ink : Dim;
            WriteCount(count, ammo, fitted);
        }

        private static string PayloadName(WeaponInfo info)
        {
            if (!string.IsNullOrWhiteSpace(info.shortName)) return info.shortName;
            return string.IsNullOrWhiteSpace(info.weaponName) ? info.name : info.weaponName;
        }

        internal bool TryGetStoreManifestEvidence(out string evidence)
        {
            evidence = "store_manifest_initialized=False";
            if (storeManifest == null || storeManifest.Length != 1 + PayloadRegistry.WingMountCount) return false;
            string expectedBayCount = bayAmmo.ToString();
            bool mapped = storeManifest.All(row => !string.IsNullOrWhiteSpace(row.name.text) && !string.IsNullOrWhiteSpace(row.count.text));
            bool matchesBay = bayAmmo == 0 || storeManifest[0].count.text == expectedBayCount;
            evidence = $"{(mapped && matchesBay ? "PASS" : "FAIL")};rows={storeManifest.Length};" +
                $"bay_ammo={bayAmmo};" + string.Join(" | ", storeManifest.Select(row => $"{row.name.text}:{row.count.text}"));
            return mapped && matchesBay;
        }

        private static void WriteCount(TMP_Text label, int count, bool fitted)
        {
            label.text = count >= 1000 ? $"{count / 1000f:0.#}K" : fitted ? count.ToString() : "-";
            label.color = count > 0 ? Ready : fitted ? Warning : Dim;
        }

        private static Color StoreLight(int count, bool fitted) => count > 0 ? Ready : fitted ? Warning : Grid;

        private void RefreshAirframe()
        {
            float integrity = 0f;
            statusParts = 0;
            if (owner.partLookup != null)
                foreach (var part in owner.partLookup)
                {
                    if (part == null) continue;
                    integrity += part.IsDetached() ? 0f : Mathf.Clamp(part.hitPoints, 0f, 100f);
                    statusParts++;
                }
            foreach (var region in masks)
            {
                float hp = region.part == null || region.part.IsDetached() ? 0f : Mathf.Clamp01(region.part.hitPoints / 100f);
                var color = Color.Lerp(Damage, Warning, hp);
                color.a = 1f - hp;
                region.image.color = color;
            }
            statusFooter.text = $"STRUCT {(statusParts == 0 ? 0 : integrity / statusParts):0}%   FUEL {owner.GetFuelLevel():P0}";
        }

        private void RefreshRadar()
        {
            var radar = owner.radar;
            bool radarOn = radar != null && radar.activated;
            var detector = radarOn ? (TargetDetector)radar : optical;
            radarDataReady = detector != null || owner.NetworkHQ != null;
            tracked = 0;
            plottedRadarUnits.Clear();
            if (detector != null && detector.activated)
                foreach (var contact in detector.detectedTargets)
                {
                    if (contact == null || contact == owner || contact.disabled) continue;
                    FeedContact(contact, contact.transform.GlobalPosition());
                }
            if (owner.NetworkHQ != null)
                foreach (var entry in owner.NetworkHQ.trackingDatabase)
                {
                    if (tracked >= radarMarks.Length) break;
                    var track = entry.Value;
                    if (track == null || !track.Observed() || !track.TryGetUnit(out var contact) || contact == owner || contact.disabled ||
                        (detector != null && detector.activated && detector.detectedTargets.Contains(contact)) ||
                        !owner.NetworkHQ.TryGetKnownPosition(contact, out var known)) continue;
                    FeedContact(contact, known);
                }
            var missiles = owner.GetMissileWarningSystem()?.knownMissiles;
            if (missiles != null)
                foreach (var threat in missiles)
                    if (threat != null && !threat.disabled) FeedContact(threat, threat.transform.GlobalPosition());
            for (int i = tracked; i < radarMarks.Length; i++) radarMarks[i].enabled = false;
            string source = radarOn ? "RDR" : optical != null && optical.activated ? "OPT / LINK" : "LINK";
            float capability = radar != null ? radar.GetRadarRange() : 0f;
            string range = float.IsFinite(capability) && capability > 0f ? $"  ·  MAX {capability / 1000f:0}KM" : "";
            var shortcut = radarRangeShortcut?.Value ?? default;
            string rangeHint = shortcut.MainKey == KeyCode.None ? "" : "  " + HighlightedShortcut(shortcut.ToString());
            radarRangeLabel.text = $"VIEW {radarTerrain.ViewRange / 1000f:0} KM{rangeHint}";
            radarFooter.text = $"{source}  ·  {tracked:00} TRK{range}";

            void FeedContact(Unit contact, GlobalPosition worldPosition)
            {
                if (tracked >= radarMarks.Length || !plottedRadarUnits.Add(contact)) return;
                var point = FortressRadarTerrain.Position(worldPosition);
                if (radarTerrain.ToPlot(point).sqrMagnitude > RadarRadius * RadarRadius) return;
                int index = tracked++;
                var marker = radarMarks[index];
                radarContacts[index] = point;
                Color.RGBToHSV(ContactColor(contact), out float hue, out float saturation, out _);
                marker.color = Color.HSVToRGB(hue, saturation, 1f);
                UpdateRadarMark(index);
            }
        }

        private static Sprite CreateRadarContactDot()
        {
            const int size = 16;
            var raster = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                name = "FORTRESS radar contact dot",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            var pixels = new Color32[size * size];
            var center = Vector2.one * ((size - 1) * .5f);
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float distance = (new Vector2(x, y) - center).magnitude;
                    byte alpha = (byte)Mathf.RoundToInt(255f * Mathf.Clamp01(size * .5f - distance));
                    pixels[y * size + x] = new Color32(255, 255, 255, alpha);
                }
            raster.SetPixels32(pixels);
            raster.Apply(false, true);
            return Sprite.Create(raster, new Rect(0, 0, size, size), Vector2.one * .5f, 100f, 0, SpriteMeshType.FullRect);
        }

        private Color ContactColor(Unit contact)
        {
            // Use the live native icon, including selection, exclusion and accessibility colors.
            if (SceneSingleton<DynamicMap>.i != null && DynamicMap.TryGetMapIcon(contact, out var native) && native?.iconImage != null)
                return native.iconImage.color;
            var theme = ThemeManager.Active?.ColorTheme;
            if (contact.NetworkHQ == null)
                return theme != null ? theme.MapIconNeutral : new Color(1f, .82f, .30f, 1f);
            if (DynamicMap.GetFactionMode(contact.NetworkHQ, checkNoFactionBeforeSpectator: true) == FactionMode.Friendly)
                return theme != null ? theme.MapIconFriendly : new Color(.32f, .73f, 1f, 1f);
            return theme != null ? theme.MapIconHostile : Damage;
        }

        private void UpdateRadarMark(int index)
        {
            var point = radarTerrain.ToPlot(radarContacts[index]);
            var marker = radarMarks[index];
            marker.enabled = point.sqrMagnitude <= RadarRadius * RadarRadius;
            marker.rectTransform.anchoredPosition = RadarPlotCenter + point;
        }

        internal bool TryGetRadarTerrainEvidence(out string evidence)
        {
            evidence = "terrain_layer_initialized=False";
            return radarTerrain != null && radarTerrain.TryGetEvidence(out evidence);
        }

        internal bool TryGetRadarZoomEvidence(out string evidence)
        {
            evidence = "terrain_layer_initialized=False";
            return radarTerrain != null && radarTerrain.TryGetZoomEvidence(out evidence);
        }

        internal void HideRadarTerrainForReview(bool hidden) => radarTerrain?.SetReviewHidden(hidden);

        internal bool TryGetRadarPixelSamples(Camera camera, float renderedNearClip, Texture2D frame, out List<float> pixels)
        {
            pixels = new List<float>();
            if (radarTerrain == null || frame == null || camera == null) return false;
            for (int x = -7; x <= 7; x++)
                for (int y = -7; y <= 7; y++)
                {
                    var point = new Vector2(x,y) * .1f;
                    float radius = point.magnitude;
                    if (point.x == 0f || point.y == 0f || radius > .81f || Mathf.Abs(radius-.5f) < .04f) continue;
                    var at = camera.WorldToViewportPoint(radarTerrain.WorldPoint(point));
                    if (at.z <= renderedNearClip || at.x < 0f || at.x >= 1f || at.y < 0f || at.y >= 1f) return false;
                    var color = frame.GetPixel((int)(at.x*frame.width),(int)(at.y*frame.height));
                    pixels.Add(color.r*.2126f + color.g*.7152f + color.b*.0722f);
                }
            return pixels.Count >= 80;
        }

        private void OnDestroy()
        {
            radarTerrain?.ReleaseRaster();
            if (radarContactDot == null) return;
            Destroy(radarContactDot.texture);
            Destroy(radarContactDot);
        }

        internal string StoresReviewEvidence() =>
            $"stores_plan_view={storesOutline?.sprite != null};bay_group_labels=1;physical_bay_cells={bayTiles?.Length ?? 0};loaded_bay_cells={loadedBayPositions};" +
            $"bay_rounds={bayAmmo};wing_cells={wingSlots?.Length ?? 0};battery_banks={bankGuns.Count(count => count > 0)};" +
            $"battery_rounds={string.Join(",", bankAmmo)};fitted_jamming_pods={fittedJammers}";

        internal bool TryGetReviewLook(Camera camera, Transform nativeView, out Quaternion look)
        {
            look = Quaternion.identity;
            if (panels == null || camera == null || nativeView == null || nativeView.parent == null) return false;
            var worldToPivot = Quaternion.Inverse(nativeView.parent.rotation);
            float shallowest = float.PositiveInfinity, deepest = float.NegativeInfinity;
            foreach (var panel in panels)
            {
                panel.GetWorldCorners(corners);
                foreach (var corner in corners)
                {
                    var point = worldToPivot * (corner - camera.transform.position);
                    if (point.z <= 0f) return false;
                    float down = Mathf.Atan2(-point.y, point.z) * Mathf.Rad2Deg;
                    shallowest = Mathf.Min(shallowest, down);
                    deepest = Mathf.Max(deepest, down);
                }
            }
            float pitch = (shallowest + deepest) * .5f;
            if (!float.IsFinite(pitch) || pitch < 0f || pitch > FortressCockpit.DownLookLimit()) return false;
            look = Quaternion.Euler(pitch, 0f, 0f);
            return true;
        }

        internal bool TryGetReviewEvidence(Camera camera, float renderedNearClip, out int visiblePanels, out int visibleHeadings,
                                           out int refreshed, out int indexedStations, out int damageParts, out int contactCount)
        {
            visiblePanels = 0;
            visibleHeadings = 0;
            refreshed = refreshes;
            indexedStations = nativeStationCount;
            damageParts = statusParts;
            contactCount = tracked;
            if (panels == null || camera == null || refreshed < 1 || !radarDataReady) return false;
            for (int i = 0; i < panels.Length; i++)
            {
                if (!canvases[i].isActiveAndEnabled || backgrounds[i].canvasRenderer.cull ||
                    (camera.cullingMask & (1 << panels[i].gameObject.layer)) == 0) continue;
                panels[i].GetWorldCorners(corners);
                if (ProjectsIntoView(requireWhole: true)) visiblePanels++;
                if (headings[i].isActiveAndEnabled && !headings[i].canvasRenderer.cull)
                {
                    headings[i].rectTransform.GetWorldCorners(corners);
                    if (ProjectsIntoView(requireWhole: false)) visibleHeadings++;
                }
            }
            return indexedStations == PayloadRegistry.PhysicalStoreCount && damageParts > 0 &&
                outline.enabled && masks.Count > 0 && storesOutline.enabled &&
                bayTiles.Length == PayloadRegistry.BayMountCount && wingTiles.Length == PayloadRegistry.WingMountCount;

            bool ProjectsIntoView(bool requireWhole)
            {
                float left = float.PositiveInfinity, bottom = float.PositiveInfinity;
                float right = float.NegativeInfinity, top = float.NegativeInfinity;
                foreach (var corner in corners)
                {
                    var point = camera.WorldToViewportPoint(corner);
                    if (point.z <= renderedNearClip) return false;
                    left = Mathf.Min(left, point.x);
                    right = Mathf.Max(right, point.x);
                    bottom = Mathf.Min(bottom, point.y);
                    top = Mathf.Max(top, point.y);
                }
                return requireWhole ? left >= 0f && right < 1f && bottom >= 0f && top < 1f :
                    Mathf.Min(1f, right) > Mathf.Max(0f, left) && Mathf.Min(1f, top) > Mathf.Max(0f, bottom);
            }
        }
    }
}
