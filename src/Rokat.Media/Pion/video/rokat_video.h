#ifndef ROKAT_VIDEO_H
#define ROKAT_VIDEO_H

#include <stdint.h>

#ifdef _WIN32
#define ROKAT_VIDEO_API __declspec(dllexport)
#else
#define ROKAT_VIDEO_API __attribute__((visibility("default")))
#endif

/* Each context belongs to one track. Calls on a context are serialized by its caller. */
/* fps is the active encoder target; profile_fps is the configured publication frame rate. */
ROKAT_VIDEO_API void *rokat_video_encoder_open_profile(int input_width, int input_height, int input_format,
    int width, int height, int fps, int profile_fps, int bitrate_kbps, int scalable, int force_cpu, int codec);
/* length includes any readable tail padding. repeated denotes identical pixels to this encoder's last output. */
/* encode returns packet count, 0 for an intentional codec skip, -1 for failure, or -2 for a safely dropped over-budget CPU screen frame. */
/* A positive keyframe_size_limit permits a larger libaom keyframe. The output flag is set only when it uses the extra space. */
ROKAT_VIDEO_API int rokat_video_encoder_encode_frame(void *context, const uint8_t *pixels,
    int length, int stride, int force_keyframe, int repeated, int64_t timestamp_ms,
    int keyframe_size_limit, int *used_keyframe_headroom);
typedef enum {
  ROKAT_VIDEO_NVENC = 0,
  ROKAT_VIDEO_AMF = 1,
  ROKAT_VIDEO_LIBAOM = 2,
  ROKAT_VIDEO_H264_NVENC = 3,
  ROKAT_VIDEO_H264_AMF = 4,
  ROKAT_VIDEO_H264_MF = 5,
  ROKAT_VIDEO_AV1_MF = 6,
  ROKAT_VIDEO_LIBOPENH264 = 7
} RokatVideoEncoderBackend;
typedef enum {
  ROKAT_VIDEO_CODEC_AV1 = 0,
  ROKAT_VIDEO_CODEC_H264 = 1
} RokatVideoCodec;
ROKAT_VIDEO_API int rokat_video_encoder_backend(void *context);
/* Opens and closes a real hardware encoder session for the requested codec. */
ROKAT_VIDEO_API int rokat_video_encoder_has_hardware(int codec);
/* Quantizer for the last completed screen frame: AV1 qindex (0..255), or -1 when unavailable. */
ROKAT_VIDEO_API int rokat_video_encoder_last_qp(void *context);
typedef enum {
  ROKAT_VIDEO_ENCODE_ERROR_NONE = 0,
  ROKAT_VIDEO_ENCODE_ERROR_INVALID_CAPTURE = 1,
  ROKAT_VIDEO_ENCODE_ERROR_CONVERSION_FAILED = 2,
  ROKAT_VIDEO_ENCODE_ERROR_BACKEND_UNAVAILABLE = 3,
  ROKAT_VIDEO_ENCODE_ERROR_SEND_FRAME_FAILED = 4,
  ROKAT_VIDEO_ENCODE_ERROR_PACKET_UNAVAILABLE = 5,
  ROKAT_VIDEO_ENCODE_ERROR_PACKET_INVALID = 6,
  ROKAT_VIDEO_ENCODE_ERROR_KEYFRAME_MISSING = 7
} RokatVideoEncodeError;
/* A CPU screen frame exceeded its transport budget and was dropped. The next emitted frame starts a new reference chain. */
#define ROKAT_VIDEO_ENCODE_BUDGET_REJECTED (-2)
ROKAT_VIDEO_API int rokat_video_encoder_last_error(void *context, int *native_status, int *backend);
ROKAT_VIDEO_API int rokat_video_encoder_take_recovery(void *context, int *native_status, int *backend);
/* Returns 0 on failure, 1 when CPU libaom updates in place, and 2 when GPU reconfiguration requires a keyframe. */
ROKAT_VIDEO_API int rokat_video_encoder_reset_rate(void *context, int fps, int bitrate_kbps);
/* The data is owned by the encoder until its next encode call or destruction. */
ROKAT_VIDEO_API const uint8_t *rokat_video_encoder_packet(void *context, int index,
    int *length, int *temporal, int *flags);
ROKAT_VIDEO_API void rokat_video_encoder_destroy(void *context);

ROKAT_VIDEO_API void *rokat_video_decoder_create(int width, int height, int max_pixels, int codec);
/* Submit and read report a damaged sample separately from fatal errors (-1) and no output yet (0).
   A receiver with keyframe feedback should wait for a new keyframe and recreate the decoder. */
#define ROKAT_VIDEO_DECODE_INVALID_DATA (-2)
ROKAT_VIDEO_API int rokat_video_decoder_submit(void *context, const uint8_t *data, int length);
typedef struct {
  int width, height;
  int source_width, source_height;
} RokatDecodedPicture;
/* Drain to 0 before submitting another packet. The returned decoded frame must be copied before the next read. */
ROKAT_VIDEO_API int rokat_video_decoder_read(void *context, RokatDecodedPicture *picture);
/* Converts the pending frame directly to caller-owned BGRA storage, then releases the decoded frame. */
ROKAT_VIDEO_API int rokat_video_decoder_copy_frame(void *context, uint8_t *pixels, int capacity, int stride);
ROKAT_VIDEO_API void rokat_video_decoder_destroy(void *context);

#endif
