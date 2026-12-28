// Decode only streams with gapless timing. The caller owns the bounded byte stream.
#include <limits.h>
#include <stdlib.h>
#include <string.h>
#include "opusfile.h"
#define DR_MP3_IMPLEMENTATION
#define DR_MP3_NO_STDIO
#include "dr_mp3.h"

typedef struct {
    drmp3 decoder;
    OpusFileCallbacks io;
    void *source;
    int hasTiming;
    int truncated;
    drmp3_seek_point points[256];
} Mp3Stream;

// Xing and Info do not guarantee a LAME extension. Unrelated encoder bytes in
// the same position must not change playback timing.
static void inspect_tag(void *context, const drmp3_metadata *tag) {
    // This revision of dr_mp3 reports Info under the VBRI metadata type.
    if (tag->type != DRMP3_METADATA_TYPE_XING && tag->type != DRMP3_METADATA_TYPE_VBRI) return;
    const unsigned char *data = tag->pRawData;
    if (tag->rawDataSize < 8 || (memcmp(data, "Xing", 4) && memcmp(data, "Info", 4)))
        return;
    unsigned flags = data[7];
    if (data[4] || data[5] || data[6] || !(flags & 1) || flags > 15) return;
    size_t offset = 12 + ((flags & 2) ? 4 : 0) + ((flags & 4) ? 100 : 0) + ((flags & 8) ? 4 : 0);
    if (tag->rawDataSize < offset + 24) return;
    const unsigned char *encoder = data + offset;
    if (memcmp(encoder, "LAME", 4) && memcmp(encoder, "Lavc", 4) && memcmp(encoder, "Lavf", 4))
        return;
    unsigned delay = ((unsigned)encoder[21] << 4) | (encoder[22] >> 4);
    unsigned padding = ((encoder[22] & 15) << 8) | encoder[23];
    // The 12-bit all-ones value is a sentinel. Padding includes the decoder delay.
    Mp3Stream *s = context;
    s->hasTiming = delay > 0 && delay < 4095 && padding >= 529 && padding < 4095;
    if (flags & 2) {
        // At the metadata callback the start offset still includes the Xing frame.
        drmp3_uint32 bytes = ((drmp3_uint32)data[12] << 24) | (data[13] << 16) | (data[14] << 8) | data[15];
        s->truncated = s->decoder.streamLength < s->decoder.streamStartOffset ||
            bytes > s->decoder.streamLength - s->decoder.streamStartOffset;
    }
}

static size_t read_bytes(void *context, void *data, size_t size) {
    Mp3Stream *s = context;
    int n = s->io.read(s->source, data, size > INT_MAX ? INT_MAX : (int)size);
    return n > 0 ? (size_t)n : 0;
}

static drmp3_bool32 seek_bytes(void *context, int offset, drmp3_seek_origin origin) {
    Mp3Stream *s = context;
    return s->io.seek(s->source, offset, (int)origin) == 0;
}

static drmp3_bool32 tell_bytes(void *context, drmp3_int64 *offset) {
    Mp3Stream *s = context;
    *offset = s->io.tell(s->source);
    return *offset >= 0;
}

__declspec(dllexport) void stage_mp3_close(Mp3Stream *s) {
    if (s) {
        drmp3_uninit(&s->decoder);
        free(s);
    }
}

__declspec(dllexport) Mp3Stream *stage_mp3_open_stream(void *source, const OpusFileCallbacks *io,
        opus_int64 *frames, int *rate) {
    if (!source || !io || !io->read || !io->seek || !io->tell || !frames || !rate)
        return NULL;
    *frames = 0;
    *rate = 0;
    Mp3Stream *s = calloc(1, sizeof(*s));
    if (!s) return NULL;
    s->source = source;
    s->io = *io;
    drmp3 *d = &s->decoder;
    if (!drmp3_init(d, read_bytes, seek_bytes, tell_bytes, inspect_tag, s, NULL)) {
        free(s);
        return NULL;
    }
    // Let FMOD handle untagged files and unsupported encoders.
    if (!s->hasTiming || d->delayInPCMFrames <= 529 || !d->sampleRate || (d->channels != 1 && d->channels != 2)) {
        stage_mp3_close(s);
        return NULL;
    }
    // Even the lowest Layer III bitrate must fit after the tag. Bound the
    // declared PCM length without scanning the whole stream on every open.
    unsigned samples = d->sampleRate >= 32000 ? 1152 : 576;
    unsigned minBytes = samples / 8 * (samples == 1152 ? 32000 : 8000) / d->sampleRate;
    if (s->truncated || d->streamLength <= d->streamStartOffset ||
        d->totalPCMFrameCount > UINT_MAX / 4 ||
        d->totalPCMFrameCount <= d->delayInPCMFrames + d->paddingInPCMFrames ||
        d->totalPCMFrameCount / samples * minBytes > d->streamLength - d->streamStartOffset) {
        *frames = -1; // Invalid length, distinct from a request for FMOD fallback.
        stage_mp3_close(s);
        return NULL;
    }
    *frames = drmp3_get_pcm_frame_count(d);
    *rate = d->sampleRate;
    return s;
}

__declspec(dllexport) int stage_mp3_read_stereo(Mp3Stream *s, short *pcm, int count) {
    if (!s || !pcm || count <= 0 || count > INT_MAX / 2) return -1;
    int n = (int)drmp3_read_pcm_frames_s16(&s->decoder, count, pcm);
    if (s->decoder.channels == 1) {
        for (int i = n - 1; i >= 0; --i) {
            short value = pcm[i];
            pcm[2*i] = pcm[2*i+1] = value;
        }
    }
    return n;
}

__declspec(dllexport) int stage_mp3_seek(Mp3Stream *s, opus_int64 frame) {
    if (!s || frame < 0) return -1;
    drmp3 *d = &s->decoder;
    drmp3_uint64 target = (drmp3_uint64)frame;
    if (target > drmp3_get_pcm_frame_count(d)) return -1;
    if (target && target == drmp3_get_cursor_in_pcm_frames(d)) return 0;
    // Only a nonzero seek needs an index. The stream owns it for all later
    // Practice loops. Rewind first so indexing never replays the old cursor.
    if (target && !d->pSeekPoints) {
        drmp3_uint32 count = sizeof(s->points) / sizeof(*s->points);
        if (!drmp3_seek_to_pcm_frame(d, 0) ||
            !drmp3_calculate_seek_points(d, &count, s->points) ||
            !drmp3_bind_seek_table(d, count, s->points)) return -1;
    }
    return drmp3_seek_to_pcm_frame(d, target) ? 0 : -1;
}
