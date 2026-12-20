using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using NuclearOption.Jobs;
using UnityEngine;

namespace DFB.Fortress
{
    // Aircraft control inputs drive the same named pivots demonstrated in Blender.
    // Guns/turret targeting are separate from this geometry/animation layer.
    public sealed class AirframeAnimator : MonoBehaviour
    {
        [SerializeField] private Aircraft aircraft;
        private ModelAsset model;
        [SerializeField] private Transform[] pivots;
        [SerializeField] private AeroPart[] canardParts;
        [SerializeField] private float[] canardMovingFractions;
        private readonly List<int> canards = new List<int>();
        private static readonly HashSet<AirframeAnimator> activeAnimators = new HashSet<AirframeAnimator>();
        private float[] amounts;
        private float cockpitStickRoll;
        internal float LastCanardPitchInput { get; private set; }
        private float bayAmount;
        private BayDoor[] stockBayDoors;
        private Renderer[] navigationLenses;
        private sbyte[] navigationPulse;
        private MaterialPropertyBlock lightProperties;
        private readonly List<MountedMissile> mountedStores = new List<MountedMissile>();
        internal const float FlashPeriod = 1.15f;
        internal const float RapidFlashPeriod = 1.20f;
        internal const int NavigationPhaseGroups = 4;
        internal const float RapidFlashDuration = .065f;
        internal const float RapidSecondFlashTime = .120f;
        private const float FlashDuration = .16f;
        private const float DoubleFlashDuration = .115f;
        private const float SecondFlashTime = .235f;
        private const float DefaultCanardSpeed = 65f, DefaultControlSurfaceSpeed = 45f;
        private const float AuxiliaryRollLimitDegrees = 34f;
        private static ConfigEntry<float> canardSpeed, controlSurfaceSpeed;
        internal static float CanardSpeedDegPerSecond => canardSpeed?.Value ?? DefaultCanardSpeed;
        private static readonly int Emission = Shader.PropertyToID("_EmissionColor");
        private static readonly System.Reflection.FieldInfo DoorAmount = HarmonyLib.AccessTools.Field(typeof(BayDoor), "openAmount");
        private static readonly System.Reflection.FieldInfo SpawnedMount = HarmonyLib.AccessTools.Field(typeof(Hardpoint), "spawnedPrefab");

        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(JobManager), "ScheduleJobs"),
                prefix: new HarmonyMethod(typeof(AirframeAnimator), nameof(BeforeNativeAero)) { priority = Priority.Last });
            FortressFixedCanardLift.Install(harmony);
        }

        internal static void BindSettings(ConfigFile config)
        {
            const string section = "Fortress Control Surfaces";
            canardSpeed = config.Bind(section, "CanardSpeedDegPerSecond", DefaultCanardSpeed,
                new ConfigDescription("All-moving foreplane deflection rate in degrees per second. The native lift normal follows the same pivot.",
                    new AcceptableValueRange<float>(20f, 120f)));
            controlSurfaceSpeed = config.Bind(section, "HingedSurfaceSpeedDegPerSecond", DefaultControlSurfaceSpeed,
                new ConfigDescription("Visible travel rate of the main and auxiliary roll surfaces, elevator and rudder in degrees per second.",
                    new AcceptableValueRange<float>(20f, 120f)));
        }
        private void Awake()
        {
            model = AircraftRegistry.Model;
            if (aircraft == null) aircraft = GetComponent<Aircraft>();
            if (model == null || pivots == null || pivots.Length != model.Nodes.Count) { enabled = false; return; }
            amounts = new float[pivots.Length]; stockBayDoors = GetComponentsInChildren<BayDoor>(true);
            BindAnimatedNodes();
            BindFixedCanardSections();
        }
        internal void Configure(Aircraft owner, ModelAsset source, Transform[] nodes)
        {
            aircraft = owner; model = source; pivots = nodes; amounts = new float[nodes.Length];
            BindAnimatedNodes();
            var nativeParts = owner.GetComponentsInChildren<AeroPart>(true);
            canardParts = new AeroPart[canards.Count];
            for (int i = 0; i < canards.Count; i++)
                canardParts[i] = Array.Find(nativeParts, part => part.LiftNormal == pivots[canards[i]]);
            if (canards.Count != 2 || Array.Exists(canardParts, part => part == null))
                throw new InvalidOperationException("Both Fortress canards need a native aerodynamic part bound to the visible hinge.");
            MeasureCanardSections();
            BindFixedCanardSections();
        }

        private void MeasureCanardSections()
        {
            var bodyFrame = aircraft.transform.worldToLocalMatrix;
            var fractions = new float[canards.Count];
            for (int i = 0; i < canards.Count; i++)
            {
                int hinge = canards[i];
                string pivotName = model.Nodes[hinge].Name;
                string side = pivotName.EndsWith("_R", StringComparison.Ordinal) ? "R" : "L";
                string stationary = $"Canard_Fixed_Root_{side}_";
                string rotating = $"Canard_{side}_";
                double fixedArea = 0d, movingArea = 0d;
                for (int j = 0; j < model.Nodes.Count; j++)
                {
                    var node = model.Nodes[j];
                    if (node.Mesh == null) continue;
                    if (node.Parent == 0 && node.Name.StartsWith(stationary, StringComparison.Ordinal))
                        fixedArea += ProjectCanardArea(node.Mesh, bodyFrame * pivots[j].localToWorldMatrix);
                    else if (node.Parent == hinge && node.Name.StartsWith(rotating, StringComparison.Ordinal))
                        movingArea += ProjectCanardArea(node.Mesh, bodyFrame * pivots[j].localToWorldMatrix);
                }
                if (fixedArea <= 0d || movingArea <= 0d) return; // Older unsplit geometry keeps the original aerodynamic part.
                fractions[i] = (float)(movingArea / (fixedArea + movingArea));
                Plugin.Log.LogInfo($"Fortress foreplane {side} mesh projection: fixed_m2={fixedArea:F6};" +
                    $"moving_m2={movingArea:F6};moving_fraction={fractions[i]:F8}.");
            }
            canardMovingFractions = fractions;
        }

        private static double ProjectCanardArea(Mesh mesh, Matrix4x4 bodyFromMesh)
        {
            var points = mesh.vertices;
            for (int i = 0; i < points.Length; i++) points[i] = bodyFromMesh.MultiplyPoint3x4(points[i]);
            var triangles = mesh.triangles;
            double area = 0d;
            for (int i = 0; i < triangles.Length; i += 3)
            {
                var a = points[triangles[i]];
                var b = points[triangles[i + 1]] - a;
                var c = points[triangles[i + 2]] - a;
                // Divide the unsigned triangle projections by two for a closed upper/lower skin.
                area += .25d * Math.Abs((double)b.x * c.z - (double)b.z * c.x);
            }
            return area;
        }

        private void BindFixedCanardSections()
        {
            if (aircraft == null || canardParts == null || canardParts.Length != canards.Count ||
                canardMovingFractions == null || canardMovingFractions.Length != canards.Count) return;
            for (int i = 0; i < canards.Count; i++)
            {
                int index = canards[i];
                if (canardParts[i] != null)
                    FortressFixedCanardLift.Bind(aircraft, canardParts[i], pivots[index], model.Nodes[index].Rotation,
                        canardMovingFractions[i]);
            }
        }
        internal void SetBayAmount(float amount) => bayAmount = Mathf.Clamp01(amount);

        private void BindAnimatedNodes()
        {
            navigationLenses = new Renderer[pivots.Length];
            navigationPulse = new sbyte[pivots.Length];
            lightProperties = new MaterialPropertyBlock();
            canards.Clear();
            for (int i = 0; i < pivots.Length; i++)
            {
                if (model.Nodes[i].Kind == 19)
                    navigationLenses[i] = pivots[i].GetComponent<Renderer>();
                else if (model.Nodes[i].Kind == 9) canards.Add(i);
            }
        }

        internal static bool NavigationFlashIsOn(float seconds, bool doubleFlash, bool rapidFlash, float phaseFraction)
        {
            if (rapidFlash)
            {
                // One clock drives the four nose-to-tail slots. Both sides of each
                // pair store the same quarter-cycle offset in the exported model.
                float strobe = Mathf.Repeat(seconds - phaseFraction * RapidFlashPeriod, RapidFlashPeriod);
                return strobe < RapidFlashDuration || (strobe >= RapidSecondFlashTime &&
                    strobe < RapidSecondFlashTime + RapidFlashDuration);
            }
            float cycle = Mathf.Repeat(seconds, FlashPeriod);
            return doubleFlash
                ? cycle < DoubleFlashDuration || (cycle >= SecondFlashTime && cycle < SecondFlashTime + DoubleFlashDuration)
                : cycle < FlashDuration;
        }

        private void SetNavigationFlash(int index, ModelAsset.Node node)
        {
            var lens = navigationLenses[index];
            if (lens == null || lens.sharedMaterial == null || !lens.sharedMaterial.HasProperty(Emission)) return;

            // The navigation node stores the double and rapid pattern flags in X and Y.
            bool rapid = node.Axis.y > .5f;
            sbyte state = NavigationFlashIsOn(Time.time, node.Axis.x > .5f, rapid, node.Parameter) ? (sbyte)1 : (sbyte)-1;
            if (navigationPulse[index] == state) return;

            navigationPulse[index] = state;
            lens.GetPropertyBlock(lightProperties);
            float strength = state > 0 ? (rapid ? 2.5f : 1.8f) : .14f;
            lightProperties.SetColor(Emission, lens.sharedMaterial.GetColor(Emission) * strength);
            lens.SetPropertyBlock(lightProperties);
        }

        private bool HasMountedStore(int station, bool requireAmmunition = true)
        {
            var sets = aircraft?.weaponManager?.hardpointSets;
            int setIndex = PayloadRegistry.IsBayStation(station) ? 0 : PayloadRegistry.WingSetIndex(station);
            if (sets == null || (uint)setIndex >= (uint)sets.Length || sets[setIndex]?.hardpoints == null) return false;

            foreach (var hp in sets[setIndex].hardpoints)
            {
                if (hp.HardpointIndex != station) continue;
                if (!(SpawnedMount.GetValue(hp) is GameObject mount) || mount == null ||
                    requireAmmunition && !mount.activeInHierarchy)
                    continue;
                mountedStores.Clear();
                mount.GetComponentsInChildren(false, mountedStores);
                bool loaded = mountedStores.Exists(store => store.GetAmmoLoaded() > 0) ||
                    (mountedStores.Count == 0 && mount.GetComponentInChildren<MountedMissile>(true) == null);
                // Hardware stays fitted after the last round leaves. An empty
                // station is hidden only when its mount is actually removed.
                mount.GetComponent<FortressCompositeRackVisual>()?.SetInstalled(true);
                if (!requireAmmunition || loaded) return true;
            }
            return false;
        }

        private void FixedUpdate()
        {
            // Remote aircraft still need their own visual step.
            if (aircraft != null && !aircraft.LocalSim) AdvanceCanards();
        }

        private void OnEnable() => activeAnimators.Add(this);
        private void OnDisable() => activeAnimators.Remove(this);

        private static void BeforeNativeAero()
        {
            // Both the renderer and AeroPart's lift normal share these transforms.
            // Write the last filtered input before the game samples them for its jobs.
            foreach (var animator in activeAnimators)
                if (animator.aircraft != null && animator.aircraft.LocalSim) animator.AdvanceCanards();
        }

        private void AdvanceCanards()
        {
            if (!isActiveAndEnabled || aircraft == null || model == null || amounts == null || canards.Count == 0) return;
            float pitch = Mathf.Clamp(aircraft.GetInputs()?.pitch ?? 0f, -1f, 1f);
            LastCanardPitchInput = pitch;
            float step = CanardSpeedDegPerSecond * Time.fixedDeltaTime;
            for (int i = 0; i < canards.Count; i++)
            {
                int index = canards[i];
                var node = model.Nodes[index];
                float target = FortressFlightControls.LimitCanard(aircraft, canardParts?[i], pivots[index], node, pitch * node.Parameter);
                amounts[index] = Mathf.MoveTowards(amounts[index], target, step);
                pivots[index].localRotation = node.Rotation * Quaternion.AngleAxis(amounts[index], node.Axis);
            }
        }

        private void LateUpdate()
        {
            if (model == null || pivots == null) return;
            if (stockBayDoors != null && stockBayDoors.Length > 0)
            {
                float open = 0f;
                foreach (var door in stockBayDoors) if (door != null) open = Mathf.Max(open, (float)DoorAmount.GetValue(door));
                bayAmount = open;
            }
            var inputs = aircraft != null ? aircraft.GetInputs() : null;
            float rollCommand = Mathf.Clamp(inputs?.roll ?? 0f, -1f, 1f);
            for (int i = 0; i < pivots.Length; i++)
            {
                var n = model.Nodes[i]; var t = pivots[i];
                if (n.Kind == 1) continue; // FortressPropellerMotion owns both coaxial stages.
                float input = 0f;
                switch (n.Kind)
                {
                    case 16: input = aircraft != null && aircraft.HasEjected() ? n.Parameter : 0f; break;
                    case 17:
                        int crew = Mathf.RoundToInt(n.Parameter);
                        bool show = aircraft == null || crew >= aircraft.pilots.Length || !aircraft.pilots[crew].ejected;
                        if (t.gameObject.activeSelf != show) t.gameObject.SetActive(show);
                        continue;
                    case 2: input = bayAmount * 86f * n.Parameter; break;
                    case 5: input = rollCommand * n.Parameter; break;
                    case 6: input = Mathf.Clamp(inputs?.pitch ?? 0f, -1f, 1f) * n.Parameter; break;
                    case 7: input = Mathf.Clamp(inputs?.yaw ?? 0f, -1f, 1f) * n.Parameter; break;
                    case 8:
                        // Both outer hinge axes lower the trailing edge at positive angles.
                        // Match the main wing's right/left gains and leave clearance on upward travel.
                        input = Mathf.Clamp(rollCommand * n.Parameter * Mathf.Sign(n.Position.x),
                            -AuxiliaryRollLimitDegrees, AuxiliaryRollLimitDegrees);
                        break;
                    case 25:
                        // Hand controls follow the same native inputs as the
                        // airplane; only their visible joint angles change here.
                        float stickPitch = Mathf.Clamp(inputs?.pitch ?? 0f, -1f, 1f) * n.Parameter;
                        float stickRoll = Mathf.Clamp(inputs?.roll ?? 0f, -1f, 1f) * n.Parameter;
                        amounts[i] = Mathf.MoveTowards(amounts[i], stickPitch, 120f * Time.deltaTime);
                        cockpitStickRoll = Mathf.MoveTowards(cockpitStickRoll, stickRoll, 120f * Time.deltaTime);
                        t.localRotation = n.Rotation * Quaternion.AngleAxis(amounts[i], n.Axis) *
                            Quaternion.AngleAxis(-cockpitStickRoll, Vector3.forward);
                        continue;
                    case 26: input = Mathf.Clamp01(inputs?.throttle ?? 0f) * n.Parameter; break;
                    case 18:
                        bool populated = HasMountedStore(Mathf.RoundToInt(n.Parameter), requireAmmunition: false);
                        if (t.gameObject.activeSelf != populated) t.gameObject.SetActive(populated);
                        continue;
                    case 19:
                        SetNavigationFlash(i, n);
                        continue;
                    case 20:
                        var visualSource = pivots[n.Anchor];
                        float referencePitch = Mathf.DeltaAngle(0f, visualSource.localEulerAngles.x);
                        bool lowerMount = visualSource.name.StartsWith("Ventral_", StringComparison.Ordinal);
                        input = Mathf.Clamp(lowerMount ? referencePitch : -referencePitch, -5f, n.Parameter);
                        break;
                    case 14:
                        int station = Mathf.RoundToInt(Mathf.Abs(n.Parameter)) - 1;
                        if (aircraft?.weaponManager?.hardpointSets != null)
                            input = HasMountedStore(station) ? 0 : 35f * Mathf.Sign(n.Parameter);
                        break;
                    default: continue;
                }
                float speed = n.Kind == 16 ? 720f : n.Kind == 26 ? 80f : n.Kind >= 5 && n.Kind <= 8
                    ? controlSurfaceSpeed?.Value ?? DefaultControlSurfaceSpeed : 45f;
                amounts[i] = Mathf.MoveTowards(amounts[i], input, speed * Time.deltaTime);
                t.localRotation = n.Rotation * Quaternion.AngleAxis(amounts[i], n.Axis);
            }
            for (int i = 0; i < pivots.Length; i++)
            {
                var n = model.Nodes[i]; if (n.Kind != 10) continue;
                var a = pivots[n.Anchor]; var b = pivots[n.Target]; var d = b.position - a.position;
                if (d.sqrMagnitude < 1e-8f) continue;
                var t = pivots[i]; var root = pivots[0];
                t.position = a.position;
                t.rotation = Quaternion.FromToRotation(root.right, d.normalized) * root.rotation;
                t.localScale = new Vector3(d.magnitude / Mathf.Max(.001f, n.Parameter), 1f, 1f);
            }
        }
    }
}
