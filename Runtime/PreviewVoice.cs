using System;
using System.Threading;
using FMODUnity;
using System.Runtime.InteropServices;
using FMOD;
using FMOD.Studio;
using RebirthClient.Common.Audio;

namespace StageTourCustomSongs;

public sealed unsafe partial class CustomSongs
{
    // Starting a new SongInstance allocates another set of pitch processors. Restarting a
    // stopped instance reuses them. Keep two per mix for the outgoing and incoming fades.
    // Never share compressor settings, streams, or an event still owned by a SongAudio.
    private enum PreviewMix { None = -1, Standard, FullBacking, Bank, Menu }

    private enum PreviewState { Owned, Clearing, Stopping, Idle }

    private sealed class PreviewVoice
    {
        internal EventInstance Event;
        internal SongAudio Owner;
        internal EVENT_CALLBACK BankCallback;
        internal PreviewState State;
        internal long Deadline;
        internal volatile bool Rebound;
        internal volatile bool MixerStarted;
        internal volatile bool MixerStopped;
    }

    private static readonly object previewLock = new();
    private static readonly PreviewVoice[] previewVoices = new PreviewVoice[8];
    private static int previewEpoch;
    private static bool reusePreviews;

    private static EventInstance TakePreview(PreviewMix mix, int epoch)
    {
        if (mix == PreviewMix.None) return default;
        EventInstance instance;
        lock (previewLock)
        {
            int index = 2 * (int)mix;
            if (previewVoices[index] is not { State: PreviewState.Idle }) index++;
            if (epoch != previewEpoch || previewVoices[index] is not { State: PreviewState.Idle } voice) return default;
            instance = voice.Event;
            previewVoices[index] = null;
        }
        if (!instance.isValid()) return default;
        if (instance.getPlaybackState(out var state) == RESULT.OK && state == PLAYBACK_STATE.STOPPED
            && instance.setPaused(true) == RESULT.OK && instance.setVolume(1f) == RESULT.OK
            && instance.setPitch(1f) == RESULT.OK)
            return instance;
        instance.release();
        return default;
    }

    private static bool KeepPreview(PreviewMix mix, int epoch, EventInstance instance, SongAudio owner,
        EVENT_CALLBACK callback = null)
    {
        if (mix == PreviewMix.None) return false;
        lock (previewLock)
        {
            int index = 2 * (int)mix;
            if (previewVoices[index] is not null) index++;
            if (epoch != previewEpoch || previewVoices[index] is not null) return false;
            previewVoices[index] = new PreviewVoice { Event = instance, Owner = owner, BankCallback = callback };
            return true;
        }
    }

    // STOPPED alone is insufficient. The game can restart the same preview until its
    // owner disposes it. Poll on the menu thread, without forcing a mixer update.
    internal static void RetirePreviews(bool localMenu)
    {
        if (menuMusic is not null && (!localMenu || !menuMusic))
            EndPreviewSession(false);
        for (int i = 0; i < previewVoices.Length; i++)
        {
            var voice = Volatile.Read(ref previewVoices[i]);
            if (voice is null || voice.State == PreviewState.Idle) continue;
            try
            {
                if (AdvancePreview(voice)) continue;
            }
            catch (Exception error)
            {
                log.LogWarning($"Discarding an unavailable song preview: {error.Message}");
            }
            lock (previewLock) previewVoices[i] = null;
            ReleasePreview(voice);
        }
    }

    // A stopped programmer track can still carry its previous sound pointer. Overwrite
    // it with a real silent sample before closing streams. FMOD owns this one small
    // non-streaming sample for the lifetime of the audio system.
    private static IntPtr silence;
    private static void EnsureSilence()
    {
        if (silence != IntPtr.Zero) return;
        byte* samples = stackalloc byte[1024];
        new Span<byte>(samples, 1024).Clear();
        var extra = new CREATESOUNDEXINFO { cbsize = sizeof(CREATESOUNDEXINFO), length = 1024,
            defaultfrequency = 48000, numchannels = 1, format = SOUND_FORMAT.PCM16, ignoresetfilesystem = 1 };
        CheckFmod(RuntimeManager.CoreSystem.createSound((IntPtr)samples, MODE.OPENMEMORY | MODE.OPENRAW | MODE.CREATESAMPLE,
            ref extra, out var sample), "preparing a silent preview buffer");
        Volatile.Write(ref silence, sample.handle);
    }

    // The public playback state can change before the studio mixer processes a command.
    // Only the mixer notifications acknowledge a real restart and stop. The callback
    // never calls into the game or releases any resources on the audio thread.
    private static readonly FmodEventCallback ResetCallback = PreviewMixerNotification;

