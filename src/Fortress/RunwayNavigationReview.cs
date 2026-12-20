using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private sealed class NavigationTrace
        {
            internal readonly List<float> RisingEdges = new List<float>();
            internal readonly List<float> PulseWidths = new List<float>();
            internal int Samples, PhaseMismatches;
            internal bool Lit, Idle;
            private bool? previous;
            private float rise = float.NaN;

            internal void Observe(float time, bool on, bool expected)
            {
                Samples++;
                if (on != expected) PhaseMismatches++;
                Lit |= on;
                Idle |= !on;
                if (previous.HasValue && previous.Value != on)
                {
                    if (on)
                    {
                        RisingEdges.Add(time);
                        rise = time;
                    }
                    else if (float.IsFinite(rise))
                    {
                        PulseWidths.Add(time - rise);
                        rise = float.NaN;
                    }
                }
                previous = on;
            }

            internal bool Matches(bool doubleFlash, float tolerance, bool rapidFlash)
            {
                if (!Lit || !Idle || Samples < 18 || PhaseMismatches > 1)
                    return false;
                // Validate the rapid pulse boundaries deterministically below. A
                // rendered frame can skip the brief dark interval of a double flash.
                if (rapidFlash) return PhaseMismatches == 0;
                if (RisingEdges.Count < 2 || PulseWidths.Count == 0) return false;
                float nominalWidth = doubleFlash ? .115f : .160f;
                if (PulseWidths.Any(width => Mathf.Abs(width - nominalWidth) > tolerance)) return false;
                int shortGaps = 0, longGaps = 0;
                const float shortTime = .235f;
                const float cycle = AirframeAnimator.FlashPeriod;
                for (int i = 1; i < RisingEdges.Count; i++)
                {
                    float interval = RisingEdges[i] - RisingEdges[i - 1];
                    if (doubleFlash && Mathf.Abs(interval - shortTime) <= tolerance) shortGaps++;
                    else if (Mathf.Abs(interval - (doubleFlash ? cycle-shortTime : cycle)) <= tolerance) longGaps++;
                    else return false;
                }
                return longGaps > 0 && (!doubleFlash || shortGaps > 0);
            }
        }

        private IEnumerator ReviewNavigationPhases(Aircraft fixture)
        {
            var lighting = AircraftRegistry.Model.Nodes.Where(node => node.Kind == 19).ToArray();
            var renderers = fixture.GetComponentsInChildren<Renderer>(true).ToLookup(item => item.name);
            var lenses = lighting.Select(node => renderers[node.Name].FirstOrDefault()).ToArray();
            yield return VerifyNavigationLights(lighting, lenses, _ => { }, requireWave: true);
        }

        private static int PhaseGroup(ModelAsset.Node node) =>
            Mathf.RoundToInt(node.Parameter * AirframeAnimator.NavigationPhaseGroups);

        private static bool VerifyRapidTiming()
        {
            const int groups = AirframeAnimator.NavigationPhaseGroups;
            const float period = 1.20f;
            if (!Mathf.Approximately(AirframeAnimator.RapidFlashPeriod, period)) return false;
            var boundaries = new[] { (.001f, true), (.064f, true), (.066f, false),
                                     (.119f, false), (.121f, true), (.184f, true), (.186f, false) };
            for (int slot = 0; slot < groups; slot++)
                foreach (var (elapsed, expected) in boundaries)
                    for (int group = 0; group < groups; group++)
                    {
                        float time = 2f * period + slot * (period / groups) + elapsed;
                        if (AirframeAnimator.NavigationFlashIsOn(time, false, true, group / (float)groups) !=
                            (group == slot && expected)) return false;
                    }
            return true;
        }

        private IEnumerator VerifyNavigationLights(ModelAsset.Node[] nodes, Renderer[] lenses, Action<bool> completed,
            bool requireWave = false)
        {
            var fixture = aircraft;
            var traces = nodes.Select(node => new NavigationTrace()).ToArray();
            var effectController = fixture.GetComponent<FortressNavigationEffects>();
            bool FixtureReady() => aircraft == fixture && (requireWave
                ? IsUnownedReviewAircraft(fixture) && !fixture.disabled : CanUseParkedFixture());
            const int bothSources = 3;
            int sourcesLit = 0, sourcesIdle = 0, sourceSamples = 0, sourcePhaseMismatches = 0;
            float maximumSourceOffset = 0f;
            int doubleCount = nodes.Count(node => node.Axis.x == 1f);
            int singleCount = nodes.Count(node => node.Axis.x == 0f && node.Axis.y == 0f);
            int rapidCount = nodes.Count(node => node.Axis.y > .5f);
            const int groups = AirframeAnimator.NavigationPhaseGroups;
            bool validPhases = nodes.All(node => PhaseGroup(node) >= 0 && PhaseGroup(node) < groups &&
                node.Parameter == PhaseGroup(node) / (float)groups && (node.Axis.y > .5f || node.Parameter == 0f));
            var positions = lenses.Select(lens => lens == null ? Vector3.zero :
                fixture.transform.InverseTransformPoint(lens.bounds.center)).ToArray();
            var activeRapid = Enumerable.Range(0, nodes.Length).Where(i => nodes[i].Axis.y > .5f).ToArray();
            var byPhase = activeRapid.GroupBy(i => PhaseGroup(nodes[i])).OrderBy(group => group.Key).ToArray();
            bool hasWave = byPhase.Length == groups && byPhase.Select(group => group.Key).SequenceEqual(Enumerable.Range(0, groups));
            var axialCentres = byPhase.Select(group => group.Average(i => positions[i].z)).ToArray();
            bool noseToTail = hasWave && axialCentres.Zip(axialCentres.Skip(1), (a, b) => a > b).All(ordered => ordered);
            const float mirrorTolerance = .16f;
            var mirrored = new List<(int Left, int Right)>();
            foreach (int index in activeRapid.Where(i => positions[i].x < -mirrorTolerance))
            {
                Vector3 p = positions[index];
                var mirror = new Vector3(-p.x, p.y, p.z);
                int partnerIndex = Array.FindIndex(activeRapid, i => Vector3.Distance(positions[i], mirror) < mirrorTolerance &&
                    nodes[index].Material == nodes[i].Material);
                if (partnerIndex < 0) continue;
                int partner = activeRapid[partnerIndex];
                if (positions[partner].x > mirrorTolerance &&
                    PhaseGroup(nodes[index]) == PhaseGroup(nodes[partner])) mirrored.Add((index, partner));
            }
            bool paired = mirrored.Count * 2 == activeRapid.Count(i => Mathf.Abs(positions[i].x) > mirrorTolerance) &&
                mirrored.Select(pair => pair.Right).Distinct().Count() == mirrored.Count;
            bool colors = activeRapid.Any(i => nodes[i].Material?.name == "Nav_Red") &&
                activeRapid.Any(i => nodes[i].Material?.name == "Nav_White");
            bool timing = VerifyRapidTiming();
            int rapidInner = nodes.Count(node => node.Axis.y > .5f &&
                (node.Name.StartsWith("TipLight_Fin_-1_WhiteLens_", StringComparison.Ordinal) ||
                 node.Name.StartsWith("TipLight_Fin_1_WhiteLens_", StringComparison.Ordinal)));
            int emission = Shader.PropertyToID("_EmissionColor");
            var properties = new MaterialPropertyBlock();
            var endOfFrame = new WaitForEndOfFrame();
            const float observation = 3.65f;
            float started = Time.time, lastSample = started, maxStep = 0f;
            float deadline = Time.realtimeSinceStartup + 10f;
            int frames = 0, pairMismatches = 0;
            var frameLights = new bool?[lenses.Length];
            while (FixtureReady() && Time.realtimeSinceStartup < deadline && Time.time - started < observation)
            {
                yield return endOfFrame;
                if (!FixtureReady()) break;
                float now = Time.time;
                if (now <= lastSample) continue;
                if (frames++ > 0) maxStep = Mathf.Max(maxStep, now - lastSample);
                lastSample = now;
                if (effectController != null && effectController.TryObserve(out int actualSources, out int expectedSources, out float offset))
                {
                    sourceSamples++;
                    sourcesLit |= actualSources;
                    sourcesIdle |= bothSources & ~actualSources;
                    maximumSourceOffset = Mathf.Max(maximumSourceOffset, offset);
                    if (actualSources != expectedSources) sourcePhaseMismatches++;
                }
                Array.Clear(frameLights, 0, frameLights.Length);
                for (int i = 0; i < lenses.Length; i++)
                {
                    var lens = lenses[i];
                    if (lens == null || !lens.enabled || !lens.gameObject.activeInHierarchy ||
                        lens.sharedMaterial == null || !lens.sharedMaterial.HasProperty(emission)) continue;
                    properties.Clear();
                    lens.GetPropertyBlock(properties);
                    float strength = properties.GetColor(emission).maxColorComponent;
                    float baseline = lens.sharedMaterial.GetColor(emission).maxColorComponent;
                    if (!float.IsFinite(strength) || !float.IsFinite(baseline) || strength <= 0f || baseline <= 0f || strength == baseline) continue;
                    bool doubleFlash = nodes[i].Axis.x == 1f;
                    bool on = strength > baseline;
                    frameLights[i] = on;
                    traces[i].Observe(now, on, AirframeAnimator.NavigationFlashIsOn(now, doubleFlash,
                        nodes[i].Axis.y > .5f, nodes[i].Parameter));
                }
                pairMismatches += mirrored.Count(pair => frameLights[pair.Left] != frameLights[pair.Right]);
            }
            float tolerance = Mathf.Clamp(maxStep * 1.35f + .013f, .038f, .095f);
            int validDouble = 0, validSingle = 0, validRapid = 0;
            var failed = new List<string>();
            for (int i = 0; i < traces.Length; i++)
            {
                bool doubleFlash = nodes[i].Axis.x == 1f;
                bool rapidFlash = nodes[i].Axis.y > .5f;
                if (traces[i].Matches(doubleFlash, tolerance, rapidFlash))
                {
                    if (rapidFlash) validRapid++;
                    else if (doubleFlash) validDouble++;
                    else validSingle++;
                }
                else failed.Add(nodes[i].Name);
            }
            int blinking = traces.Count(trace => trace.Lit && trace.Idle);
            Record("exterior_navigation_lights", $"lenses={lenses.Length};observed_pulse_and_idle={blinking};simulation_seconds={lastSample-started:F3}");
            bool pass = FixtureReady() && validPhases && rapidInner == 2 && timing &&
                validDouble == doubleCount && validSingle == singleCount && validRapid == rapidCount &&
                lastSample - started >= observation - .001f;
            bool wavePassed = pass && noseToTail && paired && colors && pairMismatches == 0;
            if (requireWave || hasWave)
                Record("navigation_phase_groups", $"{(wavePassed ? "PASS_FOUR_PHASE_MIRRORED_DOUBLE_STROBES" : "FAIL")};" +
                    $"groups={byPhase.Length};rapid_per_group={string.Join(",", byPhase.Select(group => group.Count()))};" +
                    $"aft_progression={noseToTail};red_and_white={colors};mirrored_pairs={mirrored.Count};all_paired={paired};" +
                    $"pair_mismatches={pairMismatches};deterministic_pulse_timing={timing};period_s={AirframeAnimator.RapidFlashPeriod:F3};" +
                    $"phase_step_s={AirframeAnimator.RapidFlashPeriod / groups:F3};" +
                    $"pulse_width_s={AirframeAnimator.RapidFlashDuration:F3};second_pulse_s={AirframeAnimator.RapidSecondFlashTime:F3}");
            if (requireWave) pass &= wavePassed;
            Record("navigation_double_flash", $"{(pass ? "PASS_SYNCHRONIZED_NAVIGATION_LIGHTS" : "FAIL: native emission cadence unverified")};" +
                $"observed_double={validDouble}/{doubleCount};observed_single={validSingle}/{singleCount};frames={frames};" +
                $"max_frame_s={maxStep:F3};interval_tolerance_s={tolerance:F3};phase_metadata={validPhases};" +
                $"phase_mismatches={traces.Sum(trace => trace.PhaseMismatches)};unverified_lenses={string.Join(",",failed)}");
            Record("tail_antenna_rapid_strobes", $"{(validRapid == rapidCount && rapidInner == 2 ? "PASS" : "FAIL")};" +
                $"observed={validRapid}/{rapidCount};inner_fin_lenses={rapidInner}");
            bool sourcesPassed = sourceSamples == frames && frames >= 18 && sourcesLit == bothSources &&
                sourcesIdle == bothSources && sourcePhaseMismatches <= 1;
            Record("native_navigation_sources", $"{(sourcesPassed ? "PASS_TWO_FIXED_MATCHED_NAV_LIGHT_SOURCES" : "FAIL")};" +
                $"source_lit_mask={sourcesLit};source_idle_mask={sourcesIdle};source_samples={sourceSamples}/{frames};" +
                $"phase_mismatches={sourcePhaseMismatches};maximum_lens_offset_m={maximumSourceOffset:F5}");
            completed(pass && sourcesPassed);
        }
    }
}
