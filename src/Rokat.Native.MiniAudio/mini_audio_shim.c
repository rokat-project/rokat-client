#define WIN32_LEAN_AND_MEAN
#define MINIAUDIO_IMPLEMENTATION
#include <windows.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include "vendor/miniaudio/miniaudio.h"

#define RM_EXPORT __declspec(dllexport)
#define RM_CALL __cdecl

typedef void (RM_CALL *rm_audio_callback)(void* userData, const float* input, float* output, uint32_t frameCount);

typedef struct rm_context {
    ma_context value;
    ma_device_info* playbackDevices;
    ma_device_info* captureDevices;
    ma_uint32 playbackCount;
    ma_uint32 captureCount;
    int hasDeviceSnapshot;
} rm_context;

typedef struct rm_device {
    ma_device value;
    rm_audio_callback callback;
    void* userData;
} rm_device;

static const char* rm_backend_prefix(ma_backend backend)
{
    switch (backend) {
        case ma_backend_wasapi: return "Wasapi";
        case ma_backend_dsound: return "DirectSound";
        case ma_backend_winmm: return "WinMm";
        case ma_backend_coreaudio: return "CoreAudio";
        case ma_backend_sndio: return "Sndio";
        case ma_backend_audio4: return "Audio4";
        case ma_backend_oss: return "Oss";
        case ma_backend_pulseaudio: return "PulseAudio";
        case ma_backend_alsa: return "Alsa";
        case ma_backend_jack: return "Jack";
        case ma_backend_aaudio: return "AAudio";
        case ma_backend_opensl: return "OpenSl";
        case ma_backend_webaudio: return "WebAudio";
        case ma_backend_custom: return "Custom";
        case ma_backend_null: return "Null";
        default: return "Unknown";
    }
}

static int rm_id_text(ma_backend backend, const ma_device_id* id, char* output, size_t capacity)
{
    int written = -1;
    if (capacity == 0) return 0;
    switch (backend) {
        case ma_backend_wasapi: {
            int count = 0;
            while (count < 64 && id->wasapi[count] != 0) ++count;
            written = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, (const wchar_t*)id->wasapi, count,
                                          output, (int)capacity - 1, NULL, NULL);
            if (written > 0) output[written] = '\0';
            else written = -1;
            break;
        }
        case ma_backend_dsound:
            written = (int)(capacity > 32 ? 32 : capacity - 1);
            for (int i = 0; i < 16 && i * 2 + 1 < written; ++i) {
                static const char hex[] = "0123456789ABCDEF";
                output[i * 2] = hex[id->dsound[i] >> 4];
                output[i * 2 + 1] = hex[id->dsound[i] & 15];
            }
            output[written] = '\0';
            break;
        case ma_backend_winmm:
            written = _snprintf_s(output, capacity, _TRUNCATE, "%u", id->winmm);
            break;
        case ma_backend_jack:
            written = _snprintf_s(output, capacity, _TRUNCATE, "%d", id->jack);
            break;
        case ma_backend_aaudio:
            written = _snprintf_s(output, capacity, _TRUNCATE, "%d", id->aaudio);
            break;
        default: {
            const char* text = (const char*)&id->alsa;
            size_t length = 0;
            while (length < sizeof(id->alsa) && text[length] != '\0') ++length;
            if (length >= capacity) return 0;
            memcpy(output, text, length);
            output[length] = '\0';
            written = (int)length;
            break;
        }
    }
    return written >= 0 && (size_t)written < capacity;
}

static int rm_make_device_id(ma_backend backend, const ma_device_info* info, char* output, size_t capacity)
{
    char identity[1024];
    if (!rm_id_text(backend, &info->id, identity, sizeof(identity))) return 0;
    int written = _snprintf_s(output, capacity, _TRUNCATE, "%s:%s", rm_backend_prefix(backend), identity);
    return written >= 0 && (size_t)written < capacity;
}

static void RM_CALL rm_data_callback(ma_device* device, void* output, const void* input, ma_uint32 frameCount)
{
    rm_device* wrapper = (rm_device*)device->pUserData;
    if (output != NULL) memset(output, 0, (size_t)frameCount * device->playback.channels * sizeof(float));
    if (wrapper != NULL && wrapper->callback != NULL) {
        wrapper->callback(wrapper->userData, (const float*)input, (float*)output, frameCount);
    }
}

