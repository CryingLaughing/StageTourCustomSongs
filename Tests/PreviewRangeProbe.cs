using System;
using System.Text.Json.Nodes;
using StageTourCustomSongs;

internal static class PreviewRangeProbe
{
    private static void Main(string[] args)
    {
        if (args.Length != 0)
        {
            var package = SongImporter.PrepareImport(args[0], null, null, null).Package;
            var entry = JsonNode.Parse(package.Files["manifest.json"])["Songs"][package.Id];
            Console.WriteLine(entry.ToJsonString());
            return;
        }

        while (Console.ReadLine() is string line)
        {
            var entry = JsonNode.Parse(line).AsObject();
            long duration = entry["Song"]["SongLength"].GetValue<long>();
            SongImporter.NormalizePreview(entry, duration);
            var chart = entry["Chart"];
            int start = chart["PreviewStart"].GetValue<int>(), end = chart["PreviewEnd"].GetValue<int>();
            // A second refresh may receive CLR integers instead of parsed JSON numbers.
            chart["PreviewStart"] = (long)start;
            SongImporter.NormalizePreview(entry, duration);
            if (chart["PreviewStart"].GetValue<int>() != start || chart["PreviewEnd"].GetValue<int>() != end)
                throw new InvalidOperationException("The preview changed on refresh.");
            Console.WriteLine(entry.ToJsonString());
        }
    }
}
