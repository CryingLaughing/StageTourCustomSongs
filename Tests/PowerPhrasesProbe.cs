using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using StageTourCustomSongs;

var variants = JsonNode.Parse(Console.ReadLine()).AsObject();
var song = Convert.FromBase64String(Console.ReadLine());
var players = new List<(int, int)>();
foreach (var item in args)
{
    var fields = item.Split('.');
    players.Add((int.Parse(fields[0]), int.Parse(fields[1])));
}
try
{
    var power = new PowerPhrases(variants);
    var result = PowerPhrases.ForPlayback(song, power.Select(players), 64 * 1024 * 1024);
    Console.WriteLine(Convert.ToBase64String(result));
}
catch (Exception error)
{
    Console.WriteLine(error.GetType().Name);
}