RM_EXPORT int RM_CALL rm_context_create(rm_context** result)
{
    if (result == NULL) return MA_INVALID_ARGS;
    *result = NULL;
    rm_context* context = (rm_context*)calloc(1, sizeof(*context));
    if (context == NULL) return MA_OUT_OF_MEMORY;
    ma_result status = ma_context_init(NULL, 0, NULL, &context->value);
    if (status != MA_SUCCESS) {
        free(context);
        return status;
    }
    *result = context;
    return MA_SUCCESS;
}

RM_EXPORT void RM_CALL rm_context_destroy(rm_context* context)
{
    if (context != NULL) {
        ma_context_uninit(&context->value);
        free(context);
    }
}

RM_EXPORT int RM_CALL rm_context_get_backend(rm_context* context, char* output, uint32_t capacity)
{
    if (context == NULL || output == NULL || capacity == 0) return MA_INVALID_ARGS;
    const char* name = rm_backend_prefix(context->value.backend);
    size_t length = strlen(name);
    if (length + 1 > capacity) return MA_TOO_BIG;
    memcpy(output, name, length + 1);
    return MA_SUCCESS;
}

RM_EXPORT int RM_CALL rm_result_description(int result, char* output, uint32_t capacity)
{
    if (output == NULL || capacity == 0) return MA_INVALID_ARGS;
    const char* description = ma_result_description((ma_result)result);
    size_t length = strlen(description);
    if (length + 1 > capacity) return MA_TOO_BIG;
    memcpy(output, description, length + 1);
    return MA_SUCCESS;
}

RM_EXPORT int RM_CALL rm_context_get_device_count(rm_context* context, int capture, uint32_t* count)
{
    if (context == NULL || count == NULL) return MA_INVALID_ARGS;
    ma_device_info *playback = NULL, *captureDevices = NULL;
    ma_uint32 playbackCount = 0, captureCount = 0;
    ma_result status = ma_context_get_devices(&context->value, &playback, &playbackCount, &captureDevices, &captureCount);
    if (status == MA_SUCCESS) {
        context->playbackDevices = playback;
        context->captureDevices = captureDevices;
        context->playbackCount = playbackCount;
        context->captureCount = captureCount;
        context->hasDeviceSnapshot = 1;
        *count = capture ? captureCount : playbackCount;
    }
    return status;
}

RM_EXPORT int RM_CALL rm_context_get_device_info(rm_context* context, int capture, uint32_t index,
                                                  char* name, uint32_t nameCapacity,
                                                  char* id, uint32_t idCapacity, int* isDefault)
{
    if (context == NULL || name == NULL || nameCapacity == 0 || id == NULL || idCapacity == 0 || isDefault == NULL)
        return MA_INVALID_ARGS;
    if (!context->hasDeviceSnapshot) return MA_INVALID_OPERATION;
    ma_device_info* devices = capture ? context->captureDevices : context->playbackDevices;
    ma_uint32 count = capture ? context->captureCount : context->playbackCount;
    if (index >= count) return MA_INVALID_ARGS;
    ma_device_info* info = &devices[index];
    if (!rm_make_device_id(context->value.backend, info, id, idCapacity)) return MA_TOO_BIG;
    /* Device names are already UTF-8 in the miniaudio public structure. */
    size_t sourceLength = strnlen(info->name, sizeof(info->name));
    if (sourceLength + 1 > nameCapacity) return MA_TOO_BIG;
    memcpy(name, info->name, sourceLength);
    name[sourceLength] = '\0';
    *isDefault = info->isDefault != 0;
    return MA_SUCCESS;
}

