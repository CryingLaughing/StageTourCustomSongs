using System;
using StageTourCustomSongs;

static void Require(bool ok, string message)
{
    if (!ok) throw new Exception(message);
}

const int rate = 48000;
var limiter = new DrumMixLevel(rate);
int block = limiter.BlockSamples;
var raw = new float[40 * block + 28];
for (int i = 0; i < raw.Length; i += 2)
{
    raw[i] = 0.125f;
    raw[i + 1] = -0.25f;
}
var quiet = (float[])raw.Clone();
new DrumMixLevel(rate).Apply(quiet, quiet.Length, () => false);
Require(quiet.AsSpan().SequenceEqual(raw), "A quiet mix must retain its level.");

// A late peak must not change an earlier preview. Include one on a chunk
// boundary and one in the last partial block.
raw[12 * block + 1] = -2;
raw[15 * block - 2] = 4;
raw[26 * block] = 2.5f;
raw[^1] = -8;
var full = (float[])raw.Clone();
limiter.Apply(full, full.Length, () => false);
Require(full.AsSpan(0, 11 * block).SequenceEqual(raw.AsSpan(0, 11 * block)), "Early gain changed.");
Require(full.AsSpan(23 * block, block).SequenceEqual(raw.AsSpan(23 * block, block)), "Release did not settle.");
float prior = 1;
for (int i = 0; i < full.Length; i += 2)
{
    Require(Math.Abs(full[i]) <= 1 && Math.Abs(full[i + 1]) <= 1, "Clipping.");
    float gain = full[i] / raw[i];
    Require(gain == full[i + 1] / raw[i + 1], "Stereo balance changed.");
    Require(Math.Abs(gain - prior) < 0.0021f, "Gain jumped.");
    prior = gain;
}

var chunked = (float[])raw.Clone();
var streaming = new DrumMixLevel(rate);
for (int i = 0; i < raw.Length; i += 4 * block)
{
    int count = Math.Min(4 * block, raw.Length - i);
    streaming.Apply(chunked.AsSpan(i, Math.Min(count + block, raw.Length - i)), count, () => false);
}
Require(full.AsSpan().SequenceEqual(chunked), "Chunk boundaries changed gain.");

foreach (var (start, end) in new[] { (0, 103), (119, 172), (167, 251), (195, 398), (314, 400) })
{
    var window = DrumMixLevel.PreviewWindow(start, end);
    var excerpt = raw.AsSpan(window.Start * 96, Math.Min(window.End * 96, raw.Length) - window.Start * 96).ToArray();
    new DrumMixLevel(rate).Apply(excerpt, excerpt.Length, () => false);
    int length = (end - start) * 96;
    Require(full.AsSpan(start * 96, length).SequenceEqual(excerpt.AsSpan((start - window.Start) * 96, length)),
        "Preview level differs from gameplay.");
}

try
{
    new DrumMixLevel(rate).Apply(raw, raw.Length, () => true);
    throw new Exception("Cancellation ignored.");
}
catch (OperationCanceledException) { }
