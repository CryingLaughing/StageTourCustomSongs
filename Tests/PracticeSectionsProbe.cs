// Exercise the Practice-only rewrite without loading the game.
using System;
using StageTourCustomSongs;

while (Console.ReadLine() is string line)
{
    var song = Convert.FromBase64String(line);
    var playback = PracticeSections.ForPlayback(song);
    if (Convert.ToBase64String(song) != line)
        throw new InvalidOperationException("Practice modified the original song buffer.");
    Console.WriteLine(Convert.ToBase64String(playback));
}
