using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SW.Serverless.Runtimes
{
    /// <summary>A shared framework installed on this host, as <c>dotnet --list-runtimes</c> names it.</summary>
    public sealed record DotnetFramework(string Name, string Version);

    /// <summary>A shared framework an adapter's runtimeconfig.json asks for.</summary>
    internal sealed record FrameworkRequirement(string Name, string Version, string RollForward);

    /// <summary>
    /// Whether a framework-dependent .NET adapter can start on the frameworks installed here,
    /// decided the way the .NET host decides it, so that a mismatch is refused with a message
    /// naming both versions instead of surfacing as the host's "framework not found" on stderr.
    /// </summary>
    internal static class DotnetFrameworks
    {
        /// <summary>The .NET host's default: roll forward to a later minor (and patch) of the same major.</summary>
        public const string DefaultRollForward = "Minor";

        static readonly Regex ListLine = new(@"^\s*(\S+)\s+(\d+\.\d+\.\d+\S*)", RegexOptions.Multiline);

        static readonly JsonDocumentOptions Lenient = new()
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        /// <summary>Reads <c>dotnet --list-runtimes</c>: "Microsoft.NETCore.App 8.0.12 [/usr/share/dotnet/shared/…]" per line.</summary>
        public static IReadOnlyList<DotnetFramework> ParseListRuntimes(string output) =>
            ListLine.Matches(output ?? "")
                .Select(m => new DotnetFramework(m.Groups[1].Value, m.Groups[2].Value))
                .ToList();

        /// <summary>The runtimeconfig.json beside an entry assembly: x.dll → x.runtimeconfig.json.</summary>
        public static string RuntimeConfigPathFor(string entryPath) =>
            Path.Combine(Path.GetDirectoryName(entryPath) ?? "",
                Path.GetFileNameWithoutExtension(entryPath) + ".runtimeconfig.json");

        /// <summary>
        /// The frameworks a runtimeconfig.json asks for. Empty for a self-contained app
        /// (<c>includedFrameworks</c>), which carries its own runtime and needs none installed.
        /// </summary>
        public static IReadOnlyList<FrameworkRequirement> ParseRuntimeConfig(string json)
        {
            using var document = JsonDocument.Parse(json, Lenient);
            if (!document.RootElement.TryGetProperty("runtimeOptions", out var options) ||
                options.ValueKind != JsonValueKind.Object)
                return Array.Empty<FrameworkRequirement>();

            var shared = RollForwardOf(options) ?? DefaultRollForward;

            var frameworks = new List<JsonElement>();
            if (options.TryGetProperty("framework", out var single) && single.ValueKind == JsonValueKind.Object)
                frameworks.Add(single);
            if (options.TryGetProperty("frameworks", out var many) && many.ValueKind == JsonValueKind.Array)
                frameworks.AddRange(many.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.Object));

            return frameworks
                .Select(f => new FrameworkRequirement(
                    StringOf(f, "name"),
                    StringOf(f, "version"),
                    RollForwardOf(f) ?? shared))
                .Where(r => !string.IsNullOrWhiteSpace(r.Name) && !string.IsNullOrWhiteSpace(r.Version))
                .ToList();
        }

        /// <summary>
        /// Null when every framework <paramref name="required"/> has one installed that the .NET
        /// host would pick; otherwise why not, worded for whoever has to rebuild the adapter.
        /// <paramref name="rollForwardOverride"/> is <c>DOTNET_ROLL_FORWARD</c> where it is set:
        /// either policy finding a framework is enough, so this never refuses an adapter the
        /// .NET host would have started.
        /// </summary>
        public static string Mismatch(string adapterId, IEnumerable<FrameworkRequirement> required,
            IReadOnlyList<DotnetFramework> installed, string rollForwardOverride = null)
        {
            foreach (var requirement in required)
            {
                var sameName = installed
                    .Where(f => string.Equals(f.Name, requirement.Name, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (sameName.Any(f => Fits(requirement.Version, f.Version, requirement.RollForward)) ||
                    (!string.IsNullOrWhiteSpace(rollForwardOverride) &&
                     sameName.Any(f => Fits(requirement.Version, f.Version, rollForwardOverride))))
                    continue;

                var policy = string.Equals(requirement.RollForward, DefaultRollForward, StringComparison.OrdinalIgnoreCase)
                    ? ""
                    : $" (rollForward: {requirement.RollForward})";
                var here = sameName.Count == 0
                    ? $"this host has no {requirement.Name} installed"
                    : $"this host has {string.Join(", ", sameName.Select(f => f.Version))}";
                return $"Adapter '{adapterId}' was built for {requirement.Name} {Short(requirement.Version)}{policy}; " +
                       $"{here}. Rebuild it for a version installed here.";
            }
            return null;
        }

        /// <summary>Whether the .NET host would run a request for <paramref name="requested"/> on <paramref name="candidate"/>.</summary>
        public static bool Fits(string requested, string candidate, string rollForward)
        {
            if (!TryParse(requested, out var want) || !TryParse(candidate, out var have)) return false;
            if (Compare(have, want) < 0) return false;

            return (rollForward ?? DefaultRollForward).Trim().ToLowerInvariant() switch
            {
                "disable" => Compare(have, want) == 0,
                "latestpatch" => have.Number.Major == want.Number.Major && have.Number.Minor == want.Number.Minor,
                "major" or "latestmajor" => true,
                // Minor, LatestMinor, and anything this version of the check doesn't know, which
                // the .NET host would reject before falling back to its default.
                _ => have.Number.Major == want.Number.Major,
            };
        }

        static string RollForwardOf(JsonElement element)
        {
            var named = StringOf(element, "rollForward");
            if (!string.IsNullOrWhiteSpace(named)) return named;

            // The setting rollForward replaced (.NET Core 2.x–3.0): 0 patch only, 1 minor, 2 major.
            if (element.TryGetProperty("rollForwardOnNoCandidateFx", out var legacy) &&
                legacy.ValueKind == JsonValueKind.Number && legacy.TryGetInt32(out var level))
                return level switch { 0 => "LatestPatch", 2 => "Major", _ => "Minor" };
            return null;
        }

        static string StringOf(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        readonly record struct FrameworkVersion(Version Number, string Prerelease);

        static bool TryParse(string text, out FrameworkVersion version)
        {
            version = default;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var dash = text.IndexOf('-');
            var numbers = (dash < 0 ? text : text[..dash]).Split('.');
            while (numbers.Length < 3) numbers = numbers.Append("0").ToArray();
            if (!Version.TryParse(string.Join('.', numbers.Take(3)), out var number)) return false;
            version = new FrameworkVersion(number, dash < 0 ? null : text[(dash + 1)..]);
            return true;
        }

        // A release sorts after every prerelease of the same number: 8.0.0-rc.1 < 8.0.0.
        static int Compare(FrameworkVersion a, FrameworkVersion b)
        {
            var byNumber = a.Number.CompareTo(b.Number);
            if (byNumber != 0) return byNumber;
            if (a.Prerelease == null) return b.Prerelease == null ? 0 : 1;
            if (b.Prerelease == null) return -1;
            return string.CompareOrdinal(a.Prerelease, b.Prerelease);
        }

        // "8.0.0" reads as "8.0": what the adapter was built for, not a patch it happened to name.
        static string Short(string version) =>
            TryParse(version, out var v) && v.Prerelease == null && v.Number.Build == 0
                ? $"{v.Number.Major}.{v.Number.Minor}"
                : version;
    }
}
