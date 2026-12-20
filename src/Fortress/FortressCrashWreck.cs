using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed class FortressCrashWreck : MonoBehaviour
    {
        internal const int ExpectedPieceCount = 17;
        private const float SevereContactNormalSpeed = 42f;
        private const float FatalFrameImpactDamage = 45f;
        internal static readonly string[] TailSections =
        {
            "Wreck_Horizontal_Tail_L", "Wreck_Horizontal_Tail_R",
            "Wreck_Vertical_Tail_L", "Wreck_Vertical_Tail_R"
        };
        private static readonly System.Reflection.FieldInfo NativeDebrisBody = AccessTools.Field(typeof(Wreckage), "debrisRB");
        private static readonly System.Reflection.FieldInfo NativeWreckMass = AccessTools.Field(typeof(Wreckage), "mass");
        private static readonly System.Reflection.FieldInfo CriticalPart = AccessTools.Field(typeof(UnitPart), "criticalPart");
        private static ModelAsset wreck;
        [SerializeField] private Aircraft owner;
        [SerializeField] private Transform intact;
        private readonly List<(AeroPart Part, Action<UnitPart.OnApplyDamage> Handler)> damageHooks =
            new List<(AeroPart, Action<UnitPart.OnApplyDamage>)>();
        private readonly List<AeroPart> criticalParts = new List<AeroPart>();
        private float lastDamagingImpact = float.NegativeInfinity;
        private float lastStructuralImpact = float.NegativeInfinity;
        private float detachedCriticalAt = float.NegativeInfinity;
        private float hardStaticContactAt = float.NegativeInfinity;
        private float frameDestroyedByImpactAt = float.NegativeInfinity;
        private bool criticalStructureFailed;
        private bool impactSeveredCore;
        private bool attempted;
        internal IReadOnlyList<GameObject> Published { get; private set; } = Array.Empty<GameObject>();
        internal int PublishedPieces => Published.Count;
        internal bool IntactVisible => intact != null && intact.gameObject.activeInHierarchy;

        internal static void Configure(Aircraft aircraft, Transform visual)
        {
            var crash = aircraft.gameObject.AddComponent<FortressCrashWreck>();
            crash.owner = aircraft;
            crash.intact = visual;
        }

        private void Start()
        {
            if (owner == null || owner.definition != AircraftRegistry.Definition || GameManager.IsHeadless) return;
            foreach (var part in owner.GetAllParts().OfType<AeroPart>().Where(part => part != null).Distinct())
            {
                bool critical = part == owner.cockpit || CriticalPart?.GetValue(part) is true;
                bool loadBearingFrame = part.gameObject == owner.gameObject || part.name == "fuselage_F" || part.name == "fuselage_R";
                Action<UnitPart.OnApplyDamage> handler = damage => ObserveDamage(part, critical, loadBearingFrame, damage);
                part.onApplyDamage += handler;
                damageHooks.Add((part, handler));
                if (critical)
                {
                    part.OnDetach += OnCriticalPartDetached;
                    criticalParts.Add(part);
                }
            }
        }

        private void OnDestroy()
        {
            foreach (var hook in damageHooks)
                if (hook.Part != null) hook.Part.onApplyDamage -= hook.Handler;
            foreach (var part in criticalParts)
                if (part != null) part.OnDetach -= OnCriticalPartDetached;
        }

        private void OnCriticalPartDetached(UnitPart part)
        {
            if (!attempted && part != null) detachedCriticalAt = Time.fixedTime;
        }

        internal void ObserveCollision(AeroPart part, Collision collision)
        {
            if (attempted || owner == null || !owner.LocalSim || part.IsDetached() || collision.contactCount == 0 ||
                collision.rigidbody != null || collision.collider == null ||
                collision.collider.gameObject.layer != PhysicsLayers.Statics) return;
            float normalSpeed = Mathf.Abs(Vector3.Dot(collision.relativeVelocity, collision.GetContact(0).normal));
            if (normalSpeed >= SevereContactNormalSpeed) hardStaticContactAt = Time.fixedTime;
        }

        private void ObserveDamage(AeroPart part, bool critical, bool loadBearingFrame, UnitPart.OnApplyDamage damage)
        {
            if (attempted || part == null || damage.detached || part.IsDetached()) return;
            criticalStructureFailed |= critical && damage.hitPoints <= 0f;
            if (damage.impactDamage > 0f) lastDamagingImpact = Time.fixedTime;
            // A broken cockpit joint can leave the cockpit's native HP intact.
            if (damage.impactDamage >= 18f) lastStructuralImpact = Time.fixedTime;
            if (loadBearingFrame && damage.impactDamage >= FatalFrameImpactDamage && damage.hitPoints <= 0f &&
                damage.hitPoints + damage.impactDamage > 0f)
                frameDestroyedByImpactAt = Time.fixedTime;
        }

        private void LateUpdate()
        {
            if (attempted || owner == null || intact == null || GameManager.IsHeadless ||
                MainMenu.ApplicationIsQuitting || Datum.origin == null || GameManager.gameState == GameState.Encyclopedia ||
                NetworkSceneSingleton<MissionManager>.i == null || GameManager.gameResolution != GameResolution.Ongoing)
                return;

            impactSeveredCore |= Math.Abs(detachedCriticalAt - lastStructuralImpact) <= 1.25f;
            bool abandonedImpact = owner.HasEjected() && Time.fixedTime - lastDamagingImpact <= .5f;
            bool frameCrash = Math.Abs(hardStaticContactAt - frameDestroyedByImpactAt) <= .10f;
            if (!criticalStructureFailed && !abandonedImpact && !impactSeveredCore && !frameCrash) return;
            if (!owner.disabled)
            {
                if ((!impactSeveredCore && !frameCrash) || !owner.IsServer) return;
                owner.Networkdisabled = true;
                owner.ReportKilled();
                if (!owner.disabled) return;
            }

            attempted = true;
            var created = new List<GameObject>();
            try
            {
                SpawnDebris(created);
                intact.gameObject.SetActive(false);
                Published = created;
                string reason = frameCrash ? "severe ground impact destroyed a load-bearing fuselage section" :
                    impactSeveredCore ? "native impact severed a critical attachment" :
                    abandonedImpact ? "native collision damaged the ejected airframe" : "native critical airframe damage";
                Plugin.Log.LogInfo($"Fortress crash wreck: spawned {PublishedPieces} original debris sections after " +
                    $"{reason}.");
            }
            catch (Exception error)
            {
                foreach (var piece in created) if (piece != null) Destroy(piece);
                Plugin.Log.LogWarning("Fortress crash wreck kept the native aircraft visuals. " + error.Message);
            }
        }

        private static ModelAsset ReadWreck()
        {
            if (wreck != null) return wreck;
            using var source = FortressEmbeddedAssets.Open(FortressEmbeddedAssets.WreckFile);
            var fallback = AircraftRegistry.Model.Nodes.First(node => node.Material != null).Material;
            wreck = ModelAsset.Load(source, fallback);
            return wreck;
        }

        private void SpawnDebris(List<GameObject> created)
        {
            var model = ReadWreck();
            var roots = Enumerable.Range(1, model.Nodes.Count - 1)
                .Where(i => model.Nodes[i].Parent == 0 && model.Nodes[i].Mesh == null &&
                    model.Nodes[i].Name.StartsWith("Wreck_", StringComparison.Ordinal)).ToArray();
            var names = new HashSet<string>(roots.Select(index => model.Nodes[index].Name), StringComparer.Ordinal);
            if (names.Count != ExpectedPieceCount || roots.Length != names.Count || !TailSections.All(names.Contains))
                throw new InvalidOperationException("The wreck needs all seventeen sections, including four independent stabilizers.");

            var fixture = owner.CockpitRB() ?? owner.rb;
            var colliders = new List<Collider>(roots.Length);
            var oldColliders = owner.GetAllParts().Where(part => part != null)
                .SelectMany(part => part.GetComponentsInChildren<Collider>(true))
                .Concat(owner.GetComponentsInChildren<Collider>(true))
                .Where(item => item != null && item.enabled && !item.isTrigger).Distinct().ToArray();

            foreach (int index in roots)
            {
                var node = model.Nodes[index];
                var section = model.BuildStore(index, Datum.origin);
                created.Add(section.gameObject);
                section.SetPositionAndRotation(owner.transform.TransformPoint(node.Position),
                    owner.transform.rotation * node.Rotation);
                FortressLiveries.PaintDebris(section, owner.NetworkLiveryKey);

                var bounds = PartBounds(section);
                var collider = section.gameObject.AddComponent<BoxCollider>();
                collider.center = bounds.center;
                collider.size = Vector3.Max(bounds.size * .86f, Vector3.one * .18f);
                foreach (var old in oldColliders) Physics.IgnoreCollision(collider, old);
                foreach (var previous in colliders) Physics.IgnoreCollision(collider, previous);
                colliders.Add(collider);

                var body = section.gameObject.AddComponent<Rigidbody>();
                float size = collider.size.x * collider.size.y * collider.size.z;
                body.mass = Mathf.Clamp(size * 15f, 400f, 12000f);
                body.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
                body.drag = .31f;
                body.angularDrag = .38f;
                body.maxAngularVelocity = 3f;
                Vector3 relative = node.Position;
                var separation = new Vector3(Mathf.Clamp(relative.x * .22f, -6f, 6f), .25f,
                    Mathf.Clamp(relative.z * .19f, -3f, 3f));
                // The two tail planes separate downward from the vertical fins and yaw outward.
                if (node.Name.StartsWith("Wreck_Horizontal_Tail_", StringComparison.Ordinal))
                    separation.y = -1.25f;
                else if (node.Name.StartsWith("Wreck_Vertical_Tail_", StringComparison.Ordinal))
                    separation.y = 1.35f;
                Vector3 incoming = fixture == null ? Vector3.zero : fixture.GetPointVelocity(section.position);
                body.velocity = Vector3.ClampMagnitude(incoming, 240f) + owner.transform.TransformDirection(separation);
                body.angularVelocity = owner.transform.TransformDirection(new Vector3(.09f, .07f, relative.x * .016f));

                if (node.Name == "Wreck_Centre" && NativeDebrisBody != null && NativeWreckMass != null)
                {
                    var nativeWreck = section.gameObject.AddComponent<Wreckage>();
                    NativeDebrisBody.SetValue(nativeWreck, body);
                    NativeWreckMass.SetValue(nativeWreck, body.mass);
                }
                else
                {
                    float timeout = NetworkSceneSingleton<MissionManager>.i.wrecksDecayTime;
                    if (timeout > 0f) Destroy(section.gameObject, timeout * 60f);
                }
            }

            foreach (var part in created) DebrisManager.RegisterDebris(part);
        }

        private static Bounds PartBounds(Transform section)
        {
            var renderers = section.GetComponentsInChildren<MeshFilter>();
            if (renderers.Length == 0) throw new InvalidOperationException(section.name + " has no debris mesh.");
            var bounds = new Bounds();
            bool first = true;
            foreach (var piece in renderers)
            {
                Bounds mesh = piece.sharedMesh.bounds;
                for (int corner = 0; corner < 8; corner++)
                {
                    var p = new Vector3((corner & 1) == 0 ? mesh.min.x : mesh.max.x,
                        (corner & 2) == 0 ? mesh.min.y : mesh.max.y, (corner & 4) == 0 ? mesh.min.z : mesh.max.z);
                    p = section.InverseTransformPoint(piece.transform.TransformPoint(p));
                    if (first) { bounds = new Bounds(p, Vector3.zero); first = false; }
                    else bounds.Encapsulate(p);
                }
            }
            return bounds;
        }
    }
}

