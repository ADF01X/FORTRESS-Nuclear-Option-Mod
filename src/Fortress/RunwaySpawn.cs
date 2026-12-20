using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using NuclearOption.SceneLoading;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class RunwaySpawn
    {
        internal struct Plan
        {
            internal Airbase Airbase; internal Airbase.Runway Runway; internal bool Reverse;
            internal GlobalPosition Position; internal Quaternion Rotation;
            internal float MinimumInitialTyreGap, MaximumInitialTyreGap;
            internal float StartOffsetMeters;
        }
        internal static bool Ours(AircraftDefinition d)=>d!=null && d.jsonKey==AircraftRegistry.Key;
        internal static bool TryPlan(Airbase airbase,bool checkFree,out Plan plan)
        {
            plan=default;
            if (GameManager.gameState == GameState.Multiplayer || GameManager.gameState == GameState.ServerWaiting) return false;
            if(airbase==null || airbase.disabled || airbase.CurrentHQ==null || airbase.runways==null ||
                airbase.CurrentHQ.restrictedAircraft.Contains(AircraftRegistry.Key))return false;
            foreach(var runway in airbase.runways.Where(r=>r!=null && r.Takeoff && r.Start!=null && r.End!=null && r.Length>=1000 && r.GetWidth()>=28).OrderByDescending(r=>r.Length))
            {
                var direction=runway.GetDirection(false).normalized;
                if(Mathf.Abs(direction.y)>.07f)continue;
                bool preferredReverse=false;
                var level=NetworkSceneSingleton<LevelInfo>.i;
                if(runway.Reversable && level!=null)
                    preferredReverse=Vector3.Dot(level.GetWind(runway.Start.GlobalPosition()),direction)>0;
                if(checkFree && (runway.occupied || !runway.IsAvailableForTakeoff(null)))continue;
                var directions=runway.Reversable ? new[]{preferredReverse,!preferredReverse} : new[]{false};
                foreach(bool reverse in directions)
                foreach(float offset in new[]{35f,55f,85f,120f,180f})
                {
                    // Preserve at least 900 m for the demonstrated full-fuel takeoff roll.
                    if(runway.Length-offset<900f)continue;
                    direction=runway.GetDirection(reverse).normalized;
                    var centre=(reverse?runway.End:runway.Start).position+direction*offset;
                    if(!FitRunwayPose(centre,direction,out var position,out var rotation,out var surfaces,out var minGap,out var maxGap))continue;
                    if(checkFree)
                    {
                        var upper=Physics.OverlapBox(position+Vector3.up*2,new Vector3(52,5.5f,26),rotation,~(int)PhysicsLayers.ExclusionZonesMask,QueryTriggerInteraction.Ignore);
                        if(upper.Any(c=>c!=null && !(c is TerrainCollider) && !surfaces.Contains(c) && c.bounds.max.y>position.y-3.75f))continue;
                        var lower=Physics.OverlapBox(position-Vector3.up*3.8f,new Vector3(9,1.9f,5),rotation,~(int)PhysicsLayers.ExclusionZonesMask,QueryTriggerInteraction.Ignore);
                        if(lower.Any(c=>c!=null && !(c is TerrainCollider) && !surfaces.Contains(c) && c.bounds.max.y>position.y-5.80f))continue;
                    }
                    plan=new Plan{Airbase=airbase,Runway=runway,Reverse=reverse,Position=position.ToGlobalPosition(),Rotation=rotation,
                        MinimumInitialTyreGap=minGap,MaximumInitialTyreGap=maxGap,StartOffsetMeters=offset};return true;
                }
            }
            return false;
        }

        private static bool ScanPavement(Vector3 position, out RaycastHit hit) => Physics.Raycast(position + Vector3.up * 20f,
            Vector3.down, out hit, 90f, (int)PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore);

        private static bool FitRunwayPose(Vector3 centre, Vector3 direction, out Vector3 position, out Quaternion rotation,
            out HashSet<Collider> support, out float minGap, out float maxGap)
        {
            support = new HashSet<Collider>();
            minGap = maxGap = 0f;
            position = centre;
            rotation = Quaternion.LookRotation(Vector3.ProjectOnPlane(direction, Vector3.up), Vector3.up);
            if (!Physics.Raycast(centre + Vector3.up * 100f, Vector3.down, out var centralHit, 250f,
                (int)PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore)) return false;
            var feet = NativeLandingGear.UnloadedTyreBottoms;
            float neutralHeight = feet.Length == 3 ? -feet.Min(foot => foot.y) + .11f : 6.25f;
            position = centralHit.point + Vector3.up * neutralHeight;
            support.Add(centralHit.collider);
            if (feet.Length != 3) return true;

            var contacts = new Vector3[3];
            for (int i = 0; i < feet.Length; i++)
            {
                if (!ScanPavement(position + rotation * feet[i], out var sample)) return false;
                contacts[i] = sample.point;
                support.Add(sample.collider);
            }

            var up = Vector3.Cross(contacts[1] - contacts[0], contacts[2] - contacts[0]).normalized;
            if (up.y < 0f) up = -up;
            if (up.y < .989f || centralHit.normal.y < .96f ||
                Mathf.Abs(Vector3.Dot(centralHit.point - contacts[0], up)) > .42f) return false;
            rotation = Quaternion.LookRotation(Vector3.ProjectOnPlane(direction, up), up);
            minGap = float.PositiveInfinity;
            maxGap = float.NegativeInfinity;
            foreach (var foot in feet)
            {
                var point = position + rotation * foot;
                if (!ScanPavement(point, out var sample) || Vector3.Dot(sample.normal, up) < .97f) return false;
                support.Add(sample.collider);
                float gap = point.y - sample.point.y;
                minGap = Mathf.Min(minGap, gap);
                maxGap = Mathf.Max(maxGap, gap);
            }

            // Keep all tyres close to the pavement without spawning them compressed into it.
            float heightCorrection = .11f - minGap;
            if (heightCorrection < -.55f || heightCorrection > .85f || maxGap - minGap > .48f) return false;
            position.y += heightCorrection;
            minGap += heightCorrection;
            maxGap += heightCorrection;
            return true;
        }
        internal static void Available(Airbase __instance,List<AircraftDefinition> __result)
        {
            var d=AircraftRegistry.Definition;
            if(d!=null && TryPlan(__instance,false,out _) && !__result.Contains(d))__result.Add(d);
        }
        internal static void AnyAvailable(Airbase __instance,ref bool __result)
        { if(!__result && AircraftRegistry.Definition!=null && TryPlan(__instance,true,out _))__result=true; }
        internal static bool CanSpawn(Airbase __instance,AircraftDefinition definition,ref bool __result)
        {
            if(!Ours(definition))return true;
            __result=TryPlan(__instance,true,out _);return false;
        }
        internal static bool Spawn(Airbase __instance,Player player,AircraftDefinition definition,LiveryKey livery,Loadout loadout,float fuelLevel,ref Airbase.TrySpawnResult __result)
        {
            if(!Ours(definition))return true;
            __result=default;
            if(!__instance.IsServer || !float.IsFinite(fuelLevel) || fuelLevel<0 || fuelLevel>1 || !TryPlan(__instance,true,out var plan))return false;
            if(player!=null && (player.HQ!=__instance.CurrentHQ || !player.OwnsAirframe(definition,true)))return false;
            var aircraft=SpawnPlanned(plan,player,definition,livery,loadout,fuelLevel);
            if(aircraft==null)return false;
            // Preserve the same ownership/supply accounting as the native Hangar path.
            if(player!=null)player.FlyOwnedAirframe(definition);else __instance.CurrentHQ.AddSupplyUnit(definition,-1);
            __result=new Airbase.TrySpawnResult(true,null,false);return false;
        }
        internal static Aircraft SpawnPlanned(Plan plan,Player player,AircraftDefinition definition,LiveryKey livery,Loadout loadout,float fuel)
        {
            var aircraft=NetworkSceneSingleton<Spawner>.i.SpawnAircraft(player,definition.unitPrefab,loadout,fuel,livery,
                plan.Position,plan.Rotation,Vector3.zero,null,plan.Airbase.CurrentHQ,null,1f,.5f);
            if(loadout==null)aircraft.Networkloadout=aircraft.weaponManager.SelectAIAircraftWeapons(plan.Airbase);
            aircraft.gearState=LandingGear.GearState.Uninitialized;aircraft.SetGear(true);
            plan.Runway.SetUsageDirection(plan.Reverse);plan.Runway.QueueTakeoff(aircraft);
            plan.Airbase.CmdRegisterUsage(aircraft,true,null);
            aircraft.gameObject.AddComponent<FortressRunwayReservation>().Configure(aircraft,plan.Airbase,plan.Runway);
            aircraft.gameObject.AddComponent<FortressSpawnMonitor>().Configure(aircraft);
            Plugin.Log.LogInfo($"Fortress runway spawn: {plan.Runway.GetName(plan.Reverse)};position={plan.Position};zero velocity;gear extended;no hangar;" +
                $"initial_tyre_gap_m={plan.MinimumInitialTyreGap:F3}..{plan.MaximumInitialTyreGap:F3};start_offset_m={plan.StartOffsetMeters:F0};up={plan.Rotation * Vector3.up}");
            return aircraft;
        }
    }
    public sealed class FortressRunwayReservation:MonoBehaviour
    {
        [SerializeField] private Aircraft aircraft;
        private Airbase airbase;private Airbase.Runway runway;private bool released;
        internal void Configure(Aircraft owner,Airbase source,Airbase.Runway strip){aircraft=owner;airbase=source;runway=strip;}
        private void Update()
        {
            if(released || runway==null)return;
            if(aircraft==null || aircraft.disabled || !runway.AircraftOnRunway(aircraft))Release();
        }
        private void Release()
        {
            if(released)return;released=true;runway?.DequeueTakeoff(aircraft);
            if(airbase!=null && aircraft!=null && airbase.IsServer)airbase.CmdRegisterUsage(aircraft,false,null);
        }
        private void OnDestroy(){Release();}
    }
}
