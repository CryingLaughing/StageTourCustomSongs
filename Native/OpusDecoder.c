#include <limits.h>
#include <stdio.h>
#include <wchar.h>
#include "opusfile.h"

#define STAGE_OPUS_API __declspec(dllexport)

static int read_from_file(void *stream, unsigned char *buffer, int bytes) {
    FILE *file = stream;
    size_t count = fread(buffer, 1, (size_t)bytes, file);
    return ferror(file) ? -1 : (int)count;
}

static int seek_in_file(void *stream, opus_int64 offset, int origin) {
    return _fseeki64(stream, offset, origin);
}

static opus_int64 tell_file(void *stream) {
    return _ftelli64(stream);
}

static int close_file(void *stream) {
    return fclose(stream);
}

static const OpusFileCallbacks file_callbacks = {
    read_from_file, seek_in_file, tell_file, close_file
};

STAGE_OPUS_API OggOpusFile *stage_opus_open(const wchar_t *path, opus_int64 *frames, int *error) {
    if (!path || !frames || !error)
        return NULL;

    *frames = 0;
    FILE *file = _wfopen(path, L"rb");
    if (!file) {
        *error = OP_EREAD;
        return NULL;
    }

    OggOpusFile *opus = op_open_callbacks(file, &file_callbacks, NULL, 0, error);
    if (!opus) {
        fclose(file);
        return NULL;
    }

    opus_int64 total = op_pcm_total(opus, -1);
    if (total <= 0) {
        *error = total < 0 ? (int)total : OP_EBADLINK;
        op_free(opus);
        return NULL;
    }

    *frames = total;
    *error = 0;
    return opus;
}

STAGE_OPUS_API int stage_opus_read_stereo(OggOpusFile *opus, opus_int16 *buffer, int frames) {
    if (!opus || !buffer || frames <= 0 || frames > INT_MAX / 2)
        return OP_EINVAL;
    return op_read_stereo(opus, buffer, frames * 2);
}

STAGE_OPUS_API int stage_opus_seek(OggOpusFile *opus, opus_int64 frame) {
    if (!opus || frame < 0)
        return OP_EINVAL;
    return op_pcm_seek(opus, frame);
}

STAGE_OPUS_API void stage_opus_close(OggOpusFile *opus) {
    if (opus)
        op_free(opus);
}

STAGE_OPUS_API const char *stage_opus_version(void) {
    return opus_get_version_string();
}

// A packaged entry is a bounded, seekable stream owned by the managed caller.
// libopusfile never takes ownership of that stream, even on open failure.
STAGE_OPUS_API OggOpusFile *stage_opus_open_stream(void *source, const OpusFileCallbacks *callbacks,
        opus_int64 *frames, int *error) {
    if (!source || !callbacks || !frames || !error)
        return NULL;
    *frames = 0;
    OggOpusFile *opus = op_open_callbacks(source, callbacks, NULL, 0, error);
    if (!opus)
        return NULL;
    opus_int64 count = op_pcm_total(opus, -1);
    if (count <= 0) {
        *error = count < 0 ? (int)count : OP_EBADLINK;
        op_free(opus);
        return NULL;
    }
    *frames = count;
    *error = 0;
    return opus;
}
