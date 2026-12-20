using System;
using System.IO;
using System.Security.Cryptography;

namespace DFB.Fortress
{
    // All required Fortress content travels with the plug-in assembly.
    // Callers own the returned streams; no model/configuration extraction is needed.
    internal static class FortressEmbeddedAssets
    {
        internal const string ModelFile = "Fortress_model.dfb.gz";
        internal const string WreckFile = "Fortress_wreckage.dfb.gz";
        internal const string RackConfigurationFile = "CompositeWingRack.json";
        internal const string TakeoffMusicFile = "FortressTakeoff.ogg";
        internal const string LiveriesFile = "FortressLiveries.json";

        internal static Stream Open(string filename)
        {
            string resource = filename switch
            {
                ModelFile => "DFB.Fortress.Assets.Model",
                WreckFile => "DFB.Fortress.Assets.Wreckage",
                RackConfigurationFile => "DFB.Fortress.Assets.RackConfiguration",
                TakeoffMusicFile => "DFB.Fortress.Assets.TakeoffMusic",
                LiveriesFile => "DFB.Fortress.Assets.Liveries",
                _ => throw new ArgumentException("Unknown embedded Fortress asset.", nameof(filename))
            };
            return typeof(FortressEmbeddedAssets).Assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidDataException("Missing embedded Fortress resource " + resource);
        }

        internal static string Digest(string filename)
        {
            using var stream = Open(filename);
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }
    }
}