RM_EXPORT int RM_CALL rm_device_open(rm_context* context, int capture, uint32_t sampleRate, uint32_t channels,
                                     uint32_t periodMs, uint32_t periods, const char* deviceId,
                                     rm_audio_callback callback, void* userData, rm_device** result)
{
    if (context == NULL || result == NULL || callback == NULL || sampleRate == 0 || channels == 0 ||
        periodMs == 0 || periods == 0) return MA_INVALID_ARGS;
    *result = NULL;
    ma_device_id selectedId;
    ma_device_id* selected = NULL;
    if (deviceId != NULL && deviceId[0] != '\0') {
        ma_device_info *playback = NULL, *captureDevices = NULL;
        ma_uint32 playbackCount = 0, captureCount = 0;
        ma_result status = ma_context_get_devices(&context->value, &playback, &playbackCount, &captureDevices, &captureCount);
        if (status != MA_SUCCESS) return status;
        ma_device_info* devices = capture ? captureDevices : playback;
        ma_uint32 count = capture ? captureCount : playbackCount;
        int found = 0;
        for (ma_uint32 i = 0; i < count; ++i) {
            char candidate[1024];
            if (rm_make_device_id(context->value.backend, &devices[i], candidate, sizeof(candidate)) && strcmp(candidate, deviceId) == 0) {
                selectedId = devices[i].id;
                selected = &selectedId;
                found = 1;
                break;
            }
        }
        if (!found) return MA_INVALID_ARGS;
    }
    rm_device* wrapper = (rm_device*)calloc(1, sizeof(*wrapper));
    if (wrapper == NULL) return MA_OUT_OF_MEMORY;
    wrapper->callback = callback;
    wrapper->userData = userData;
    ma_device_config config = ma_device_config_init(capture ? ma_device_type_capture : ma_device_type_playback);
    config.sampleRate = sampleRate;
    config.periodSizeInMilliseconds = periodMs;
    config.periods = periods;
    config.noFixedSizedCallback = MA_FALSE;
    config.dataCallback = rm_data_callback;
    config.pUserData = wrapper;
    if (capture) {
        config.capture.pDeviceID = selected;
        config.capture.format = ma_format_f32;
        config.capture.channels = channels;
    } else {
        config.playback.pDeviceID = selected;
        config.playback.format = ma_format_f32;
        config.playback.channels = channels;
    }
    ma_result status = ma_device_init(&context->value, &config, &wrapper->value);
    if (status != MA_SUCCESS) {
        free(wrapper);
        return status;
    }
    *result = wrapper;
    return MA_SUCCESS;
}

RM_EXPORT int RM_CALL rm_device_start(rm_device* device)
{
    return device == NULL ? MA_INVALID_ARGS : ma_device_start(&device->value);
}

RM_EXPORT int RM_CALL rm_device_is_started(rm_device* device)
{
    return device != NULL && ma_device_is_started(&device->value);
}

RM_EXPORT int RM_CALL rm_device_stop(rm_device* device)
{
    return device == NULL ? MA_INVALID_ARGS : ma_device_stop(&device->value);
}

RM_EXPORT void RM_CALL rm_device_close(rm_device* device)
{
    if (device != NULL) {
        ma_device_uninit(&device->value);
        free(device);
    }
}

RM_EXPORT int RM_CALL rm_decode_wav(const void* bytes, size_t byteCount, uint32_t sampleRate, uint32_t channels,
                                    float** samples, uint64_t* frameCount)
{
    if (bytes == NULL || byteCount == 0 || sampleRate < 8000 || sampleRate > 192000 ||
        (channels != 1 && channels != 2) || samples == NULL || frameCount == NULL)
        return MA_INVALID_ARGS;
    *samples = NULL;
    *frameCount = 0;
    ma_decoder_config config = ma_decoder_config_init(ma_format_f32, channels, sampleRate);
    ma_decoder decoder;
    ma_result status = ma_decoder_init_memory(bytes, byteCount, &config, &decoder);
    if (status != MA_SUCCESS) return status;
    ma_uint64 length = 0;
    status = ma_decoder_get_length_in_pcm_frames(&decoder, &length);
    const ma_uint64 maxFrames = (ma_uint64)sampleRate * 30;
    if (status != MA_SUCCESS || length > maxFrames) {
        ma_decoder_uninit(&decoder);
        return status == MA_SUCCESS ? MA_TOO_BIG : status;
    }
    /* MiniAudio rounds the rate-converted length down, while the decoder can produce one more frame. */
    const ma_uint64 requestedFrames = length + 1;
    size_t capacity = (size_t)requestedFrames * channels;
    float* output = (float*)malloc(capacity * sizeof(float));
    if (output == NULL) {
        ma_decoder_uninit(&decoder);
        return MA_OUT_OF_MEMORY;
    }
    ma_uint64 readFrames = 0;
    status = ma_decoder_read_pcm_frames(&decoder, output, requestedFrames, &readFrames);
    ma_decoder_uninit(&decoder);
    if (status != MA_SUCCESS && status != MA_AT_END) {
        free(output);
        return status;
    }
    if (readFrames == 0 || readFrames > maxFrames) {
        free(output);
        return readFrames == 0 ? MA_INVALID_FILE : MA_TOO_BIG;
    }
    *samples = output;
    *frameCount = readFrames;
    return MA_SUCCESS;
}

RM_EXPORT void RM_CALL rm_free(void* memory)
{
    free(memory);
}
