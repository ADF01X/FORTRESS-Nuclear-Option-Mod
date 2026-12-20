using System;
using System.Collections.Generic;
using System.Linq;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private void ReviewNativeLiveries(Aircraft parked)
        {
            var target = parked.GetComponent<FortressLiveries>();
            var template = AircraftRegistry.Definition.unitPrefab.GetComponent<FortressLiveries>();
            if (!IsUnownedReviewAircraft(parked) || parked.disabled || target == null || template == null)
            {
                Record("native_liveries", "FAIL;unowned visual fixture unavailable");
                return;
            }

            var options = new List<(LiveryKey key, string label)>();
            LoadoutSelector.GetLiveryOptions(options, parked.definition, parked.NetworkHQ?.faction?.factionName,
                allowFactionLivery: false);
            var builtIn = options.Where(option => option.key.Type == LiveryKey.KeyType.Builtin).ToArray();
            var titles = FortressLiveries.AvailableTitles();
            var indices = FortressLiveries.AvailableIndices();
            var retired = Enumerable.Range(0, parked.GetAircraftParameters().liveries.Count).Except(indices).ToArray();
            bool valid = builtIn.Select(option => option.label).SequenceEqual(titles) &&
                builtIn.Select(option => option.key.Index).SequenceEqual(indices);
            var previous = parked.NetworkLiveryKey;
            var changedBatches = new List<int>();
            var patternBatches = new List<int>();
            var fallbackPaint = new List<int>();
            try
            {
                foreach (var (key, _) in builtIn.Concat(builtIn.Take(1)))
                {
                    key.Save(out var type, out var index, out var name);
                    var saved = new LiveryKey(type, index, name);
                    parked.SetLiveryKey(saved, loadIfUnspawned: true);
                    valid &= parked.NetworkLiveryKey.Equals(key) && saved.Equals(key) && template.VerifyPaint(indices[0], out _);
                    bool materialMatches = target.VerifyPaint(index, out int changed, out int patterned);
                    valid &= materialMatches && changed > 0;
                    valid &= FortressLiveries.HasPattern(index) ? patterned > 0 : patterned == 0;
                    changedBatches.Add(changed);
                    patternBatches.Add(patterned);
                }
                var painted = builtIn.LastOrDefault().key;
                foreach (int index in retired)
                {
                    parked.SetLiveryKey(painted, loadIfUnspawned: true);
                    bool startedPainted = target.VerifyPaint(painted.Index, out int before) && before > 0;
                    var saved = new LiveryKey(LiveryKey.KeyType.Builtin, index, "");
                    parked.SetLiveryKey(saved, loadIfUnspawned: true);
                    if (startedPainted && target.VerifyPaint(indices[0], out int recolored, out int textured) &&
                        recolored > 0 && (textured > 0) == FortressLiveries.HasPattern(indices[0]))
                        fallbackPaint.Add(index);
                }
            }
            finally
            {
                parked.SetLiveryKey(previous, loadIfUnspawned: true);
            }
            valid &= parked.NetworkLiveryKey.Equals(previous) && fallbackPaint.SequenceEqual(retired);
            Record("native_liveries", $"{(valid ? "PASS_NATIVE_OPTIONS_AND_PAINT_ISOLATION" : "FAIL")};" +
                $"options={string.Join("/", builtIn.Select(option => option.label))};" +
                $"indices={string.Join(",", builtIn.Select(option => option.key.Index))};" +
                $"retired_to_default={string.Join(",", fallbackPaint)};" +
                $"changed_batches={string.Join(",", changedBatches)};" +
                $"atlas_batches={string.Join(",", patternBatches)};" +
                $"restored={parked.NetworkLiveryKey.Equals(previous)}");
        }

        private void ApplyReviewLivery(Aircraft local)
        {
            var args = Environment.GetCommandLineArgs();
            int previewArgument = Array.IndexOf(args, "-fortress-preview-livery");
            if (previewArgument < 0 || previewArgument + 1 >= args.Length) return;
            string title = args[previewArgument + 1];
            var options = new List<(LiveryKey key, string label)>();
            LoadoutSelector.GetLiveryOptions(options, local.definition, local.NetworkHQ?.faction?.factionName,
                allowFactionLivery: false);
            var selected = options.FirstOrDefault(option => option.key.Type == LiveryKey.KeyType.Builtin && option.label == title);
            if (selected.label == null || !local.TryGetComponent<FortressLiveries>(out var target))
            {
                Record("native_livery_preview", $"FAIL;livery unavailable on player aircraft;name={title}");
                return;
            }
            local.SetLiveryKey(selected.key, loadIfUnspawned: true);
            bool selectedPaint = local.NetworkLiveryKey.Equals(selected.key) &&
                target.VerifyPaint(selected.key.Index, out _, out _);
            Record("native_livery_preview", $"{(selectedPaint ? "PASS" : "FAIL")};livery={title}");
        }
    }
}