    private static RESULT PreviewMixerNotification(EVENT_CALLBACK_TYPE type, IntPtr instance, IntPtr parameters)
    {
        for (int i = 0; i < previewVoices.Length; i++)
        {
            var voice = Volatile.Read(ref previewVoices[i]);
            if (voice is null || voice.Event.handle != instance) continue;
            if (type == EVENT_CALLBACK_TYPE.CREATE_PROGRAMMER_SOUND && parameters != IntPtr.Zero)
            {
                Marshal.WriteIntPtr(parameters, 8, Volatile.Read(ref silence));
                Marshal.WriteInt32(parameters, 16, -1);
                voice.Rebound = true;
            }
            if (type == EVENT_CALLBACK_TYPE.STARTED) voice.MixerStarted = true;
            if (type == EVENT_CALLBACK_TYPE.STOPPED && voice.MixerStarted) voice.MixerStopped = true;
            break;
        }
        return RESULT.OK;
    }

    private static bool AdvancePreview(PreviewVoice voice)
    {
        if (voice.State == PreviewState.Owned && !voice.Owner._disposed) return true;
        var instance = voice.Event;
        if (instance.getPlaybackState(out var state) != RESULT.OK) return false;
        if (voice.State == PreviewState.Owned)
        {
            if (state != PLAYBACK_STATE.STOPPED) return true;

            // FMOD can inspect the previous programmer sounds on restart. Run the event
            // once paused with a silent sample while the old sounds are valid, then wait for
            // the mixer to stop it before returning the streams to their owners.
            EnsureAudioCallbacks();
            EnsureSilence();
            CheckFmod(setFmodCallback(instance.handle, ResetCallback, EVENT_CALLBACK_TYPE.CREATE_PROGRAMMER_SOUND
                | EVENT_CALLBACK_TYPE.STARTED | EVENT_CALLBACK_TYPE.STOPPED),
                "detaching preview streams");
            voice.State = PreviewState.Clearing;
            CheckFmod(instance.setPaused(true), "pausing a stopped preview");
            voice.Deadline = Environment.TickCount64 + 2000;
            CheckFmod(instance.start(), "clearing the preview timeline");
            return true;
        }

        if (Environment.TickCount64 > voice.Deadline) return false;
        if (voice.State == PreviewState.Clearing)
        {
            if (!voice.MixerStarted || !voice.Rebound || state != PLAYBACK_STATE.PLAYING) return true;
            CheckFmod(instance.stop(FMOD.Studio.STOP_MODE.IMMEDIATE), "stopping the empty preview");
            voice.State = PreviewState.Stopping;
            return true;
        }

        if (!voice.MixerStopped || state != PLAYBACK_STATE.STOPPED) return true;
        CheckFmod(instance.setCallback(null, (EVENT_CALLBACK_TYPE)0), "removing mixer notifications");
        if (voice.BankCallback is not null)
            RetireBank(voice);
        else if (OriginalEvents.TryRemove(instance.handle, out var session))
            session.Close();
        else
            return false;
        voice.Owner = null;
        lock (previewLock) voice.State = PreviewState.Idle;
        return true;
    }

    private static void ReleasePreview(PreviewVoice voice)
    {
        var instance = voice.Event;
        if (!instance.isValid()) return;
        if (voice.State is PreviewState.Clearing or PreviewState.Stopping)
        {
            // Menu exit can interrupt the silent restart. Restore just the final cleanup
            // notification, and let FMOD finish it after the event stops.
            if (voice.BankCallback is not null)
                instance.setCallback(voice.BankCallback, EVENT_CALLBACK_TYPE.DESTROYED);
            else if (OriginalEvents.ContainsKey(instance.handle))
                setFmodCallback(instance.handle, OriginalAudioCallback, EVENT_CALLBACK_TYPE.DESTROYED);
            instance.stop(FMOD.Studio.STOP_MODE.IMMEDIATE);
        }
        instance.release();
    }

    // Back invalidates pending requests. While the local menu is still open, retire
    // existing streams normally and keep the empty events for the next visit. Leaving
    // the menu releases the pool, including events still finishing their fades.
    private static void EndPreviewSession(bool keepEvents)
    {
        if (!keepEvents) Volatile.Write(ref menuMusic, null);
        Volatile.Write(ref pendingBank, null);
        lock (previewLock)
        {
            previewEpoch++;
            if (keepEvents) return;
            for (int i = 0; i < previewVoices.Length; i++)
            {
                var voice = previewVoices[i];
                previewVoices[i] = null;
                if (voice is not null) ReleasePreview(voice);
            }
        }
    }
}
