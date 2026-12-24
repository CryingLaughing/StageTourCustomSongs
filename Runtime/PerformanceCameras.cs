using System;
using System.Collections.Generic;
using HarmonyLib;
using RebirthClient.Common.Loading;
using RebirthClient.Venues.Common;
using RebirthCommon.Info;
using UnityEngine;
using CameraRole = RebirthClient.Venues.Common.VenueCameraManager.VenueCameraType;
using CameraPool = Il2CppSystem.Collections.Generic.List<RebirthClient.Venues.Common.VenueCamera>;

namespace StageTourCustomSongs;

public sealed unsafe partial class CustomSongs
{
    private static void InstallPerformanceCameras()
    {
        var hooks = new Harmony(HarmonyId + ".cameras");
        try
        {
            var select = AccessTools.DeclaredMethod(typeof(VenueCameraManager), nameof(VenueCameraManager.ActivateRandomCamera))
                ?? throw new MissingMethodException(typeof(VenueCameraManager).FullName, "ActivateRandomCamera");
            hooks.Patch(select, prefix: new HarmonyMethod(typeof(CustomSongs), nameof(FilterCameras)),
                finalizer: new HarmonyMethod(typeof(CustomSongs), nameof(RestoreCameras)));
        }
        catch (Exception error)
        {
            hooks.UnpatchSelf();
            log.LogWarning($"Camera exclusions unavailable: {error.Message}");
        }
    }

    private readonly record struct HiddenCamera(CameraPool Pool, int Index, VenueCamera Camera);
    private static int reportedCameraManager;

    // Keep the native random draw, type bag and camera activation. Only narrow the two
    // affected pools for this call. A venue can be reused for official songs in a setlist.
    private static void FilterCameras(VenueCameraManager __instance, out List<HiddenCamera> __state)
    {
        __state = null;
        try
        {
            var gameplay = __instance.VenueController?.GameplayManager;
            if (!gameplay || gameplay.GameplayType == GameplayType.Practice
                || gameplay._gameplayParameters?.Venue is not { } venue
                || venue is not (VenueIndex.Skatepark or VenueIndex.DiveBar or VenueIndex.Cathedral)
                || !QuickplayCatalog.IsKnownCustom(gameplay.Song?.Id))
                return;

            var pools = __instance._camerasByType;
            if (pools == null) return;
            if (pools.ContainsKey(CameraRole.Guitarist))
                HideObstructions(pools[CameraRole.Guitarist], CameraRole.Guitarist, venue, ref __state);
            if (pools.ContainsKey(CameraRole.Bassist))
                HideObstructions(pools[CameraRole.Bassist], CameraRole.Bassist, venue, ref __state);
            if (__state is { Count: > 0 } && __instance.GetInstanceID() != reportedCameraManager)
            {
                reportedCameraManager = __instance.GetInstanceID();
                log.LogInfo($"Camera selection: {venue} excluded {__state.Count} obstructed shots.");
            }
        }
        catch (Exception error)
        {
            RestoreCameras(__state);
            __state = null;
            log.LogWarning($"Skipping camera exclusions: {error.Message}");
        }
    }

    private static void HideObstructions(CameraPool pool, CameraRole role, VenueIndex venue, ref List<HiddenCamera> removed)
    {
        if (pool == null || pool.Count < 2) return;
        List<HiddenCamera> candidates = null;
        bool alternative = false;
        for (int i = pool.Count - 1; i >= 0; --i)
        {
            var camera = pool[i];
            if (!camera || camera.CameraType != role) continue;
            if (!Obstructed(camera, role, venue))
            {
                alternative = true;
                continue;
            }
            (candidates ??= new(2)).Add(new HiddenCamera(pool, i, camera));
        }

        // Do not leave the selector without a usable alternative for this role.
        if (!alternative || candidates == null) return;
        removed ??= new(3);
        foreach (var item in candidates)
        {
            pool.RemoveAt(item.Index);
            removed.Add(item);
        }
    }

    private static bool Obstructed(VenueCamera camera, CameraRole role, VenueIndex venue)
    {
        // Camera names repeat on opposite sides and pool order varies per load.
        // Shake and performer placement move these static rigs slightly between takes.
        string name = camera.name;
        if (name is not ("Simpleshake4" or "TopRight new")) return false;
        var p = camera.transform.position;
        if (name == "TopRight new")
            return venue == VenueIndex.Skatepark && role == CameraRole.Bassist
                && (p - new Vector3(-5.82f, 2.82f, 6.86f)).sqrMagnitude < .25f;
        var center = venue switch
        {
            VenueIndex.Skatepark => new Vector3(-5.96f, .52f, 5.06f),
            VenueIndex.DiveBar => new Vector3(-6.97f, .52f, 6.79f),
            VenueIndex.Cathedral => new Vector3(-7.11f, .50f, 6.30f),
            _ => throw new ArgumentOutOfRangeException(nameof(venue))
        };
        return (p - center).sqrMagnitude < .25f;
    }

    private static void RestoreCameras(List<HiddenCamera> __state)
    {
        if (__state == null) return;
        for (int i = __state.Count - 1; i >= 0; --i)
        {
            var item = __state[i];
            item.Pool.Insert(item.Index, item.Camera);
        }
    }
}

