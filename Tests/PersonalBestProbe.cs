using System;
using System.IO;
using System.Threading;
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

var busyLog = new ManualLogSource { ExpectWarnings = true };
var recovering = new PersonalBestStore(root, busyLog);
using (var held = File.Open(soloFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
{
    recovering.Record("song", "lead", lead, expert, new PersonalBest(2000, 5, true));
    recovering.Record("song", "lead", lead, expert, new PersonalBest(2400, 4, false));
    if (!recovering.TryGet("song", "lead", lead, expert, out var pending) || pending != new PersonalBest(2400, 4, true))
        throw new Exception("Pending best lost.");
}
if (!SpinWait.SpinUntil(() => new PersonalBestStore(root, busyLog)
    .TryGet("song", "lead", lead, expert, out var saved) && saved == new PersonalBest(2400, 4, true), 5000))
    throw new Exception("An interrupted save needed another song.");

var exit = new PersonalBestStore(root, busyLog, band: true);
var bandFile = Path.Combine(root, "Local Band Bests.json");
using (var held = File.Open(bandFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    exit.Record("song", "full", band, null, new PersonalBest(5000, 5, false));
exit.Flush();
if (!new PersonalBestStore(root, log, band: true).TryGet("song", "full", band, null, out var flushed)
    || flushed != new PersonalBest(5000, 5, true))
    throw new Exception("Exit skipped a pending result.");

var broken = new PersonalBestStore(root, busyLog);
File.WriteAllText(soloFile, "corrupt");
broken.Record("song", "lead", lead, expert, new PersonalBest(2800, 5, true));
broken.Flush();
if (File.ReadAllText(soloFile) != "corrupt") throw new Exception("Damaged file overwritten.");

namespace BepInEx.Logging
{
    internal sealed class ManualLogSource
    {
        internal bool ExpectWarnings;
        internal void LogWarning(string message) { if (!ExpectWarnings) throw new Exception(message); }
    }
}

namespace RebirthCommon.Info
{
    internal enum GameplayMode { Standard, Judgements }
    internal enum Instrument { FiveFretGuitar, Band }
    internal enum Difficulty { Expert }
}
