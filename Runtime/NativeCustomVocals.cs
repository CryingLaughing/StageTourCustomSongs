using RebirthCommon.Info;

namespace StageTourCustomSongs;

internal static class NativeCustomVocals
{
    // The native picker offers the four standard tiers for one shared vocal chart.
    internal static bool IsQuickplayDifficulty(Difficulty difficulty) => difficulty is
        Difficulty.Easy or Difficulty.Medium or Difficulty.Hard or Difficulty.Expert;

    internal static bool AllowsSelection(Instrument instrument, Difficulty? difficulty, GameplayType type, GameplayMode mode)
    {
        if (type == GameplayType.Karaoke)
        {
            // Karaoke uses the game's fixed scoring configuration even when a profile
            // carries a difficulty selected in Quickplay.
            return mode == GameplayMode.Standard && instrument == Instrument.Vocals
                && (difficulty is null or Difficulty.Beginner || IsQuickplayDifficulty(difficulty.Value));
        }

        return instrument switch
        {
            Instrument.Harmony => false,
            Instrument.Vocals => type == GameplayType.Quickplay && mode == GameplayMode.Standard
                && (difficulty is null || IsQuickplayDifficulty(difficulty.Value)),
            _ => true,
        };
    }
}
