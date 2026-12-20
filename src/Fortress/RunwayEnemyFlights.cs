using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using NuclearOption.Networking;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private const string EnemyFlightsArgument = "-fortress-review-enemy-flights";
        private static readonly bool enemyFlightsRequested = Environment.GetCommandLineArgs().Contains(EnemyFlightsArgument);

        private IEnumerator SpawnPreviewEnemyFlights(Aircraft playerAircraft)
        {
            if (!IsPilotReviewScene() || playerAircraft == null || playerAircraft.Player == null) yield break;

            var hostile = FactionRegistry.HqFromName("Primeva");
            var hostileBase = FindObjectsOfType<Airbase>().FirstOrDefault(baseSite => baseSite.CurrentHQ == hostile && !baseSite.disabled);
            if (hostile == null || hostile == playerAircraft.NetworkHQ || hostileBase == null)
            {
                Record("preview_enemy_flights", "FAIL: opposing faction or airbase unavailable");
                yield break;
            }

            var stocks = new[] { "Fighter1", "Multirole1", "SmallFighter1" }.Select(key =>
                Encyclopedia.i.aircraft.FirstOrDefault(definition => definition.jsonKey == key && definition.unitPrefab != null)).ToArray();
            if (stocks.Any(definition => definition == null))
            {
                Record("preview_enemy_flights", "FAIL: stock aircraft unavailable");
                yield break;
            }

            var patrolHook = new Harmony("local.dfb.fortress.offline-patrol");
            var closest = AccessTools.Method(typeof(MissionPosition), nameof(MissionPosition.TryGetClosestPosition),
                new[] { typeof(Unit), typeof(GlobalPosition).MakeByRefType() });
            patrolHook.Patch(closest, postfix: new HarmonyMethod(typeof(RunwayProbe), nameof(UsePreviewPatrolPosition)));

            var towardEnemy = Vector3.ProjectOnPlane(hostileBase.center.position - plan.Position.ToLocalPosition(), Vector3.up).normalized;
            var lateral = Vector3.Cross(Vector3.up, towardEnemy);
            var spawned = new List<Aircraft>(12);
            for (int flight = 0; flight < stocks.Length; flight++)
            {
                float altitude = 3300f + flight * 800f;
                var center = plan.Position + towardEnemy * (31000f + flight * 4800f) + lateral * ((flight - 1) * 6100f);
                center.y = altitude;
                for (int position = 0; position < 4; position++)
                {
                    var route = new GlobalPosition[4];
                    var lane = lateral * ((position - 1.5f) * 460f);
                    route[0] = center + towardEnemy * 2300f + lane;
                    route[1] = center + lateral * 3200f + lane;
                    route[2] = center - towardEnemy * 2300f + lane;
                    route[3] = center - lateral * 3200f + lane;
                    var heading = (route[1] - route[0]).normalized;
                    var start = route[0] - heading * (position * 330f);
                    var name = $"FORTRESS preview enemy {flight + 1}-{position + 1}";
                    var enemy = Spawner.i.SpawnAircraft(null, stocks[flight].unitPrefab, null, .85f, default, start,
                        Quaternion.LookRotation(heading), heading * 170f, null, hostile, name, .45f, .65f);
                    if (enemy == null) continue;
                    enemy.gameObject.AddComponent<FortressPreviewPatrol>().SetRoute(route);
                    spawned.Add(enemy);
                }
                yield return null;
            }

            // Let the stock AI pilots initialize before reporting the handoff as ready.
            yield return new WaitForSecondsRealtime(1f);
            int airborneAi = spawned.Count(enemy => enemy != null && !enemy.disabled && enemy.NetworkHQ == hostile &&
                enemy.pilots?.FirstOrDefault()?.currentState is AIPilotCombatModes && enemy.radarAlt > 1000f);
            Record("preview_enemy_flights", $"{(airborneAi == 12 ? "PASS" : "PARTIAL")};flights=3;spawned={spawned.Count};airborne_ai={airborneAi};" +
                $"types={string.Join(",", stocks.Select(definition => definition.unitName))};initial_patrol_ranges_km=31,36,41");
        }

        private static void UsePreviewPatrolPosition(Unit unit, ref GlobalPosition destination, ref bool __result)
        {
            if (__result || unit == null || !unit.TryGetComponent<FortressPreviewPatrol>(out var patrol)) return;
            destination = patrol.NextPosition(unit.GlobalPosition());
            __result = true;
        }
    }

    public sealed class FortressPreviewPatrol : MonoBehaviour
    {
        private GlobalPosition[] waypoints;
        private int next = 1;

        internal void SetRoute(GlobalPosition[] route) => waypoints = route;

        internal GlobalPosition NextPosition(GlobalPosition from)
        {
            var offset = waypoints[next] - from;
            if (new Vector2(offset.x, offset.z).sqrMagnitude < 1200f * 1200f)
                next = (next + 1) % waypoints.Length;
            return waypoints[next];
        }
    }
}
