using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    internal sealed class NativeEcmEnergyReview : IDisposable
    {
        private const string InfinitePowerOwner = "com.WI.nopowerconsumption";
        private static readonly MethodInfo PowerTick = AccessTools.DeclaredMethod(typeof(PowerSupply), "FixedUpdate");
        private static readonly FieldInfo Charge = AccessTools.DeclaredField(typeof(PowerSupply), "charge");
        private static readonly MethodInfo BeforeRefill = AccessTools.DeclaredMethod(typeof(NativeEcmEnergyReview), nameof(CaptureCharge));
        private static readonly MethodInfo AfterRefill = AccessTools.DeclaredMethod(typeof(NativeEcmEnergyReview), nameof(RestoreCharge));
        private static NativeEcmEnergyReview active;
        private readonly Aircraft fixture;
        private readonly PowerSupply supply;
        private Harmony harmony;
        private float nativeCharge = float.NaN;

        internal bool ExternalRefillInstalled { get; }
        internal int DiscardedRefills { get; private set; }
        internal bool Cleaned { get; private set; }
        internal string ExternalOwner => ExternalRefillInstalled ? InfinitePowerOwner : "none";

        internal NativeEcmEnergyReview(Aircraft fixture, PowerSupply supply)
        {
            this.fixture = fixture;
            this.supply = supply;
            var overrides = Harmony.GetPatchInfo(PowerTick)?.Postfixes.Where(patch => patch.owner == InfinitePowerOwner).ToArray();
            if (overrides == null || overrides.Length == 0) return;
            if (overrides.Length != 1 || overrides[0].PatchMethod.DeclaringType?.FullName != "PowerSupplyFixedUpdatePatch" ||
                overrides[0].PatchMethod.Name != "Postfix" || Charge?.FieldType != typeof(float) || active != null || !IsFixture(supply))
                throw new InvalidOperationException("The installed infinite-power refill could not be isolated on the disposable aircraft.");

            ExternalRefillInstalled = true;
            harmony = new Harmony("local.dfb.fortress.ecm-review");
            active = this;
            try
            {
                harmony.Patch(PowerTick, postfix: new HarmonyMethod(BeforeRefill) { before = new[] { InfinitePowerOwner } });
                harmony.Patch(PowerTick, postfix: new HarmonyMethod(AfterRefill) { after = new[] { InfinitePowerOwner } });
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private bool IsFixture(PowerSupply candidate) => candidate == supply && fixture != null && !fixture.disabled &&
            fixture.IsServer && fixture.LocalSim && fixture.Player == null && fixture.definition == AircraftRegistry.Definition;

        private static void CaptureCharge(PowerSupply __instance)
        {
            var scope = active;
            if (scope != null && scope.IsFixture(__instance)) scope.nativeCharge = __instance.GetChargeKJ();
        }

        private static void RestoreCharge(PowerSupply __instance)
        {
            var scope = active;
            if (scope == null || !scope.IsFixture(__instance) || !float.IsFinite(scope.nativeCharge)) return;
            float current = __instance.GetChargeKJ();
            if (current > scope.nativeCharge && (Mathf.Approximately(current, FortressWingJammer.BaseCapacity(__instance)) ||
                Mathf.Approximately(current, FortressWingJammer.Capacity(__instance))))
            {
                Charge.SetValue(__instance, scope.nativeCharge);
                scope.DiscardedRefills++;
            }
            scope.nativeCharge = float.NaN;
        }

        public void Dispose()
        {
            if (harmony != null)
            {
                active = null;
                harmony.Unpatch(PowerTick, BeforeRefill);
                harmony.Unpatch(PowerTick, AfterRefill);
                harmony = null;
            }
            Cleaned = !(Harmony.GetPatchInfo(PowerTick)?.Postfixes.Any(patch => patch.PatchMethod == BeforeRefill ||
                patch.PatchMethod == AfterRefill) ?? false);
        }
    }
}
