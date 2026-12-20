using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace DFB.Fortress
{
    public sealed class FortressTurretOrders : MonoBehaviour
    {
        [Flags]
        internal enum TargetTypes : byte
        {
            None = 0, Aircraft = 1, Missile = 2, Ground = 4, Ship = 8,
            All = Aircraft | Missile | Ground | Ship
        }

        private const float Width = 1240f, Height = 368f;
        private const float MinimumRange = 500f, RangeStep = 1000f;
        private const float AmmoRefreshSeconds = .1f;
        private static readonly (TargetTypes Type, string Caption)[] TargetButtons =
        {
            (TargetTypes.Aircraft, "AIR"), (TargetTypes.Missile, "MISSILE"),
            (TargetTypes.Ground, "GROUND"), (TargetTypes.Ship, "SHIP")
        };

        private static readonly string[] BankNames = { "THUNDER", "BLIZZARD", "NOSE CIWS", "TAIL CIWS" };
        private static readonly Color Idle = new Color(.046f,.085f,.102f,1f);
        private static readonly Color Ink = new Color(.72f,.87f,.90f,1f);
        private static readonly Color Active = new Color(.13f,.32f,.26f,1f);
        private static readonly Color ActiveInk = new Color(.61f,1f,.78f,1f);
        private static readonly Color Selected = new Color(.33f,.24f,.095f,1f);
        private static readonly Color SelectedInk = new Color(1f,.84f,.50f,1f);
        private static readonly AccessTools.FieldRef<Turret, bool> DamagedTurret =
            AccessTools.FieldRefAccess<Turret, bool>("disabled");
        private static ConfigEntry<KeyboardShortcut> shortcut;
        internal static string ShortcutLabel => shortcut?.Value.ToString() ?? "F10";
        [SerializeField] private Aircraft owner;
        [SerializeField] private Transform anchor;

        private sealed class BankRow
        {
            internal readonly (Image Surface, TMP_Text Caption)[] Targets = new (Image, TMP_Text)[TargetButtons.Length];
            internal (Image Surface, TMP_Text Caption) Decrease, Increase;
            internal TMP_Text Range, Ammo;
            internal int LastAmmo = -1;
        }

        private readonly TargetTypes[] enabledTypes = { TargetTypes.All, TargetTypes.All, TargetTypes.All, TargetTypes.All };
        private readonly float[] rangeOverrides = new float[BankNames.Length];
        private readonly BankRow[] rows = new BankRow[BankNames.Length];
        private readonly int[] bankAmmo = new int[BankNames.Length];
        private readonly HashSet<Gun> countedGuns = new HashSet<Gun>();
        private float nextAmmoRefresh;
        private (Image Surface, TMP_Text Caption) editKey;
        private RectTransform panel;
        private Canvas display;
        internal bool IsOpen { get; private set; }

        internal static void BindSettings(ConfigFile config)
        {
            var defaultKey = new KeyboardShortcut(KeyCode.F10);
            shortcut = config.Bind("Fortress Turrets", "ControlPanelKey", defaultKey,
                "Enable or close the cursor for the cockpit turret controls.");
            if (shortcut.Value.ToString() == "F8") shortcut.Value = defaultKey;
        }

        internal static void Configure(Aircraft aircraft, Transform[] nodes)
        {
            var orders = aircraft.gameObject.AddComponent<FortressTurretOrders>();
            orders.owner = aircraft;
            orders.anchor = nodes.FirstOrDefault(node => node.name == "Cockpit_MFD_TurretOrders");
        }

        private static int BankIndex(Gun gun) => gun?.info?.name switch
        {
            NativeBattery.UpperInfoKey => 0,
            NativeBattery.LowerInfoKey => 1,
            NativeBattery.NoseInfoKey => 2,
            NativeBattery.RearInfoKey => 3,
            _ => -1
        };

        private static TargetTypes TypeOf(Unit unit) => unit switch
        {
            Missile _ => TargetTypes.Missile,
            Aircraft _ => TargetTypes.Aircraft,
            Ship _ => TargetTypes.Ship,
            _ => TargetTypes.Ground
        };

        internal bool Allows(Gun gun, Unit target)
        {
            int bank = BankIndex(gun);
            return bank < 0 || (enabledTypes[bank] & TypeOf(target)) != 0;
        }

        internal float RangeFor(Gun gun) => BankRange(BankIndex(gun));

        private float BankRange(int bank) =>
            bank < 0 || rangeOverrides[bank] <= 0f ? NativeBattery.AutomaticRangeMeters :
                Mathf.Min(rangeOverrides[bank], NativeBattery.AutomaticRangeMeters);

        internal void SetBank(int bank, TargetTypes types, float meters)
        {
            enabledTypes[bank] = types & TargetTypes.All;
            rangeOverrides[bank] = float.IsFinite(meters) && meters > 0f
                ? Mathf.Clamp(meters, MinimumRange, NativeBattery.AutomaticRangeMeters) : 0f;
            if (display != null) PaintButtons();
        }

        private bool InLocalCabin(CameraStateManager manager) =>
            anchor != null && owner != null && !owner.disabled && GameManager.gameResolution == GameResolution.Ongoing &&
            FortressCockpit.IsCabinView(manager, owner) && GameManager.GetLocalAircraft(out var local) && local == owner;

        private void LateUpdate()
        {
            var manager = SceneSingleton<CameraStateManager>.i;
            if (!InLocalCabin(manager))
            {
                Close();
                if (display != null) display.enabled = false;
                return;
            }

            if (display == null) Build(manager.mainCamera);
            if (!display.enabled || Time.unscaledTime >= nextAmmoRefresh) RefreshAmmo();
            display.enabled = true;
            if (!Application.isFocused || Time.timeScale <= 0f ||
                (CursorManager.GetFlags() & ~CursorFlags.CameraControlUI) != CursorFlags.None)
            {
                Close();
                return;
            }

            if (IsOpen && GameManager.playerInput?.GetButtonDown("Switch View") == true)
            {
                Close();
                return;
            }

            if (shortcut?.Value.IsDown() == true)
            {
                if (IsOpen) Close();
                else Open();
            }
            if (IsOpen && Input.GetMouseButtonDown(0)) Press(Input.mousePosition);
        }

        internal bool Open()
        {
            var manager = SceneSingleton<CameraStateManager>.i;
            if (IsOpen || !InLocalCabin(manager) || CursorManager.GetFlags() != CursorFlags.None) return IsOpen;
            if (display == null) Build(manager.mainCamera);
            CursorManager.SetFlag(CursorFlags.CameraControlUI, true);
            IsOpen = CursorManager.Visible;
            if (!IsOpen) CursorManager.SetFlag(CursorFlags.CameraControlUI, false);
            PaintButtons();
            return IsOpen;
        }

        internal void Close()
        {
            if (!IsOpen) return;
            IsOpen = false;
            CursorManager.SetFlag(CursorFlags.CameraControlUI, false);
            if (display != null) PaintButtons();
        }

        private void OnDisable()
        {
            Close();
            if (display != null) display.enabled = false;
        }

        private void Build(Camera camera)
        {
            var assembly = new GameObject("Fortress cockpit turret controls", typeof(RectTransform), typeof(Canvas));
            panel = assembly.GetComponent<RectTransform>();
            panel.SetParent(anchor, false);
            panel.localScale = Vector3.one * ((31f * 100f / 2140f) / Width);
            panel.sizeDelta = new Vector2(Width, Height);
            display = assembly.GetComponent<Canvas>();
            display.renderMode = RenderMode.WorldSpace;
            display.worldCamera = camera;
            FortressCockpitDisplays.Block(panel, "Glass", Vector2.zero, panel.sizeDelta, new Color(.018f,.038f,.047f,1f));
            FortressCockpitDisplays.Block(panel, "Range divider", new Vector2(238f,-16f), new Vector2(2f,300f), Idle);
            FortressCockpitDisplays.Text(panel, "Targets column", "AUTO TARGETS", new Vector2(-96f,154f),
                new Vector2(570f,36f), 23f, Ink);
            FortressCockpitDisplays.Text(panel, "Range column", "AUTO RANGE (KM)", new Vector2(423f,154f),
                new Vector2(340f,36f), 23f, Ink);
            editKey = Button(ShortcutLabel, -536f, 154f, 140f, 38f, 23f);
            for (int i = 0; i < BankNames.Length; i++)
            {
                float y = 103f - 79f * i;
                var row = rows[i] = new BankRow();
                FortressCockpitDisplays.Text(panel, BankNames[i] + " label", BankNames[i],
                    new Vector2(-502f,y+15f), new Vector2(196f,30f), 26f, Ink, TextAlignmentOptions.MidlineLeft);
                row.Ammo = FortressCockpitDisplays.Text(panel, BankNames[i] + " remaining rounds", "",
                    new Vector2(-502f,y-16f), new Vector2(196f,29f), 24f, ActiveInk, TextAlignmentOptions.MidlineLeft);
                for (int target = 0; target < TargetButtons.Length; target++)
                    row.Targets[target] = Button(TargetButtons[target].Caption, -327f + 154f * target, y, 144f, 63f);
                row.Decrease = Button("-", 303f, y, 84f, 63f, 30f);
                row.Range = FortressCockpitDisplays.Text(panel, BankNames[i] + " auto range", "",
                    new Vector2(423f,y), new Vector2(148f,63f), 28f, ActiveInk);
                row.Increase = Button("+", 543f, y, 84f, 63f, 30f);
            }
            PaintButtons();
            RefreshAmmo();
        }

        private void RefreshAmmo()
        {
            nextAmmoRefresh = Time.unscaledTime + AmmoRefreshSeconds;
            countedGuns.Clear();
            Array.Clear(bankAmmo, 0, bankAmmo.Length);
            foreach (var station in owner.weaponStations)
                foreach (var weapon in station.Weapons)
                {
                    if (!(weapon is Gun gun) || gun == null || gun.attachedUnit != owner ||
                        !gun.gameObject.activeInHierarchy || !countedGuns.Add(gun)) continue;
                    int bank = BankIndex(gun);
                    if (bank < 0 || !gun.IsAttached()) continue;
                    var turret = gun.GetComponentInParent<Turret>();
                    // Native turrets and guns also disable their Updates while idle.
                    if (turret == null || DamagedTurret(turret)) continue;
                    bankAmmo[bank] += Mathf.Max(0, gun.GetAmmoTotal());
                }

            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                int rounds = bankAmmo[i];
                if (row.LastAmmo == rounds) continue;
                row.LastAmmo = rounds;
                row.Ammo.text = rounds.ToString("N0", CultureInfo.InvariantCulture) + " RDS";
                row.Ammo.color = rounds > 0 ? ActiveInk : SelectedInk;
            }
        }

        private (Image Surface, TMP_Text Caption) Button(string caption, float x, float y, float width, float height, float font = 25f)
        {
            var position = new Vector2(x,y);
            var size = new Vector2(width,height);
            return (FortressCockpitDisplays.Block(panel, caption + " key", position, size, Idle),
                FortressCockpitDisplays.Text(panel, caption + " caption", caption, position, size, font, Ink));
        }

        private static void ColorButton((Image Surface, TMP_Text Caption) button, Color background, Color label)
        {
            button.Surface.color = background;
            button.Caption.color = label;
        }

        private void PaintButtons()
        {
            editKey.Caption.text = FortressCockpitDisplays.HighlightedShortcut(ShortcutLabel);
            ColorButton(editKey, IsOpen ? Selected : Idle, IsOpen ? SelectedInk : Ink);
            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                for (int target = 0; target < row.Targets.Length; target++)
                {
                    bool enabled = (enabledTypes[i] & TargetButtons[target].Type) != 0;
                    ColorButton(row.Targets[target], enabled ? Active : Idle, enabled ? ActiveInk : Ink);
                }
                float range = BankRange(i);
                row.Range.text = (range / 1000f).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
                ColorButton(row.Decrease, Idle, range > MinimumRange ? Ink : Ink * .45f);
                ColorButton(row.Increase, Idle, range < NativeBattery.AutomaticRangeMeters ? Ink : Ink * .45f);
            }
        }

        private bool Press(Vector2 cursor)
        {
            if (!IsOpen || display == null || !display.enabled ||
                !RectTransformUtility.ScreenPointToLocalPointInRectangle(panel,cursor,display.worldCamera,out var local) ||
                !panel.rect.Contains(local)) return false;

            if (Inside(editKey,local))
            {
                Close();
                return true;
            }
            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                for (int target = 0; target < row.Targets.Length; target++)
                {
                    if (!Inside(row.Targets[target], local)) continue;
                    enabledTypes[i] ^= TargetButtons[target].Type;
                    PaintButtons();
                    return true;
                }
                float shift = Inside(row.Decrease, local) ? -RangeStep : Inside(row.Increase, local) ? RangeStep : 0f;
                if (shift == 0f) continue;
                SetBank(i, enabledTypes[i], Mathf.Clamp(BankRange(i) + shift, MinimumRange, NativeBattery.AutomaticRangeMeters));
                return true;
            }
            return false;

            bool Inside((Image Surface, TMP_Text Caption) button, Vector2 point)
            {
                var rect = button.Surface.rectTransform;
                return rect.rect.Contains(point - rect.anchoredPosition);
            }
        }

        internal bool TryReviewClick(int bank, int target)
        {
            if (!Open() || display.worldCamera == null || panel.parent != anchor) return false;
            var camera = display.worldCamera;
            var row = rows[bank];
            var originalTypes = enabledTypes[bank];
            float originalRange = rangeOverrides[bank];
            float decreasedRange = Mathf.Clamp(BankRange(bank) - RangeStep, MinimumRange, NativeBattery.AutomaticRangeMeters);
            float increasedRange = Mathf.Clamp(decreasedRange + RangeStep, MinimumRange, NativeBattery.AutomaticRangeMeters);
            try
            {
                return Click(row.Targets[target]) && enabledTypes[bank] == (originalTypes ^ TargetButtons[target].Type) &&
                    Click(row.Decrease) && Mathf.Approximately(BankRange(bank), decreasedRange) &&
                    Click(row.Increase) && Mathf.Approximately(BankRange(bank), increasedRange);
            }
            finally { SetBank(bank, originalTypes, originalRange); }

            bool Click((Image Surface, TMP_Text Caption) button)
            {
                var point = camera.WorldToScreenPoint(button.Surface.rectTransform.position);
                return point.z > camera.nearClipPlane && camera.pixelRect.Contains(point) && Press(point);
            }
        }

        internal bool TryReviewAmmo(Camera camera, int[] counts)
        {
            if (camera == null || display == null || !display.isActiveAndEnabled || counts.Length != rows.Length) return false;
            var corners = new Vector3[4];
            for (int i = 0; i < rows.Length; i++)
            {
                var label = rows[i].Ammo;
                if (!label.isActiveAndEnabled || label.canvasRenderer.cull || !label.text.EndsWith(" RDS", StringComparison.Ordinal) ||
                    !int.TryParse(label.text.Substring(0, label.text.Length - 4), NumberStyles.AllowThousands,
                        CultureInfo.InvariantCulture, out counts[i])) return false;
                label.rectTransform.GetWorldCorners(corners);
                foreach (var corner in corners)
                {
                    var view = camera.WorldToViewportPoint(corner);
                    if (view.z <= camera.nearClipPlane || view.x < 0f || view.x > 1f || view.y < 0f || view.y > 1f) return false;
                }
            }
            return true;
        }

        internal bool TryGetReviewLook(CameraStateManager camera, out Quaternion look)
        {
            look = Quaternion.identity;
            if (anchor == null || camera?.mainCamera == null || camera.transform.parent == null) return false;
            var relative = camera.transform.parent.InverseTransformDirection(anchor.position - camera.mainCamera.transform.position);
            float pitch = Mathf.Atan2(-relative.y, relative.z) * Mathf.Rad2Deg;
            if (relative.z <= 0f || pitch < 0f || pitch > FortressCockpit.DownLookLimit()) return false;
            look = Quaternion.Euler(pitch,0f,0f);
            return true;
        }
    }
}

