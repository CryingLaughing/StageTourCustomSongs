using System;
using System.IO;
using System.Text.Json;
using StageTourCustomSongs;

Console.WriteLine(JsonSerializer.Serialize(LibraryMetadata.Read(args[0])));

namespace StageTourCustomSongs
{
    internal static partial class SongImporter
    {
        internal static string ReadLegacyText(string path)
        {
            Console.Error.WriteLine(Path.GetFileName(Path.GetDirectoryName(path)));
            return File.ReadAllText(path);
        }
    }
}
