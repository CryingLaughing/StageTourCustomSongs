using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace StageTourCustomSongs;

// Only a manual scan compares source charts, stems and covers. A group is
// usable while its imported files still match the scanner's snapshot.
internal static class IdenticalSongs
{
    private sealed record Member(string Id, string Manifest, string Chart, string Audio);
    private sealed record Index(int Version, Member[][] Groups);

    internal static List<string[]> Read(string dataRoot, Func<string, string> chartPath, Action<string> warn)
    {
        var groups = new List<string[]>();
        var path = Path.Combine(dataRoot, "Identical Songs.json");
        if (!File.Exists(path))
            return groups;
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > 8 * 1024 * 1024)
                throw new InvalidDataException("The identical song index is too large.");
            var index = JsonSerializer.Deserialize<Index>(file,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            if (index is not { Version: 1, Groups: not null })
                throw new InvalidDataException("Unsupported identical song index.");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in index.Groups)
            {
                if (group is not { Length: >= 2 }) continue;
                var ids = new List<string>();
                foreach (var member in group)
                {
                    if (string.IsNullOrEmpty(member?.Id) || !seen.Add(member.Id))
                        throw new InvalidDataException("Missing or repeated identical song ID.");
                    // Never turn an ID in a sidecar into a file path. Use the
                    // already-discovered package, which also excludes stock.
                    if (member.Chart == group[0].Chart && chartPath(member.Id) is { } chart && Matches(chart, member))
                        ids.Add(member.Id);
                }
                if (ids.Count < 2) continue;
                ids.Sort(StringComparer.Ordinal);
                groups.Add(ids.ToArray());
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            groups.Clear();
            warn($"Showing all custom songs: {error.Message}");
        }
        return groups;
    }

    private static bool Matches(string chart, Member member)
    {
        try
        {
            var folder = Path.GetDirectoryName(chart);
            return MatchesFile(chart, member.Chart)
                && MatchesFile(Path.Combine(folder, "manifest.json"), member.Manifest)
                && MatchesFile(Path.Combine(folder, "audio.sources.json"), member.Audio);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool MatchesFile(string path, string expected)
    {
        if (expected?.Length != 64) return false;
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return string.Equals(Convert.ToHexString(sha.ComputeHash(stream)), expected, StringComparison.OrdinalIgnoreCase);
    }
}
