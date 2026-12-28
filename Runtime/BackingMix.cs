using System;
using System.Collections.Generic;
using FMOD;
using FMOD.Studio;
using RebirthCommon.Info;

namespace StageTourCustomSongs;

// Some charts include a mastered song.mp3 or song.wav alongside WAVs separated from that
// same master. Summing both copies drives the song event's compressors twice
// as hard. Keep all the playable stems and compensate only on a confirmed match.
internal static unsafe class BackingMix
{
    internal static bool MatchesWave(Dictionary<SongStem, string[]> sources, Func<bool> cancelled) =>
        BackingMatch.Check(sources, null, cancelled);

    internal static Sound Open(FMOD.System core, string path, Dictionary<SongStem, string[]> sources,
        Func<bool> cancelled, out IDisposable lifetime, out bool doubled)
    {
        doubled = false;
        var mp3 = OpusAudio.TryOpenMp3(path);
        if (mp3 == null) return PreviewAudioSource.OpenEncoded(core, path, out lifetime);

        try
        {
            doubled = BackingMatch.Check(sources, mp3, cancelled);
            if (!mp3.Seek(0))
            {
                mp3.Dispose();
                doubled = false;
                return PreviewAudioSource.Open(core, path, out lifetime);
            }
        }
        catch
        {
            mp3.Dispose();
            throw;
        }
        return PreviewAudioSource.OpenStereoPcm16(core, mp3.Rate, mp3.Frames, mp3.Read, mp3.Seek, mp3, out lifetime);
    }

    internal static bool Apply(EventInstance instance)
    {
        if (instance.getChannelGroup(out var root) != RESULT.OK ||
            root.getNumGroups(out int count) != RESULT.OK || count < 1 ||
            !Compressor(root, out var sum)) return false;
        // The event is paused. Never traverse to shared music or output buses.
        // Halve the repeated mix and allow another 2 dB for peaks above full scale.
        if (sum.getWetDryMix(out float pre, out float wet, out float dry) != RESULT.OK ||
            sum.setWetDryMix(1f, 0f, 0.4f) != RESULT.OK) return false;
        var bypassed = new List<DSP>();
        bool complete = false;
        try
        {
            for (int i = 0; i < count; ++i)
            {
                if (root.getGroup(i, out var group) != RESULT.OK) return false;
                if (!Compressor(group, out var stem)) continue;
                if (stem.getBypass(out bool skip) != RESULT.OK) return false;
                if (skip) continue;
                if (stem.setBypass(true) != RESULT.OK) return false;
                bypassed.Add(stem);
            }
            complete = true;
            return true;
        }
        finally
        {
            if (!complete)
            {
                sum.setWetDryMix(pre, wet, dry);
                foreach (var stem in bypassed) stem.setBypass(false);
            }
        }
    }

    private static bool Compressor(ChannelGroup group, out DSP compressor)
    {
        compressor = default;
        if (group.getNumDSPs(out int count) != RESULT.OK) return false;
        for (int i = 0; i < count; ++i)
        {
            if (group.getDSP(i, out var dsp) != RESULT.OK ||
                dsp.getType(out var type) != RESULT.OK || type != DSP_TYPE.COMPRESSOR) continue;
            compressor = dsp;
            return true;
        }
        return false;
    }
}
