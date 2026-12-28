using System;
using System.IO;
using BepInEx.Logging;
using RebirthCommon.Info;
using StageTourCustomSongs;

var root = args[0];
var log = new ManualLogSource();
var solo = new PersonalBestStore(root, log);
var judgements = new PersonalBestStore(root, log, GameplayMode.Judgements);
var lead = Instrument.FiveFretGuitar;
var band = Instrument.Band;
var expert = Difficulty.Expert;
solo.Record("song", "lead", lead, expert, new PersonalBest(1800, 4, false));
judgements.Record("song", "lead", lead, expert, new PersonalBest(2100, 0, true, 0.97f));
var soloFile = Path.Combine(root, "Local Personal Bests.json");
var original = File.ReadAllText(soloFile);
var two = new PersonalBestStore(root, log, band: true);
var three = new PersonalBestStore(root, log, band: true);
two.Record("song", "full", band, null, new PersonalBest(3600, 5, true));
three.Record("song", "full", band, null, new PersonalBest(4400, 4, false));
var four = new PersonalBestStore(root, log, band: true);
four.Record("song", "full", band, null, new PersonalBest(3900, 5, false));
four.Record("song", "full", band, expert, new PersonalBest(5000, 5, false));
four.Record("song", "full", band, null, new PersonalBest(6000, float.NaN, false));
var loaded = new PersonalBestStore(root, log, band: true);
if (!loaded.TryGet("song", "full", band, null, out var best) || best != new PersonalBest(4400, 4, true)
    || loaded.TryGet("song", "edited", band, null, out _) || loaded.TryGet("other", "full", band, null, out _)
    || loaded.TryGet("song", "full", band, expert, out _) || loaded.TryGet("song", "lead", lead, expert, out _))
    throw new Exception("Band record merge or isolation failed.");
if (File.ReadAllText(soloFile) != original
    || !new PersonalBestStore(root, log).TryGet("song", "lead", lead, expert, out var single)
    || single != new PersonalBest(1800, 4, false)
    || !new PersonalBestStore(root, log, GameplayMode.Judgements).TryGet("song", "lead", lead, expert, out var judged)
    || judged != new PersonalBest(2100, 0, true, 0.97f))
    throw new Exception("Solo or Judgements best changed.");

namespace BepInEx.Logging
{
    internal sealed class ManualLogSource
    {
        internal void LogWarning(string message) => throw new Exception(message);
    }
}

namespace RebirthCommon.Info
{
    internal enum GameplayMode { Standard, Judgements }
    internal enum Instrument { FiveFretGuitar, Band }
    internal enum Difficulty { Expert }
}
