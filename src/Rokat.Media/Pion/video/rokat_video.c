#include "rokat_video.h"

#include <aom/aom_encoder.h>
#include <aom/aom_image.h>
#include <aom/aomcx.h>
#include <libavcodec/avcodec.h>
#include <libavutil/avutil.h>
#include <libavutil/common.h>
#include <libavutil/cpu.h>
#include <libavutil/imgutils.h>
#include <libavutil/intreadwrite.h>
#include <libavutil/opt.h>
#include <libavutil/time.h>
#include <libswscale/swscale.h>
#include <wels/codec_api.h>

#include <errno.h>
#include <limits.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define SPATIAL_LAYERS 3
#define TEMPORAL_LAYERS 3
#define MAX_PACKET_SIZE (1024 * 1024)
#define MAX_SCREEN_PACKET_SIZE (7 * 1024 * 1024)
#define MAX_DECODE_PACKET_SIZE (8 * 1024 * 1024)
#define MAX_CAPTURE_PIXELS (64 * 1024 * 1024)
#define AMF_PACKET_TIMEOUT_US 100000

typedef struct {
  AVCodecContext *codec;
  ISVCEncoder *openh264;
  struct SwsContext *scaler;
  AVFrame *input;
  AVFrame *scaled;
  AVFrame *canvas;
  AVFrame *nv12;
  AVPacket *packets[SPATIAL_LAYERS];
  int flags[SPATIAL_LAYERS];
  int count;
  int output_width;
  int output_height;
  int codec_id;
  int temporal_id;
  int scalable;
  int backend;
  int bitrate_kbps;
  int bitrate_probe_pending;
  uint8_t *h264_parameter_sets[2];
  int h264_parameter_set_lengths[2];
  int h264_nal_length_size;
  int h264_length_prefixed;
  int cpu_canvas_valid;
  int amf_qp_stats;
  int amf_planar_only;
  int nvenc_reports_qindex;
  int last_quantizer;
  int openh264_fps;
  int screen_motion;
  int openh264_force_pending;
  int openh264_budget_pending;
  int64_t frame_budget_inter_recode_after_us;
  int encode_error;
  int encode_error_status;
  int encode_error_backend;
  int recovery_error;
  int recovery_error_status;
  int recovery_error_backend;
  int64_t pts;
  uint64_t temporal_frame;
  aom_codec_ctx_t aom;
  aom_codec_enc_cfg_t config;
  int aom_open;
} VideoEncoder;

typedef struct {
  AVCodecContext *codec;
  struct SwsContext *scaler;
  AVFrame *decoded;
  int viewport_width;
  int viewport_height;
  int frame_pending;
  int frame_width;
  int frame_height;
  AVPacket *packet;
} VideoDecoder;

static void report_error(const char *message) {
  fprintf(stderr, "rokat-video: %s\n", message);
}

static AVFrame *allocate_frame(enum AVPixelFormat format, int width, int height) {
  AVFrame *frame = av_frame_alloc();
  if (!frame) return NULL;
  frame->format = format;
  frame->width = width;
  frame->height = height;
  if (av_frame_get_buffer(frame, 32) < 0) av_frame_free(&frame);
  return frame;
}

static int encode_spatial_layer(VideoEncoder *encoder, const aom_image_t *image, unsigned spatial_id, unsigned temporal_id,
                                int force_keyframe) {
  aom_svc_layer_id_t layer_id = {.spatial_layer_id = (int)spatial_id, .temporal_layer_id = (int)temporal_id};
  aom_codec_iter_t iterator = NULL;
  const aom_codec_cx_pkt_t *packet;
  AVPacket *output = encoder->packets[spatial_id];
  /* libaom builds one temporal unit across calls sharing a PTS. */
  const aom_enc_frame_flags_t flags =
      force_keyframe && spatial_id == 0 ? AOM_EFLAG_FORCE_KF : 0;
  if (aom_codec_control(&encoder->aom, AV1E_SET_SVC_LAYER_ID, &layer_id) != AOM_CODEC_OK ||
      aom_codec_encode(&encoder->aom, image, encoder->pts, 1, flags) != AOM_CODEC_OK)
    return 0;

  while ((packet = aom_codec_get_cx_data(&encoder->aom, &iterator)) != NULL) {
    if (packet->kind != AOM_CODEC_CX_FRAME_PKT) continue;
    if (output->size || !packet->data.frame.sz || packet->data.frame.sz > MAX_PACKET_SIZE ||
        av_new_packet(output, (int)packet->data.frame.sz) < 0)
      return 0;
    memcpy(output->data, packet->data.frame.buf, packet->data.frame.sz);
    encoder->flags[spatial_id] = (packet->data.frame.flags & AOM_FRAME_IS_KEY ? 1 : 0) |
        (spatial_id == SPATIAL_LAYERS - 1 ? 2 : 0);
  }
  return output->size > 0;
}

static unsigned temporal_id_for_frame(uint64_t frame_index) {
  static const unsigned pattern[4] = {0, 2, 1, 2};
  return pattern[frame_index % 4];
}

static int configure_encoder(aom_codec_enc_cfg_t *configuration,
                             unsigned width, unsigned height, unsigned fps,
                             unsigned bitrate_kbps) {
  const aom_codec_iface_t *interface = aom_codec_av1_cx();
  if (aom_codec_enc_config_default(interface, configuration,
                                   AOM_USAGE_REALTIME) != AOM_CODEC_OK) {
    report_error("could not load libaom realtime defaults");
    return 0;
  }
  configuration->g_w = width;
  configuration->g_h = height;
  configuration->g_timebase.num = 1;
  configuration->g_timebase.den = (int)fps;
  configuration->g_threads = 2;
  configuration->g_lag_in_frames = 0;
  configuration->rc_end_usage = AOM_CBR;
  configuration->rc_target_bitrate = bitrate_kbps;
  configuration->rc_min_quantizer = 2;
  configuration->rc_max_quantizer = 56;
  configuration->rc_undershoot_pct = 50;
  configuration->rc_overshoot_pct = 50;
  configuration->rc_buf_initial_sz = 500;
  configuration->rc_buf_optimal_sz = 600;
  configuration->rc_buf_sz = 1000;
  configuration->rc_dropframe_thresh = 0;
  configuration->rc_resize_mode = 0;
  configuration->kf_mode = AOM_KF_AUTO;
  configuration->kf_min_dist = 0;
  configuration->kf_max_dist = fps * 2;
  configuration->kf_max_dist -= configuration->kf_max_dist % 4;
  if (configuration->kf_max_dist < 4) configuration->kf_max_dist = 4;
  return 1;
}

static int initialize_encoder(aom_codec_ctx_t *encoder,
                             const aom_codec_enc_cfg_t *configuration,
                             unsigned bitrate_kbps) {
  aom_svc_params_t layers;
  unsigned spatial_bitrate[SPATIAL_LAYERS];
  unsigned spatial_id, temporal_id;
  unsigned cpu_used = 8;
  unsigned row_multithreading = 1;
  aom_codec_err_t error =
      aom_codec_enc_init(encoder, aom_codec_av1_cx(), configuration, 0);
  if (error != AOM_CODEC_OK) {
    fprintf(stderr, "rokat-video: encoder initialization failed: %s\n",
            aom_codec_err_to_string(error));
    return 0;
  }

  memset(&layers, 0, sizeof(layers));
  layers.number_spatial_layers = SPATIAL_LAYERS;
  layers.number_temporal_layers = TEMPORAL_LAYERS;
  layers.scaling_factor_num[0] = 1;
  layers.scaling_factor_den[0] = 4;
  layers.scaling_factor_num[1] = 1;
  layers.scaling_factor_den[1] = 2;
  layers.scaling_factor_num[2] = 1;
  layers.scaling_factor_den[2] = 1;
  layers.framerate_factor[0] = 4;
  layers.framerate_factor[1] = 2;
  layers.framerate_factor[2] = 1;
  spatial_bitrate[0] = bitrate_kbps * 20 / 100;
  spatial_bitrate[1] = bitrate_kbps * 30 / 100;
  spatial_bitrate[2] = bitrate_kbps - spatial_bitrate[0] - spatial_bitrate[1];
  for (spatial_id = 0; spatial_id < SPATIAL_LAYERS; ++spatial_id) {
    for (temporal_id = 0; temporal_id < TEMPORAL_LAYERS; ++temporal_id) {
      const unsigned index = spatial_id * TEMPORAL_LAYERS + temporal_id;
      const unsigned percent[3] = {25, 50, 100};
      layers.max_quantizers[index] = configuration->rc_max_quantizer;
      layers.min_quantizers[index] = configuration->rc_min_quantizer;
      layers.layer_target_bitrate[index] =
          (int)(spatial_bitrate[spatial_id] * percent[temporal_id] / 100);
    }
  }
  if (aom_codec_control(encoder, AV1E_SET_SVC_PARAMS, &layers) !=
      AOM_CODEC_OK) {
    fprintf(stderr, "rokat-video: SVC configuration failed: %s\n",
            aom_codec_error(encoder));
    aom_codec_destroy(encoder);
    return 0;
  }
  if (aom_codec_control(encoder, AOME_SET_CPUUSED, (int)cpu_used) !=
          AOM_CODEC_OK ||
      aom_codec_control(encoder, AV1E_SET_ROW_MT, row_multithreading) !=
          AOM_CODEC_OK) {
    fprintf(stderr, "rokat-video: realtime encoder tuning failed: %s\n",
            aom_codec_error(encoder));
    aom_codec_destroy(encoder);
    return 0;
  }
  return 1;
}

static int screen_frame_budget_ms(int fps) {
  /* Allow three frame intervals of the target bitrate, up to 150 ms on slow profiles. */
  return FFMIN(3000 / fps, 150);
}

static int screen_frame_budget_bits(int bitrate_kbps, int fps) {
  return bitrate_kbps * screen_frame_budget_ms(fps);
}

static int screen_frame_budget_percent(int fps) {
  return screen_frame_budget_ms(fps) * fps / 10;
}

static int screen_frame_budget_bytes(int bitrate_kbps, int fps) {
  return FFMAX(1, screen_frame_budget_bits(bitrate_kbps, fps) / 8);
}

static int screen_recode_bitrate_kbps(const VideoEncoder *encoder) {
  return FFMAX(1, encoder->bitrate_kbps / 5);
}

static int screen_inter_recode_allowed(VideoEncoder *encoder) {
  int64_t now = av_gettime_relative();
  if (now < encoder->frame_budget_inter_recode_after_us) return 0;
  encoder->frame_budget_inter_recode_after_us = now + 500000;
  return 1;
}

static const char *hardware_encoder_name(int codec_id, int backend) {
  if (codec_id == ROKAT_VIDEO_CODEC_AV1) {
    if (backend == ROKAT_VIDEO_NVENC) return "av1_nvenc";
    if (backend == ROKAT_VIDEO_AMF) return "av1_amf";
    if (backend == ROKAT_VIDEO_AV1_MF) return "av1_mf";
  } else if (codec_id == ROKAT_VIDEO_CODEC_H264) {
    if (backend == ROKAT_VIDEO_H264_NVENC) return "h264_nvenc";
    if (backend == ROKAT_VIDEO_H264_AMF) return "h264_amf";
    if (backend == ROKAT_VIDEO_H264_MF) return "h264_mf";
  }
  return NULL;
}

static int is_screen_amf(int backend) {
  return backend == ROKAT_VIDEO_AMF || backend == ROKAT_VIDEO_H264_AMF;
}

static AVCodecContext *try_open_screen_hardware_codec(const AVFrame *frame, int fps, int bitrate_kbps,
                                                       int codec_id, int backend, int tiled_av1) {
  const char *name = hardware_encoder_name(codec_id, backend);
  const AVCodec *codec = name ? avcodec_find_encoder_by_name(name) : NULL;
  if (!codec) return NULL;
  AVCodecContext *context = avcodec_alloc_context3(codec);
  if (!context) return NULL;
  context->width = frame->width;
  context->height = frame->height;
  context->pix_fmt = frame->format;
  if (is_screen_amf(backend) && frame->format == AV_PIX_FMT_YUV420P) {
    // Match swscale's limited-range BT.601 conversion when AMF receives planar pixels.
    context->colorspace = AVCOL_SPC_SMPTE170M;
    context->color_range = AVCOL_RANGE_MPEG;
  }
  if (codec_id == ROKAT_VIDEO_CODEC_H264) {
    context->profile = AV_PROFILE_H264_CONSTRAINED_BASELINE;
    context->level = 52;
  }
  context->time_base = (AVRational){1, fps};
  context->framerate = (AVRational){fps, 1};
  /* AMF uses zero for a first-frame-only GOP. FFmpeg maps zero to all-intra on NVENC. */
  context->gop_size = backend == ROKAT_VIDEO_AMF || backend == ROKAT_VIDEO_H264_AMF ? 0 : INT_MAX;
  context->bit_rate = (int64_t)bitrate_kbps * 1000;
  context->rc_min_rate = context->bit_rate;
  context->rc_max_rate = context->bit_rate;
  context->rc_buffer_size = screen_frame_budget_bits(bitrate_kbps, fps);
  context->max_b_frames = 0;
  if (backend == ROKAT_VIDEO_AV1_MF || backend == ROKAT_VIDEO_H264_MF) {
    if (av_opt_set_int(context->priv_data, "hw_encoding", 1, 0) < 0 ||
        av_opt_set(context->priv_data, "scenario", "display_remoting", 0) < 0 ||
        av_opt_set(context->priv_data, "rate_control", "cbr", 0) < 0) goto fail;
    context->flags |= AV_CODEC_FLAG_LOW_DELAY;
  } else if (backend == ROKAT_VIDEO_NVENC || backend == ROKAT_VIDEO_H264_NVENC) {
    if (av_opt_set(context->priv_data, "preset", "p3", 0) < 0 ||
        av_opt_set(context->priv_data, "tune", "ull", 0) < 0 ||
        av_opt_set(context->priv_data, "rc", "cbr", 0) < 0 ||
        av_opt_set_int(context->priv_data, "delay", 0, 0) < 0 ||
        av_opt_set_int(context->priv_data, "rc-lookahead", 0, 0) < 0 ||
        av_opt_set_int(context->priv_data, "forced-idr", 1, 0) < 0 ||
        av_opt_set_int(context->priv_data, "zerolatency", 1, 0) < 0)
      goto fail;
    if (tiled_av1 &&
        (av_opt_set_int(context->priv_data, "tile-columns", 2, 0) < 0 ||
         av_opt_set_int(context->priv_data, "tile-rows", 2, 0) < 0))
      goto fail;
    if (backend == ROKAT_VIDEO_H264_NVENC &&
        (av_opt_set(context->priv_data, "profile", "baseline", 0) < 0 ||
         av_opt_set(context->priv_data, "level", "5.2", 0) < 0 ||
         av_opt_set(context->priv_data, "coder", "cavlc", 0) < 0))
      goto fail;
  } else {
    context->flags |= AV_CODEC_FLAG_LOW_DELAY;
    if (av_opt_set(context->priv_data, "usage", "ultralowlatency", 0) < 0 ||
        av_opt_set(context->priv_data, "rc", "cbr", 0) < 0 ||
        av_opt_set_int(context->priv_data, "preanalysis", 0, 0) < 0 ||
        av_opt_set_int(context->priv_data, "forced_idr", 1, 0) < 0)
      goto fail;
    if (backend == ROKAT_VIDEO_AMF && av_opt_set_int(context->priv_data, "bf", 0, 0) < 0)
      goto fail;
    if (backend == ROKAT_VIDEO_H264_AMF &&
        (av_opt_set(context->priv_data, "profile", "constrained_baseline", 0) < 0 ||
         av_opt_set_int(context->priv_data, "level", 52, 0) < 0 ||
         av_opt_set_int(context->priv_data, "header_spacing", 1, 0) < 0))
      goto fail;
  }
  if (avcodec_open2(context, codec, NULL) >= 0) return context;

fail:
  avcodec_free_context(&context);
  return NULL;
}

static AVCodecContext *open_screen_hardware_codec(const AVFrame *frame, int fps, int bitrate_kbps,
                                                   int codec_id, int backend) {
  if (backend == ROKAT_VIDEO_NVENC && FFMIN(frame->width, frame->height) >= 1440 &&
      FFMAX(frame->width, frame->height) >= 2560) {
    // Let low-delay AV1 decoders process large screen frames in parallel within one frame.
    AVCodecContext *tiled = try_open_screen_hardware_codec(frame, fps, bitrate_kbps, codec_id, backend, 1);
    if (tiled) return tiled;
  }
  // Keep the same hardware backend if the driver cannot open an explicit tile layout.
  return try_open_screen_hardware_codec(frame, fps, bitrate_kbps, codec_id, backend, 0);
}

static ISVCEncoder *create_screen_openh264(const VideoEncoder *encoder, int fps, int bitrate_kbps) {
  ISVCEncoder *openh264 = NULL;
  if (WelsCreateSVCEncoder(&openh264) != 0 || !openh264) return NULL;
  SEncParamExt parameters;
  if ((*openh264)->GetDefaultParams(openh264, &parameters) != 0) goto fail;
  parameters.iUsageType = encoder->screen_motion ? CAMERA_VIDEO_REAL_TIME : SCREEN_CONTENT_REAL_TIME;
  parameters.iPicWidth = encoder->output_width;
  parameters.iPicHeight = encoder->output_height;
  parameters.iTargetBitrate = bitrate_kbps * 1000;
  parameters.iMaxBitrate = UNSPECIFIED_BIT_RATE;
  parameters.iRCMode = RC_BITRATE_MODE;
  parameters.iIdrBitrateRatio = screen_frame_budget_percent(fps);
  parameters.iComplexityMode = LOW_COMPLEXITY;
  if (!encoder->screen_motion) {
    /* Allow Rokat's static-frame convergence threshold while retaining the screen preset's upper bound. */
    parameters.iMinQp = 24;
    parameters.iMaxQp = 35;
  }
  parameters.fMaxFrameRate = (float)fps;
  /* Preserve frame cadence when OpenH264 exceeds its short-term bitrate budget. */
  parameters.bEnableFrameSkip = false;
  /* Match the libwebrtc H.264 default keyframe interval. */
  parameters.uiIntraPeriod = 3000;
  parameters.eSpsPpsIdStrategy = SPS_LISTING;
  int pixels = encoder->output_width * encoder->output_height;
  int thread_limit = pixels >= 1920 * 1080 ? 4 : pixels > 640 * 480 ? 2 : 1;
  /* OpenH264's bitrate control can require four macroblock rows per slice. */
  int macroblock_rows = (encoder->output_height + 15) / 16;
  int slice_limit = FFMAX(1, macroblock_rows / 4);
  int threads = encoder->screen_motion ? av_clip(av_cpu_count(), 1, FFMIN(thread_limit, slice_limit)) : 1;
  parameters.iMultipleThreadIdc = (unsigned short)threads;
  parameters.iSpatialLayerNum = 1;
  parameters.iTemporalLayerNum = 1;
  parameters.sSpatialLayers[0].iVideoWidth = encoder->output_width;
  parameters.sSpatialLayers[0].iVideoHeight = encoder->output_height;
  parameters.sSpatialLayers[0].fFrameRate = (float)fps;
  parameters.sSpatialLayers[0].uiProfileIdc = PRO_BASELINE;
  parameters.sSpatialLayers[0].uiLevelIdc = LEVEL_5_2;
  parameters.sSpatialLayers[0].iSpatialBitrate = bitrate_kbps * 1000;
  parameters.sSpatialLayers[0].iMaxSpatialBitrate = UNSPECIFIED_BIT_RATE;
  parameters.sSpatialLayers[0].sSliceArgument.uiSliceMode = threads > 1 ? SM_FIXEDSLCNUM_SLICE : SM_SINGLE_SLICE;
  parameters.sSpatialLayers[0].sSliceArgument.uiSliceNum = (unsigned int)threads;
  if ((*openh264)->InitializeExt(openh264, &parameters) != 0) goto fail;
  int video_format = videoFormatI420;
  if ((*openh264)->SetOption(openh264, ENCODER_OPTION_DATAFORMAT, &video_format) != 0) goto fail;
  return openh264;

fail:
  WelsDestroySVCEncoder(openh264);
  return NULL;
}

static int set_openh264_bitrate(ISVCEncoder *openh264, int bitrate_kbps) {
  SBitrateInfo bitrate = {.iLayer = SPATIAL_LAYER_ALL, .iBitrate = bitrate_kbps * 1000};
  return (*openh264)->SetOption(openh264, ENCODER_OPTION_BITRATE, &bitrate) == 0;
}

static void clear_h264_parameter_sets(VideoEncoder *encoder) {
  for (int index = 0; index < 2; index++) {
    free(encoder->h264_parameter_sets[index]);
    encoder->h264_parameter_sets[index] = NULL;
    encoder->h264_parameter_set_lengths[index] = 0;
  }
  encoder->h264_nal_length_size = 4;
  encoder->h264_length_prefixed = 0;
}

static int cache_h264_parameter_set(VideoEncoder *encoder, const uint8_t *data, int length) {
  if (length < 1) return 0;
  int nal_type = data[0] & 0x1f;
  if (nal_type != 7 && nal_type != 8) return 1;
  if (nal_type == 7 &&
      (length < 4 || data[1] != 66 || (data[2] & 0x4f) != 0x40 || data[3] > 52))
    return 0;
  int index = nal_type - 7;
  int total = length + 4;
  uint8_t *copy = malloc((size_t)total);
  if (!copy) return 0;
  copy[0] = 0; copy[1] = 0; copy[2] = 0; copy[3] = 1;
  memcpy(copy + 4, data, (size_t)length);
  free(encoder->h264_parameter_sets[index]);
  encoder->h264_parameter_sets[index] = copy;
  encoder->h264_parameter_set_lengths[index] = total;
  return 1;
}

static int annexb_start_code(const uint8_t *data, int length, int from, int *prefix) {
  for (int index = from; index + 3 <= length; index++) {
    if (data[index] || data[index + 1]) continue;
    if (data[index + 2] == 1) { *prefix = 3; return index; }
    if (index + 4 <= length && !data[index + 2] && data[index + 3] == 1) {
      *prefix = 4;
      return index;
    }
  }
  return -1;
}

static int update_h264_annexb_parameter_sets(VideoEncoder *encoder, const uint8_t *data,
                                              int length, int present[2], int *contains_idr) {
  int prefix = 0;
  int position = annexb_start_code(data, length, 0, &prefix);
  if (position < 0) return 0;
  while (position >= 0) {
    int nal_start = position + prefix;
    int next_prefix = 0;
    int next = annexb_start_code(data, length, nal_start, &next_prefix);
    int nal_end = next < 0 ? length : next;
    if (nal_end <= nal_start) return 0;
    int type = data[nal_start] & 0x1f;
    if (type == 7 || type == 8) {
      if (!cache_h264_parameter_set(encoder, data + nal_start, nal_end - nal_start)) return 0;
      if (!*contains_idr) present[type - 7] = 1;
    }
    if (type == 5) *contains_idr = 1;
    position = next;
    prefix = next_prefix;
  }
  return 1;
}

static int update_h264_extradata(VideoEncoder *encoder, const uint8_t *data, int length) {
  if (!data || length <= 0) return 1;
  if (data[0] != 1) {
    int present[2] = {0, 0};
    int contains_idr = 0;
    return update_h264_annexb_parameter_sets(encoder, data, length, present, &contains_idr);
  }
  if (length < 7) return 0;
  encoder->h264_nal_length_size = (data[4] & 3) + 1;
  encoder->h264_length_prefixed = 1;
  int offset = 6;
  int sps_count = data[5] & 0x1f;
  for (int i = 0; i < sps_count; i++) {
    if (offset + 2 > length) return 0;
    int nal_length = AV_RB16(data + offset); offset += 2;
    if (nal_length < 1 || nal_length > length - offset ||
        !cache_h264_parameter_set(encoder, data + offset, nal_length)) return 0;
    offset += nal_length;
  }
  if (offset >= length) return 0;
  int pps_count = data[offset++];
  for (int i = 0; i < pps_count; i++) {
    if (offset + 2 > length) return 0;
    int nal_length = AV_RB16(data + offset); offset += 2;
    if (nal_length < 1 || nal_length > length - offset ||
        !cache_h264_parameter_set(encoder, data + offset, nal_length)) return 0;
    offset += nal_length;
  }
  return 1;
}

static int convert_h264_packet_to_annexb(VideoEncoder *encoder, AVPacket *packet) {
  int prefix = 0;
  int probe_size = packet->size < 7 ? packet->size : 7;
  int position = annexb_start_code(packet->data, probe_size, 0, &prefix);
  if (!encoder->h264_length_prefixed && position >= 0 && position <= 3) {
    for (int i = 0; i < position; i++) if (packet->data[i]) return 0;
    return 1;
  }
  int length_size = encoder->h264_nal_length_size;
  if (length_size < 1 || length_size > 4) goto invalid_packet;
  int input = 0, output_size = 0;
  while (input < packet->size) {
    if (input + length_size > packet->size) goto invalid_packet;
    unsigned nal_length = 0;
    for (int i = 0; i < length_size; i++) nal_length = (nal_length << 8) | packet->data[input++];
    if (!nal_length || nal_length > (unsigned)(packet->size - input) ||
        output_size > MAX_SCREEN_PACKET_SIZE - 4 - (int)nal_length) goto invalid_packet;
    output_size += 4 + (int)nal_length;
    input += (int)nal_length;
  }
  if (input != packet->size || output_size <= 0) goto invalid_packet;
  AVPacket *converted = av_packet_alloc();
  if (!converted || av_new_packet(converted, output_size) < 0 ||
      av_packet_copy_props(converted, packet) < 0) {
    av_packet_free(&converted);
    return 0;
  }
  input = 0;
  int output = 0;
  while (input < packet->size) {
    unsigned nal_length = 0;
    for (int i = 0; i < length_size; i++) nal_length = (nal_length << 8) | packet->data[input++];
    converted->data[output++] = 0; converted->data[output++] = 0;
    converted->data[output++] = 0; converted->data[output++] = 1;
    memcpy(converted->data + output, packet->data + input, nal_length);
    output += (int)nal_length;
    input += (int)nal_length;
  }
  av_packet_unref(packet);
  av_packet_move_ref(packet, converted);
  av_packet_free(&converted);
  return 1;

invalid_packet:
  if (position >= 0 && position <= 3) {
    for (int i = 0; i < position; i++) if (packet->data[i]) return 0;
    return 1;
  }
  return 0;
}

static int ensure_h264_packet_headers(VideoEncoder *encoder, AVPacket *packet) {
  int requested_key = !!(packet->flags & AV_PKT_FLAG_KEY);
  int present[2] = {0, 0};
  int contains_idr = 0;
  if (!convert_h264_packet_to_annexb(encoder, packet) ||
      !update_h264_annexb_parameter_sets(encoder, packet->data, packet->size, present, &contains_idr))
    return 0;
  if (requested_key && !contains_idr) return 0;
  if (!contains_idr) return 1;
  if ((!present[0] && !encoder->h264_parameter_sets[0]) ||
      (!present[1] && !encoder->h264_parameter_sets[1])) return 0;
  int prefix_length = 0;
  if (!present[0] || !present[1])
    prefix_length = encoder->h264_parameter_set_lengths[0] + encoder->h264_parameter_set_lengths[1];
  if (prefix_length) {
    if (!encoder->h264_parameter_sets[0] || !encoder->h264_parameter_sets[1] ||
        packet->size > MAX_SCREEN_PACKET_SIZE - prefix_length || av_grow_packet(packet, prefix_length) < 0)
      return 0;
    int original = packet->size - prefix_length;
    memmove(packet->data + prefix_length, packet->data, (size_t)original);
    int offset = 0;
    for (int index = 0; index < 2; index++) {
      int set_length = encoder->h264_parameter_set_lengths[index];
      memcpy(packet->data + offset, encoder->h264_parameter_sets[index], (size_t)set_length);
      offset += set_length;
    }
  }
  packet->flags |= AV_PKT_FLAG_KEY;
  return 1;
}

static int open_screen_aom(VideoEncoder *encoder, int fps, int bitrate_kbps) {
  aom_codec_ctx_t *aom = &encoder->aom;
  aom_codec_enc_cfg_t *cfg = &encoder->config;
  if (aom_codec_enc_config_default(aom_codec_av1_cx(), cfg, AOM_USAGE_REALTIME) != AOM_CODEC_OK)
    return 0;

  int pixels = encoder->output_width * encoder->output_height;
  int thread_limit = pixels <= 1280 * 720 ? 4 : pixels <= 2560 * 1440 ? 8 : 12;
  int cores = av_cpu_count();
  if (cores < 1) cores = 1;
  cfg->g_threads = (unsigned)(cores < thread_limit ? cores : thread_limit);
  cfg->g_w = (unsigned)encoder->output_width;
  cfg->g_h = (unsigned)encoder->output_height;
  cfg->g_timebase = (aom_rational_t){1, fps};
  cfg->g_lag_in_frames = 0;
  cfg->rc_end_usage = AOM_CBR;
  cfg->rc_target_bitrate = (unsigned)bitrate_kbps;
  cfg->rc_min_quantizer = 10;
  cfg->rc_max_quantizer = 52;
  cfg->rc_buf_initial_sz = cfg->rc_buf_optimal_sz = 600;
  cfg->rc_buf_sz = 1000;
  cfg->rc_dropframe_thresh = 0;
  cfg->kf_mode = AOM_KF_DISABLED;
  /* Keep the positive RTC default. Zero selects all-intra even with auto placement disabled. */
  if (aom_codec_enc_init(aom, aom_codec_av1_cx(), cfg, 0) != AOM_CODEC_OK) return 0;

  unsigned minimum_threads = pixels > 2560 * 1440 ? 4u : 2u;
  int fast_screen = cfg->g_threads >= minimum_threads && cfg->g_w >= 256 && cfg->g_h >= 256;
  /* libaom expresses the frame budget as a percentage of its average frame size. */
  unsigned frame_budget_pct = (unsigned)screen_frame_budget_percent(fps);
  if (aom_codec_control(aom, AOME_SET_CPUUSED, fast_screen ? 11 : 8) != AOM_CODEC_OK ||
      aom_codec_control(aom, AV1E_SET_ROW_MT, 1u) != AOM_CODEC_OK ||
      aom_codec_control(aom, AOME_SET_MAX_INTRA_BITRATE_PCT, frame_budget_pct) != AOM_CODEC_OK ||
      aom_codec_control(aom, AV1E_SET_MAX_INTER_BITRATE_PCT, frame_budget_pct) != AOM_CODEC_OK)
    goto fail;
  if (fast_screen &&
      (aom_codec_control(aom, AV1E_SET_TUNE_CONTENT, AOM_CONTENT_SCREEN) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_AUTO_TILES, 1u) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_AQ_MODE, 3u) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_ENABLE_PALETTE, 1) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_ENABLE_TPL_MODEL, 0u) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_ENABLE_ORDER_HINT, 0) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_ENABLE_OBMC, 0u) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_ENABLE_WARPED_MOTION, 0) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_ENABLE_GLOBAL_MOTION, 0) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_ENABLE_REF_FRAME_MVS, 0) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_ENABLE_CFL_INTRA, 0) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_ENABLE_SMOOTH_INTRA, 0) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_ENABLE_FILTER_INTRA, 0) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_ENABLE_INTRABC, 0) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_ENABLE_RESTORATION, 0u) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_DISABLE_TRELLIS_QUANT, 1u) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_COEFF_COST_UPD_FREQ, 3u) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_MODE_COST_UPD_FREQ, 3u) != AOM_CODEC_OK ||
       aom_codec_control(aom, AV1E_SET_MV_COST_UPD_FREQ, 3u) != AOM_CODEC_OK))
    goto fail;
  encoder->aom_open = 1;
  return 1;

fail:
  fprintf(stderr, "rokat-video: screen AV1 tuning failed: %s\n", aom_codec_error(aom));
  aom_codec_destroy(aom);
  return 0;
}

static int ensure_conversion_frames(VideoEncoder *encoder, int need_nv12) {
  AVFrame *input = encoder->input;
  AVFrame *canvas = encoder->canvas;
  if (!canvas) {
    canvas = allocate_frame(AV_PIX_FMT_YUV420P, encoder->output_width, encoder->output_height);
    if (!canvas) return 0;
    encoder->canvas = canvas;
  }
  if (need_nv12 && !encoder->nv12) {
    encoder->nv12 = allocate_frame(AV_PIX_FMT_NV12, encoder->output_width, encoder->output_height);
    if (!encoder->nv12) return 0;
  }

  int scaled_width = canvas->width;
  int scaled_height = canvas->height;
  if ((int64_t)input->width * canvas->height > (int64_t)input->height * canvas->width)
    scaled_height = (int)(((int64_t)input->height * canvas->width + input->width / 2) / input->width);
  else
    scaled_width = (int)(((int64_t)input->width * canvas->height + input->height / 2) / input->height);
  if (scaled_width < 1) scaled_width = 1;
  if (scaled_height < 1) scaled_height = 1;

  if (scaled_width != canvas->width || scaled_height != canvas->height) {
    if (!encoder->scaled) {
      encoder->scaled = allocate_frame(AV_PIX_FMT_YUV420P, scaled_width, scaled_height);
      if (!encoder->scaled) return 0;
    }
  }
  AVFrame *scaled = encoder->scaled ? encoder->scaled : canvas;
  if (!encoder->scaler) {
    encoder->scaler = sws_getContext(input->width, input->height, input->format,
        scaled->width, scaled->height, AV_PIX_FMT_YUV420P, SWS_BICUBIC, NULL, NULL, NULL);
    if (!encoder->scaler) return 0;
  }
  return 1;
}

static int set_screen_aom_bitrate(VideoEncoder *encoder, int bitrate_kbps) {
  aom_codec_enc_cfg_t updated = encoder->config;
  updated.rc_target_bitrate = (unsigned)bitrate_kbps;
  if (aom_codec_enc_config_set(&encoder->aom, &updated) != AOM_CODEC_OK) return 0;
  encoder->config = updated;
  return 1;
}

static AVFrame *screen_codec_frame(const VideoEncoder *encoder, int backend) {
  AVFrame *input = encoder->input;
  int accepts_packed_capture = backend == ROKAT_VIDEO_NVENC || backend == ROKAT_VIDEO_H264_NVENC ||
      (is_screen_amf(backend) && !encoder->amf_planar_only &&
       (input->format == AV_PIX_FMT_BGRA || input->format == AV_PIX_FMT_RGBA));
  if (accepts_packed_capture &&
      input->width == encoder->output_width &&
      input->height == encoder->output_height)
    return input;
  if (backend == ROKAT_VIDEO_AV1_MF || backend == ROKAT_VIDEO_H264_MF) return encoder->nv12;
  return encoder->canvas;
}

static int open_screen_encoder(VideoEncoder *encoder, int fps, int bitrate_kbps, int first_backend) {
  static const int av1_backends[] = {ROKAT_VIDEO_NVENC, ROKAT_VIDEO_AMF, ROKAT_VIDEO_AV1_MF,
      ROKAT_VIDEO_LIBAOM};
  static const int h264_backends[] = {ROKAT_VIDEO_H264_NVENC, ROKAT_VIDEO_H264_AMF,
      ROKAT_VIDEO_H264_MF, ROKAT_VIDEO_LIBOPENH264};
  const int *backends = encoder->codec_id == ROKAT_VIDEO_CODEC_AV1 ? av1_backends : h264_backends;
  const int backend_count = encoder->codec_id == ROKAT_VIDEO_CODEC_AV1
      ? (int)(sizeof(av1_backends) / sizeof(av1_backends[0]))
      : (int)(sizeof(h264_backends) / sizeof(h264_backends[0]));
  int start = 0;
  while (start < backend_count && backends[start] != first_backend) start++;
  for (int index = start; index < backend_count; index++) {
    int backend = backends[index];
    AVFrame *frame = screen_codec_frame(encoder, backend);
    if (!frame) {
      int need_nv12 = backend == ROKAT_VIDEO_AV1_MF || backend == ROKAT_VIDEO_H264_MF;
      if (!ensure_conversion_frames(encoder, need_nv12)) return 0;
      frame = screen_codec_frame(encoder, backend);
    }
    if (backend == ROKAT_VIDEO_LIBAOM) {
      if (!open_screen_aom(encoder, fps, bitrate_kbps)) return 0;
    } else if (backend == ROKAT_VIDEO_LIBOPENH264) {
      encoder->openh264 = create_screen_openh264(encoder, fps, bitrate_kbps);
      if (!encoder->openh264) continue;
      encoder->openh264_fps = fps;
      encoder->openh264_force_pending = 0;
      encoder->openh264_budget_pending = 0;
    } else {
      encoder->codec = open_screen_hardware_codec(frame, fps, bitrate_kbps, encoder->codec_id, backend);
      if (!encoder->codec && is_screen_amf(backend) && frame == encoder->input) {
        // Some drivers only accept planar input. Keep the same hardware encoder when possible.
        encoder->amf_planar_only = 1;
        if (!ensure_conversion_frames(encoder, 0)) return 0;
        frame = encoder->canvas;
        encoder->codec = open_screen_hardware_codec(frame, fps, bitrate_kbps, encoder->codec_id, backend);
      }
      if (!encoder->codec) continue;
    }
    encoder->backend = backend;
    if (frame != encoder->nv12) av_frame_free(&encoder->nv12);
    clear_h264_parameter_sets(encoder);
    if (encoder->codec_id == ROKAT_VIDEO_CODEC_H264 && encoder->codec &&
        encoder->codec->extradata_size > 0)
      (void)update_h264_extradata(encoder, encoder->codec->extradata,
          encoder->codec->extradata_size);
    encoder->pts = 0;
    encoder->last_quantizer = -1;
    encoder->cpu_canvas_valid = 0;
    encoder->amf_qp_stats = 0;
    encoder->nvenc_reports_qindex = 0;
    return 1;
  }
  return 0;
}

static int next_screen_backend(int codec_id, int backend) {
  if (codec_id == ROKAT_VIDEO_CODEC_AV1) {
    static const int backends[] = {ROKAT_VIDEO_NVENC, ROKAT_VIDEO_AMF, ROKAT_VIDEO_AV1_MF,
        ROKAT_VIDEO_LIBAOM};
    for (int index = 0; index + 1 < (int)(sizeof(backends) / sizeof(backends[0])); index++)
      if (backends[index] == backend) return backends[index + 1];
  } else {
    static const int backends[] = {ROKAT_VIDEO_H264_NVENC, ROKAT_VIDEO_H264_AMF,
        ROKAT_VIDEO_H264_MF, ROKAT_VIDEO_LIBOPENH264};
    for (int index = 0; index + 1 < (int)(sizeof(backends) / sizeof(backends[0])); index++)
      if (backends[index] == backend) return backends[index + 1];
  }
  return -1;
}

static int screen_backend_after_encode_failure(VideoEncoder *encoder, const AVFrame *frame) {
  if (is_screen_amf(encoder->backend) && frame == encoder->input) {
    encoder->amf_planar_only = 1;
    return encoder->backend;
  }
  return next_screen_backend(encoder->codec_id, encoder->backend);
}

void *rokat_video_encoder_open_profile(int input_width, int input_height, int input_format,
    int width, int height, int fps, int profile_fps, int bitrate_kbps, int scalable, int force_cpu, int codec_id) {
  if (input_width <= 0 || input_height <= 0 ||
      (int64_t)input_width * input_height > MAX_CAPTURE_PIXELS ||
      (input_format != 0 && input_format != 1) ||
      (codec_id != ROKAT_VIDEO_CODEC_AV1 && codec_id != ROKAT_VIDEO_CODEC_H264) ||
      (scalable && codec_id != ROKAT_VIDEO_CODEC_AV1) || width <= 0 || height <= 0 ||
      width > 7680 || height > 4320 || fps < 1 || fps > 60 || profile_fps < 1 || profile_fps > 60 ||
      bitrate_kbps < 1 || bitrate_kbps > 100000 ||
      (scalable && (width < 64 || height < 64 || width > 4096 || height > 4096 || width % 8 || height % 8 || bitrate_kbps < 64)))
    return NULL;

  VideoEncoder *encoder = calloc(1, sizeof(*encoder));
  if (!encoder) return NULL;
  encoder->scalable = scalable;
  /* Retain the configured content preset through adaptation and hardware fallback. */
  encoder->screen_motion = !scalable && profile_fps >= 30;
  encoder->bitrate_kbps = bitrate_kbps;
  encoder->output_width = width;
  encoder->output_height = height;
  encoder->codec_id = codec_id;
  enum AVPixelFormat format = input_format == 0 ? AV_PIX_FMT_BGRA : AV_PIX_FMT_RGBA;

  /* Paths that only convert capture pixels normally need just this description. */
  encoder->input = av_frame_alloc();
  if (!encoder->input) goto fail;
  encoder->input->format = format;
  encoder->input->width = input_width;
  encoder->input->height = input_height;

  for (int i = 0; i < (scalable ? SPATIAL_LAYERS : 1); i++) {
    encoder->packets[i] = av_packet_alloc();
    if (!encoder->packets[i]) goto fail;
  }

  if (scalable) {
    if (!ensure_conversion_frames(encoder, 0)) goto fail;
    if (!configure_encoder(&encoder->config, width, height, fps, bitrate_kbps) ||
        !initialize_encoder(&encoder->aom, &encoder->config, bitrate_kbps))
      goto fail;
    encoder->aom_open = 1;
    encoder->backend = ROKAT_VIDEO_LIBAOM;
  } else {
    const int first_backend = force_cpu
        ? (codec_id == ROKAT_VIDEO_CODEC_AV1 ? ROKAT_VIDEO_LIBAOM : ROKAT_VIDEO_LIBOPENH264)
        : (codec_id == ROKAT_VIDEO_CODEC_AV1 ? ROKAT_VIDEO_NVENC : ROKAT_VIDEO_H264_NVENC);
    if (!open_screen_encoder(encoder, fps, bitrate_kbps, first_backend)) goto fail;
  }
  return encoder;

fail:
  rokat_video_encoder_destroy(encoder);
  return NULL;
}

int rokat_video_encoder_has_hardware(int codec_id) {
  if (codec_id != ROKAT_VIDEO_CODEC_AV1 && codec_id != ROKAT_VIDEO_CODEC_H264) return 0;
  VideoEncoder probe = {0};
  probe.codec_id = codec_id;
  probe.output_width = 640;
  probe.output_height = 360;
  probe.input = av_frame_alloc();
  if (!probe.input) return 0;
  probe.input->format = AV_PIX_FMT_YUV420P;
  probe.input->width = probe.output_width;
  probe.input->height = probe.output_height;
  if (!ensure_conversion_frames(&probe, 0)) {
    av_frame_free(&probe.input);
    av_frame_free(&probe.scaled);
    av_frame_free(&probe.canvas);
    av_frame_free(&probe.nv12);
    sws_freeContext(probe.scaler);
    return 0;
  }
  const int first_backend = codec_id == ROKAT_VIDEO_CODEC_AV1
      ? ROKAT_VIDEO_NVENC : ROKAT_VIDEO_H264_NVENC;
  int available = 0;
  static const int fps = 30, bitrate_kbps = 1000;
  for (int backend = first_backend; !available && backend >= 0;) {
    int need_nv12 = backend == ROKAT_VIDEO_AV1_MF || backend == ROKAT_VIDEO_H264_MF;
    if (!screen_codec_frame(&probe, backend) && !ensure_conversion_frames(&probe, need_nv12))
      break;
    AVFrame *frame = screen_codec_frame(&probe, backend);
    AVCodecContext *context = open_screen_hardware_codec(frame, fps, bitrate_kbps, codec_id, backend);
    if (context) {
      available = 1;
      avcodec_free_context(&context);
    }
    backend = next_screen_backend(codec_id, backend);
  }
  av_frame_free(&probe.input);
  av_frame_free(&probe.scaled);
  av_frame_free(&probe.canvas);
  av_frame_free(&probe.nv12);
  sws_freeContext(probe.scaler);
  return available;
}

static int copy_capture(AVFrame *input, const uint8_t *pixels, int length, int stride) {
  if (!pixels || stride < input->width * 4 || (int64_t)stride * input->height > length)
    return 0;
  int status = input->buf[0] ? av_frame_make_writable(input) : av_frame_get_buffer(input, 32);
  if (status < 0)
    return 0;
  for (int y = 0; y < input->height; y++)
    memcpy(input->data[0] + (size_t)y * input->linesize[0],
        pixels + (size_t)y * stride, (size_t)input->width * 4);
  return 1;
}

static int scale_capture(VideoEncoder *encoder, const uint8_t *packed, int stride) {
  AVFrame *canvas = encoder->canvas;
  AVFrame *scaled = encoder->scaled ? encoder->scaled : canvas;
  if (!encoder->scaler || !canvas || av_frame_make_writable(canvas) < 0) return 0;
  const uint8_t *planes[4] = {packed, NULL, NULL, NULL};
  int strides_in[4] = {stride, 0, 0, 0};
  if (sws_scale(encoder->scaler, planes, strides_in, 0, encoder->input->height,
      scaled->data, scaled->linesize) != scaled->height)
    return 0;
  if (!encoder->scaled) return 1;

  ptrdiff_t strides[4] = {canvas->linesize[0], canvas->linesize[1], canvas->linesize[2], 0};
  if (av_image_fill_black(canvas->data, strides, AV_PIX_FMT_YUV420P, AVCOL_RANGE_MPEG,
      canvas->width, canvas->height) < 0)
    return 0;
  int left = ((canvas->width - scaled->width) / 2) & ~1;
  int top = ((canvas->height - scaled->height) / 2) & ~1;
  for (int plane = 0; plane < 3; plane++) {
    int shift = plane != 0;
    int row_bytes = (scaled->width + shift) >> shift;
    int rows = (scaled->height + shift) >> shift;
    uint8_t *target = canvas->data[plane] + (top >> shift) * canvas->linesize[plane] + (left >> shift);
    for (int row = 0; row < rows; row++)
      memcpy(target + row * canvas->linesize[plane],
          scaled->data[plane] + row * scaled->linesize[plane], (size_t)row_bytes);
  }
  return 1;
}

/* The managed pointer is pinned only for this call. Hardware backends can retain
   AVFrames, so only swscale is allowed to borrow the packed input directly. */
static int prepare_capture_frame(VideoEncoder *encoder, AVFrame *frame, const uint8_t *pixels,
                                 int length, int stride, int reuse_cpu_canvas) {
  AVFrame *input = encoder->input;
  if (!pixels || stride < input->width * 4 || (int64_t)stride * input->height > length) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_INVALID_CAPTURE;
    return 0;
  }
  int need_canvas = frame == encoder->canvas || frame == encoder->nv12;
  if (reuse_cpu_canvas) return 1;
  int64_t last_row_end = (int64_t)(input->height - 1) * stride + (int64_t)input->width * 4;
  if (!need_canvas || length - last_row_end < 16) {
    if (!copy_capture(input, pixels, length, stride)) {
      encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_INVALID_CAPTURE;
      return 0;
    }
    if (!need_canvas) return 1;
    pixels = input->data[0];
    stride = input->linesize[0];
  }
  if (!scale_capture(encoder, pixels, stride)) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_CONVERSION_FAILED;
    return 0;
  }
  if (frame == encoder->nv12) {
    if (av_frame_make_writable(encoder->nv12) >= 0) {
      int width = encoder->canvas->width;
      int height = encoder->canvas->height;
      int chroma_width = (width + 1) / 2;
      int chroma_height = (height + 1) / 2;
      for (int row = 0; row < height; row++)
        memcpy(encoder->nv12->data[0] + (size_t)row * encoder->nv12->linesize[0],
            encoder->canvas->data[0] + (size_t)row * encoder->canvas->linesize[0], (size_t)width);
      for (int row = 0; row < chroma_height; row++) {
        const uint8_t *u = encoder->canvas->data[1] + (size_t)row * encoder->canvas->linesize[1];
        const uint8_t *v = encoder->canvas->data[2] + (size_t)row * encoder->canvas->linesize[2];
        uint8_t *uv = encoder->nv12->data[1] + (size_t)row * encoder->nv12->linesize[1];
        for (int column = 0; column < chroma_width; column++) {
          uv[2 * column] = u[column];
          uv[2 * column + 1] = v[column];
        }
      }
      return 1;
    }
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_CONVERSION_FAILED;
    return 0;
  }
  return 1;
}

/* Both encoders consume all planes synchronously before the canvas can be recycled. */
static int wrap_i420(const AVFrame *frame, aom_image_t *image) {
  if (frame->linesize[1] != frame->linesize[2] ||
      !aom_img_wrap(image, AOM_IMG_FMT_I420, (unsigned)frame->width, (unsigned)frame->height, 1, frame->data[0]))
    return 0;
  for (int plane = 0; plane < 3; plane++) {
    image->planes[plane] = frame->data[plane];
    image->stride[plane] = frame->linesize[plane];
  }
  return 1;
}

static int encode_screen_aom(VideoEncoder *encoder, AVFrame *frame, int force_keyframe) {
  aom_image_t image;
  if (!wrap_i420(frame, &image)) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_CONVERSION_FAILED;
    return 0;
  }
  aom_enc_frame_flags_t flags = force_keyframe ? AOM_EFLAG_FORCE_KF : 0;
  aom_codec_err_t status = aom_codec_encode(&encoder->aom, &image, encoder->pts, 1, flags);
  if (status != AOM_CODEC_OK) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_SEND_FRAME_FAILED;
    encoder->encode_error_status = status;
    return 0;
  }
  AVPacket *output = encoder->packets[0];
  aom_codec_iter_t iter = NULL;
  const aom_codec_cx_pkt_t *encoded;
  while ((encoded = aom_codec_get_cx_data(&encoder->aom, &iter)) != NULL) {
    if (encoded->kind != AOM_CODEC_CX_FRAME_PKT) continue;
    const size_t bytes = encoded->data.frame.sz;
    if (output->size || !bytes) {
      encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_PACKET_INVALID;
      encoder->encode_error_status = bytes > INT_MAX ? INT_MAX : (int)bytes;
      return 0;
    }
    if (bytes > MAX_SCREEN_PACKET_SIZE) {
      /* Avoid allocating an untransportable AV1 frame. The caller will make a bounded
         independent keyframe attempt, then reset and report a budget rejection. */
      output->size = MAX_SCREEN_PACKET_SIZE + 1;
      if (encoded->data.frame.flags & AOM_FRAME_IS_KEY) output->flags |= AV_PKT_FLAG_KEY;
      return 1;
    }
    int result = av_new_packet(output, (int)bytes);
    if (result < 0) {
      encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_PACKET_UNAVAILABLE;
      encoder->encode_error_status = result;
      return 0;
    }
    memcpy(output->data, encoded->data.frame.buf, bytes);
    if (encoded->data.frame.flags & AOM_FRAME_IS_KEY) output->flags |= AV_PKT_FLAG_KEY;
  }
  if (!output->size) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_PACKET_UNAVAILABLE;
    return 0;
  }
  int qindex = -1;
  if (aom_codec_control(&encoder->aom, AOME_GET_LAST_QUANTIZER, &qindex) == AOM_CODEC_OK &&
      qindex >= 0 && qindex <= 255) encoder->last_quantizer = qindex;
  return 1;
}

/* Returns 0 when the encoded frame is usable, 1 when dropped after a successful reset, -1 on reset failure. */
static int reduce_aom_frame_size(VideoEncoder *encoder, AVFrame *frame, int keyframe_size_limit,
                                 int *used_keyframe_headroom) {
  AVPacket *output = encoder->packets[0];
  int fps = encoder->config.g_timebase.den;
  int size_limit = screen_frame_budget_bytes(encoder->bitrate_kbps, fps);
  if (output->size <= size_limit) return 0;

  int keyframe_limit = FFMAX(size_limit, FFMIN(keyframe_size_limit, size_limit * 2));
  if ((output->flags & AV_PKT_FLAG_KEY) && output->size <= keyframe_limit) {
    *used_keyframe_headroom = 1;
    return 0;
  }

  /* Retry keyframes; make only one bounded attempt per 500 ms for oversized inter frames. */
  if ((output->flags & AV_PKT_FLAG_KEY) || screen_inter_recode_allowed(encoder)) {
    AVPacket *packet = av_packet_alloc();
    if (packet) {
      VideoEncoder retry = {
        .output_width = encoder->output_width,
        .output_height = encoder->output_height,
        .pts = encoder->pts,
        .packets = {packet},
        .last_quantizer = -1,
      };
      /* Replace the rejected original with an independent low-rate keyframe. */
      if (open_screen_aom(&retry, fps, screen_recode_bitrate_kbps(encoder))) {
        if (encode_screen_aom(&retry, frame, 1) && (packet->flags & AV_PKT_FLAG_KEY) &&
            packet->size <= keyframe_limit && set_screen_aom_bitrate(&retry, encoder->bitrate_kbps)) {
          *used_keyframe_headroom = packet->size > size_limit;
          aom_codec_destroy(&encoder->aom);
          encoder->aom = retry.aom;
          encoder->aom_open = retry.aom_open;
          encoder->config = retry.config;
          encoder->last_quantizer = retry.last_quantizer;
          av_packet_unref(output);
          av_packet_move_ref(output, packet);
          av_packet_free(&packet);
          return 0;
        }
        aom_codec_destroy(&retry.aom);
      }
      av_packet_free(&packet);
    }
  }

  /* The input already advanced the encoder reference chain. Reset before dropping it so
     the next accepted frame starts a fresh keyframe and can decode independently. */
  aom_codec_destroy(&encoder->aom);
  encoder->aom_open = 0;
  av_packet_unref(output);
  if (!open_screen_aom(encoder, fps, encoder->bitrate_kbps)) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_BACKEND_UNAVAILABLE;
    return -1;
  }
  return 1;
}

static int screen_packet_quantizer(VideoEncoder *encoder, const AVPacket *packet) {
  if (encoder->codec_id != ROKAT_VIDEO_CODEC_AV1) return -1;
  if (encoder->backend != ROKAT_VIDEO_NVENC && encoder->backend != ROKAT_VIDEO_AMF) return -1;
  size_t length = 0;
  const uint8_t *data = av_packet_get_side_data(packet, AV_PKT_DATA_QUALITY_STATS, &length);
  if (!data || length < 4) return -1;
  uint32_t quality = AV_RL32(data);
  if (quality % FF_QP2LAMBDA != 0) return -1;
  uint32_t qp = quality / FF_QP2LAMBDA;
  if (encoder->backend == ROKAT_VIDEO_NVENC) {
    /* Undo FFmpeg's frameAvgQP - 1. The SDK does not promise an AV1 scale.
       Use qindex only after this session reports a value outside the 0..63 QP scale. */
    if (qp >= 255) return -1;
    int reported = (int)qp + 1;
    if (reported > 63) encoder->nvenc_reports_qindex = 1;
    return encoder->nvenc_reports_qindex ? reported : -1;
  }
  /* FFmpeg rounds AMF's AV1 qindex up to a 0..63 quantizer. Take the upper end of its bin. */
  if (qp > 63) return -1;
  if (qp == 63) return 255;
  if (qp == 62) return 249;
  return (int)qp * 4;
}

static int encode_screen(VideoEncoder *encoder, AVFrame *frame, int force_keyframe) {
  AVPacket *packet = encoder->packets[0];
  frame->pts = encoder->pts;
  frame->pict_type = force_keyframe ? AV_PICTURE_TYPE_I : AV_PICTURE_TYPE_NONE;
  av_packet_unref(packet);
  encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_NONE;
  encoder->encode_error_status = 0;
  encoder->encode_error_backend = encoder->backend;
  if (encoder->backend == ROKAT_VIDEO_LIBAOM) {
    if (!encode_screen_aom(encoder, frame, force_keyframe)) return 0;
    if (force_keyframe && !(packet->flags & AV_PKT_FLAG_KEY)) {
      encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_KEYFRAME_MISSING;
      return 0;
    }
    return 1;
  }
  int status = avcodec_send_frame(encoder->codec, frame);
  if (status < 0) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_SEND_FRAME_FAILED;
    encoder->encode_error_status = status;
    return 0;
  }
  status = avcodec_receive_packet(encoder->codec, packet);
  if ((encoder->backend == ROKAT_VIDEO_AMF || encoder->backend == ROKAT_VIDEO_H264_AMF) &&
      status == AVERROR(EAGAIN)) {
    /* AMF can accept the frame before the GPU has finished encoding it. */
    int64_t deadline = av_gettime_relative() + AMF_PACKET_TIMEOUT_US;
    do {
      av_usleep(1000);
      status = avcodec_receive_packet(encoder->codec, packet);
    } while (status == AVERROR(EAGAIN) && av_gettime_relative() < deadline);
  }
  if (status < 0) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_PACKET_UNAVAILABLE;
    encoder->encode_error_status = status;
    return 0;
  }
  if (packet->size <= 0 || packet->size > MAX_SCREEN_PACKET_SIZE) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_PACKET_INVALID;
    encoder->encode_error_status = packet->size;
    return 0;
  }
  if (encoder->codec_id == ROKAT_VIDEO_CODEC_H264 &&
      !ensure_h264_packet_headers(encoder, packet)) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_PACKET_INVALID;
    return 0;
  }
  if (force_keyframe && !(packet->flags & AV_PKT_FLAG_KEY)) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_KEYFRAME_MISSING;
    return 0;
  }
  encoder->last_quantizer = screen_packet_quantizer(encoder, packet);
  return 1;
}

/* Replaces an oversized frame with an IDR in the existing encoder. The caller must
   suppress all inter frames until an IDR has actually been accepted. */
static int retry_openh264_frame(VideoEncoder *encoder, const SSourcePicture *picture, SFrameBSInfo *output) {
  ISVCEncoder *openh264 = encoder->openh264;
  if (!set_openh264_bitrate(openh264, screen_recode_bitrate_kbps(encoder))) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_BACKEND_UNAVAILABLE;
    return -1;
  }

  int status = (*openh264)->ForceIntraFrame(openh264, true);
  if (status == 0) {
    memset(output, 0, sizeof(*output));
    status = (*openh264)->EncodeFrame(openh264, picture, output);
  }
  if (!set_openh264_bitrate(openh264, encoder->bitrate_kbps)) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_BACKEND_UNAVAILABLE;
    return -1;
  }
  if (status != 0) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_SEND_FRAME_FAILED;
    encoder->encode_error_status = status;
    return -1;
  }
  return 0;
}

static int encode_screen_openh264(VideoEncoder *encoder, AVFrame *frame, int force_keyframe,
                                  int64_t timestamp_ms) {
  AVPacket *packet = encoder->packets[0];
  av_packet_unref(packet);
  SSourcePicture picture = {0};
  SFrameBSInfo output = {0};
  if (!encoder->openh264 || frame->format != AV_PIX_FMT_YUV420P) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_BACKEND_UNAVAILABLE;
    return -1;
  }
  if (force_keyframe) encoder->openh264_force_pending = 1;
  if (encoder->openh264_force_pending && !encoder->openh264_budget_pending &&
      (*encoder->openh264)->ForceIntraFrame(encoder->openh264, true) != 0) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_SEND_FRAME_FAILED;
    return -1;
  }
  picture.iColorFormat = videoFormatI420;
  picture.iPicWidth = frame->width;
  picture.iPicHeight = frame->height;
  picture.uiTimeStamp = timestamp_ms;
  for (int plane = 0; plane < 3; plane++) {
    picture.pData[plane] = frame->data[plane];
    picture.iStride[plane] = frame->linesize[plane];
  }
  int recovering_budget = encoder->openh264_budget_pending;
  if (recovering_budget) {
    if (retry_openh264_frame(encoder, &picture, &output) < 0) return -1;
  } else {
    int status = (*encoder->openh264)->EncodeFrame(encoder->openh264, &picture, &output);
    if (status != 0) {
      encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_SEND_FRAME_FAILED;
      encoder->encode_error_status = status;
      return -1;
    }
    if (output.eFrameType == videoFrameTypeSkip) {
      encoder->cpu_canvas_valid = 0;
      return 0;
    }
  }

  int size_limit = screen_frame_budget_bytes(encoder->bitrate_kbps, encoder->openh264_fps);
  if (output.iFrameSizeInBytes > size_limit && !recovering_budget &&
      (output.eFrameType == videoFrameTypeIDR || screen_inter_recode_allowed(encoder))) {
    if (retry_openh264_frame(encoder, &picture, &output) < 0) return -1;
    recovering_budget = 1;
  }
  if (output.iFrameSizeInBytes > size_limit ||
      (recovering_budget && (output.eFrameType != videoFrameTypeIDR || output.iFrameSizeInBytes <= 0))) {
    encoder->openh264_force_pending = 1;
    encoder->openh264_budget_pending = 1;
    encoder->cpu_canvas_valid = 0;
    return ROKAT_VIDEO_ENCODE_BUDGET_REJECTED;
  }

  size_t packet_size = 0;
  for (int layer = 0; layer < output.iLayerNum; layer++) {
    const SLayerBSInfo *layer_info = &output.sLayerInfo[layer];
    for (int nal = 0; nal < layer_info->iNalCount; nal++) {
      int nal_size = layer_info->pNalLengthInByte[nal];
      if (nal_size < 4 || nal_size > MAX_SCREEN_PACKET_SIZE ||
          packet_size > MAX_SCREEN_PACKET_SIZE - (size_t)nal_size) {
        encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_PACKET_INVALID;
        encoder->encode_error_status = nal_size;
        return -1;
      }
      packet_size += (size_t)nal_size;
    }
  }
  if (packet_size == 0 || packet_size > INT_MAX || av_new_packet(packet, (int)packet_size) < 0) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_PACKET_INVALID;
    return -1;
  }
  size_t offset = 0;
  for (int layer = 0; layer < output.iLayerNum; layer++) {
    const SLayerBSInfo *layer_info = &output.sLayerInfo[layer];
    size_t layer_size = 0;
    for (int nal = 0; nal < layer_info->iNalCount; nal++)
      layer_size += (size_t)layer_info->pNalLengthInByte[nal];
    if (layer_size) {
      memcpy(packet->data + offset, layer_info->pBsBuf, layer_size);
      offset += layer_size;
    }
  }
  if (output.eFrameType == videoFrameTypeIDR) {
    packet->flags |= AV_PKT_FLAG_KEY;
    encoder->openh264_force_pending = 0;
    encoder->openh264_budget_pending = 0;
  }
  if (!ensure_h264_packet_headers(encoder, packet)) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_PACKET_INVALID;
    return -1;
  }
  if (packet->size > size_limit) {
    av_packet_unref(packet);
    encoder->openh264_force_pending = 1;
    encoder->openh264_budget_pending = 1;
    return ROKAT_VIDEO_ENCODE_BUDGET_REJECTED;
  }
  if (encoder->openh264_force_pending && force_keyframe) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_KEYFRAME_MISSING;
    return -1;
  }
  if (force_keyframe && !(packet->flags & AV_PKT_FLAG_KEY)) {
    encoder->openh264_force_pending = 1;
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_KEYFRAME_MISSING;
    return -1;
  }
  encoder->last_quantizer = -1;
  return 1;
}

static int encode_screen_bitrate_probe(VideoEncoder *encoder, AVFrame *frame) {
  /* FFmpeg NVENC emits an IDR when dynamic bitrate reconfiguration succeeds. */
  if (!encode_screen(encoder, frame, 0)) return 0;
  if (!(encoder->packets[0]->flags & AV_PKT_FLAG_KEY)) {
    encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_KEYFRAME_MISSING;
    return 0;
  }
  return 1;
}

int rokat_video_encoder_encode_frame(void *context, const uint8_t *pixels, int length, int stride,
                                     int force_keyframe, int repeated, int64_t timestamp_ms,
                                     int keyframe_size_limit, int *used_keyframe_headroom) {
  *used_keyframe_headroom = 0;
  VideoEncoder *encoder = context;
  encoder->count = 0;
  encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_NONE;
  encoder->encode_error_status = 0;
  encoder->encode_error_backend = encoder->backend;
  if (encoder->scalable) {
    if (!prepare_capture_frame(encoder, encoder->canvas, pixels, length, stride, 0)) return -1;
    if (force_keyframe) {
      if (encoder->pts != 0) {
        aom_codec_destroy(&encoder->aom);
        encoder->aom_open = 0;
        if (!initialize_encoder(&encoder->aom, &encoder->config, encoder->bitrate_kbps)) return -1;
        encoder->aom_open = 1;
      }
      encoder->temporal_frame = 0;
    }
    aom_image_t image;
    if (!wrap_i420(encoder->canvas, &image)) {
      encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_CONVERSION_FAILED;
      return -1;
    }
    encoder->temporal_id = (int)temporal_id_for_frame(encoder->temporal_frame);
    for (unsigned spatial_id = 0; spatial_id < SPATIAL_LAYERS; spatial_id++) {
      av_packet_unref(encoder->packets[spatial_id]);
      if (!encode_spatial_layer(encoder, &image, spatial_id, encoder->temporal_id, force_keyframe || encoder->pts == 0)) {
        encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_SEND_FRAME_FAILED;
        return -1;
      }
    }
    encoder->temporal_frame++;
    encoder->count = SPATIAL_LAYERS;
  } else {
    if (!encoder->codec && !encoder->aom_open && encoder->backend != ROKAT_VIDEO_LIBOPENH264) {
      encoder->encode_error = ROKAT_VIDEO_ENCODE_ERROR_BACKEND_UNAVAILABLE;
      return -1;
    }
    AVFrame *frame = screen_codec_frame(encoder, encoder->backend);
    int reuse_canvas = repeated && encoder->cpu_canvas_valid;
    encoder->cpu_canvas_valid = 0;
    encoder->last_quantizer = -1;
    if (!prepare_capture_frame(encoder, frame, pixels, length, stride, reuse_canvas)) return -1;
    if (encoder->backend == ROKAT_VIDEO_LIBOPENH264) {
      av_packet_unref(encoder->packets[0]);
      int encoded = encode_screen_openh264(encoder, frame, force_keyframe || encoder->pts == 0,
          timestamp_ms);
      if (encoded == ROKAT_VIDEO_ENCODE_BUDGET_REJECTED) {
        encoder->pts++;
        encoder->count = 0;
        encoder->cpu_canvas_valid = 0;
        return ROKAT_VIDEO_ENCODE_BUDGET_REJECTED;
      }
      if (encoded < 0) return -1;
      encoder->pts++;
      if (encoded == 0) {
        encoder->count = 0;
        encoder->cpu_canvas_valid = 0;
        return 0;
      }
      if (repeated && !(encoder->packets[0]->flags & AV_PKT_FLAG_KEY)) {
        SEncoderStatistics statistics = {0};
        if ((*encoder->openh264)->GetOption(encoder->openh264, ENCODER_OPTION_GET_STATISTICS, &statistics) == 0 &&
            statistics.uiAverageFrameQP <= 51)
          encoder->last_quantizer = (int)statistics.uiAverageFrameQP;
      }
      encoder->flags[0] = (encoder->packets[0]->flags & AV_PKT_FLAG_KEY ? 1 : 0) | 2;
      encoder->count = 1;
      encoder->cpu_canvas_valid = 1;
      return 1;
    }
    /* AMF requests per-surface statistics. Pay that cost only while encoding
       retained desktop pixels. Unsupported reports simply leave the qindex unknown. */
    if (encoder->backend == ROKAT_VIDEO_AMF &&
        encoder->amf_qp_stats != !!repeated &&
        av_opt_set_int(encoder->codec->priv_data, "qp_stats", !!repeated, 0) >= 0)
      encoder->amf_qp_stats = !!repeated;
    int probing_bitrate = encoder->bitrate_probe_pending;
    encoder->bitrate_probe_pending = 0;
    if (probing_bitrate ? !encode_screen_bitrate_probe(encoder, frame) :
        !encode_screen(encoder, frame, force_keyframe)) {
      /* libaom is the final fallback. The managed owner handles its bounded retry. */
      if (encoder->backend == ROKAT_VIDEO_LIBAOM || encoder->backend == ROKAT_VIDEO_LIBOPENH264) return -1;
      int recovery_error = encoder->encode_error;
      int recovery_status = encoder->encode_error_status;
      int recovery_backend = encoder->encode_error_backend;
      int fps = encoder->codec->time_base.den;
      int next_backend = probing_bitrate ? encoder->backend : screen_backend_after_encode_failure(encoder, frame);
      for (;;) {
        avcodec_free_context(&encoder->codec);
        if (next_backend < 0 || !open_screen_encoder(encoder, fps, encoder->bitrate_kbps, next_backend)) {
          encoder->encode_error = recovery_error == ROKAT_VIDEO_ENCODE_ERROR_NONE
              ? ROKAT_VIDEO_ENCODE_ERROR_BACKEND_UNAVAILABLE
              : recovery_error;
          encoder->encode_error_status = recovery_status;
          encoder->encode_error_backend = recovery_backend;
          return -1;
        }
        AVFrame *replacement = screen_codec_frame(encoder, encoder->backend);
        if (replacement != frame && !prepare_capture_frame(encoder, replacement, pixels, length, stride, 0)) {
          encoder->encode_error_backend = encoder->backend;
          return -1;
        }
        frame = replacement;
        int encoded = encoder->backend == ROKAT_VIDEO_LIBOPENH264
            ? encode_screen_openh264(encoder, frame, 1, timestamp_ms)
            : encode_screen(encoder, frame, 1);
        if (encoder->backend == ROKAT_VIDEO_LIBOPENH264 &&
            encoded == ROKAT_VIDEO_ENCODE_BUDGET_REJECTED) {
          encoder->pts++;
          encoder->count = 0;
          encoder->cpu_canvas_valid = 0;
          return ROKAT_VIDEO_ENCODE_BUDGET_REJECTED;
        }
        if (encoder->backend == ROKAT_VIDEO_LIBOPENH264 && encoded >= 0) {
          encoder->recovery_error = recovery_error;
          encoder->recovery_error_status = recovery_status;
          encoder->recovery_error_backend = recovery_backend;
          encoder->pts++;
          if (encoded == 0) {
            encoder->count = 0;
            encoder->cpu_canvas_valid = 0;
            return 0;
          }
          encoder->flags[0] = (encoder->packets[0]->flags & AV_PKT_FLAG_KEY ? 1 : 0) | 2;
          encoder->count = 1;
          encoder->cpu_canvas_valid = 1;
          return 1;
        }
        if (encoded > 0) {
          encoder->recovery_error = recovery_error;
          encoder->recovery_error_status = recovery_status;
          encoder->recovery_error_backend = recovery_backend;
          break;
        }
        next_backend = screen_backend_after_encode_failure(encoder, frame);
      }
    }
    if (encoder->backend == ROKAT_VIDEO_LIBAOM) {
      int budget_result = reduce_aom_frame_size(encoder, frame, keyframe_size_limit, used_keyframe_headroom);
      if (budget_result < 0) return -1;
      if (budget_result > 0) {
        encoder->pts++;
        encoder->count = 0;
        encoder->cpu_canvas_valid = 0;
        return ROKAT_VIDEO_ENCODE_BUDGET_REJECTED;
      }
    }
    AVPacket *packet = encoder->packets[0];
    encoder->flags[0] = (packet->flags & AV_PKT_FLAG_KEY ? 1 : 0) | 2;
    encoder->count = 1;
    encoder->cpu_canvas_valid = encoder->backend == ROKAT_VIDEO_LIBAOM ||
        encoder->backend == ROKAT_VIDEO_LIBOPENH264;
  }
  encoder->pts++;
  return encoder->count;
}

int rokat_video_encoder_reset_rate(void *context, int fps, int bitrate_kbps) {
  VideoEncoder *encoder = context;
  if (!encoder || encoder->scalable || fps < 1 || fps > 60 || bitrate_kbps < 1 || bitrate_kbps > 100000)
    return 0;
  if (encoder->backend == ROKAT_VIDEO_LIBAOM) {
    if (!encoder->aom_open || fps != encoder->config.g_timebase.den) return 0;
    if (!set_screen_aom_bitrate(encoder, bitrate_kbps)) return 0;
    encoder->bitrate_kbps = bitrate_kbps;
    return 1;
  }
  if (encoder->backend == ROKAT_VIDEO_LIBOPENH264) {
    if (!encoder->openh264) return 0;
    float frame_rate = (float)fps;
    if ((*encoder->openh264)->SetOption(encoder->openh264, ENCODER_OPTION_FRAME_RATE, &frame_rate) != 0 ||
        !set_openh264_bitrate(encoder->openh264, bitrate_kbps))
      return 0;
    encoder->openh264_fps = fps;
    encoder->bitrate_kbps = bitrate_kbps;
    return 1;
  }
  if (!encoder->codec) return 0;
  if ((encoder->backend == ROKAT_VIDEO_NVENC || encoder->backend == ROKAT_VIDEO_H264_NVENC) &&
      fps == encoder->codec->time_base.den && encoder->pts > 0) {
    /* Confirm dynamic NVENC reconfiguration on the next packet. A P-frame means
       the driver did not apply it, so the encode path reopens at the target. */
    encoder->codec->bit_rate = (int64_t)bitrate_kbps * 1000;
    encoder->codec->rc_min_rate = encoder->codec->bit_rate;
    encoder->codec->rc_max_rate = encoder->codec->bit_rate;
    encoder->codec->rc_buffer_size = screen_frame_budget_bits(bitrate_kbps, fps);
    encoder->bitrate_kbps = bitrate_kbps;
    encoder->bitrate_probe_pending = 1;
    return 2;
  }
  encoder->bitrate_probe_pending = 0;
  avcodec_free_context(&encoder->codec);
  if (!open_screen_encoder(encoder, fps, bitrate_kbps, encoder->backend)) return 0;
  encoder->bitrate_kbps = bitrate_kbps;
  return 2;
}

int rokat_video_encoder_last_qp(void *context) {
  const VideoEncoder *encoder = context;
  return encoder && !encoder->scalable && encoder->count == 1 ? encoder->last_quantizer : -1;
}

int rokat_video_encoder_backend(void *context) {
  return ((const VideoEncoder *)context)->backend;
}

int rokat_video_encoder_last_error(void *context, int *native_status, int *backend) {
  const VideoEncoder *encoder = context;
  if (!encoder) return ROKAT_VIDEO_ENCODE_ERROR_BACKEND_UNAVAILABLE;
  if (native_status) *native_status = encoder->encode_error_status;
  if (backend) *backend = encoder->encode_error_backend;
  return encoder->encode_error;
}

int rokat_video_encoder_take_recovery(void *context, int *native_status, int *backend) {
  VideoEncoder *encoder = context;
  if (!encoder || encoder->recovery_error == ROKAT_VIDEO_ENCODE_ERROR_NONE) return 0;
  if (native_status) *native_status = encoder->recovery_error_status;
  if (backend) *backend = encoder->recovery_error_backend;
  int error = encoder->recovery_error;
  encoder->recovery_error = ROKAT_VIDEO_ENCODE_ERROR_NONE;
  encoder->recovery_error_status = 0;
  encoder->recovery_error_backend = 0;
  return error;
}

const uint8_t *rokat_video_encoder_packet(void *context, int index, int *length, int *temporal, int *flags) {
  VideoEncoder *encoder = context;
  if (index < 0 || index >= encoder->count) return NULL;
  AVPacket *packet = encoder->packets[index];
  *length = packet->size;
  *temporal = encoder->temporal_id;
  *flags = encoder->flags[index];
  return packet->data;
}

void rokat_video_encoder_destroy(void *context) {
  VideoEncoder *encoder = context;
  if (!encoder) return;
  if (encoder->aom_open) aom_codec_destroy(&encoder->aom);
  for (int i = 0; i < SPATIAL_LAYERS; i++) av_packet_free(&encoder->packets[i]);
  avcodec_free_context(&encoder->codec);
  if (encoder->openh264) WelsDestroySVCEncoder(encoder->openh264);
  sws_freeContext(encoder->scaler);
  av_frame_free(&encoder->input);
  av_frame_free(&encoder->scaled);
  av_frame_free(&encoder->canvas);
  av_frame_free(&encoder->nv12);
  clear_h264_parameter_sets(encoder);
  free(encoder);
}

void *rokat_video_decoder_create(int width, int height, int max_pixels, int codec_id) {
  const char *codec_name = codec_id == ROKAT_VIDEO_CODEC_AV1 ? "libdav1d" :
      codec_id == ROKAT_VIDEO_CODEC_H264 ? "h264" : NULL;
  const AVCodec *codec = codec_name ? avcodec_find_decoder_by_name(codec_name) : NULL;
  if (!codec || width <= 0 || height <= 0 || width > 7680 || height > 4320 ||
      max_pixels <= 0 || max_pixels > 7680 * 4352)
    return NULL;
  VideoDecoder *decoder = calloc(1, sizeof(*decoder));
  if (!decoder) return NULL;
  decoder->codec = avcodec_alloc_context3(codec);
  decoder->decoded = av_frame_alloc();
  decoder->viewport_width = width;
  decoder->viewport_height = height;
  decoder->packet = av_packet_alloc();
  if (!decoder->codec || !decoder->decoded || !decoder->packet) goto fail;
  int thread_limit = width * height <= 1280 * 720 ? 2 : 4;
  int available_cpus = av_cpu_count();
  decoder->codec->thread_count = available_cpus < thread_limit ? available_cpus : thread_limit;
  decoder->codec->flags |= AV_CODEC_FLAG_LOW_DELAY;
  decoder->codec->max_pixels = max_pixels;
  if (avcodec_open2(decoder->codec, codec, NULL) < 0) goto fail;
  return decoder;

fail:
  rokat_video_decoder_destroy(decoder);
  return NULL;
}

int rokat_video_decoder_submit(void *context, const uint8_t *data, int length) {
  VideoDecoder *decoder = context;
  if (length < 1 || length > MAX_DECODE_PACKET_SIZE) return ROKAT_VIDEO_DECODE_INVALID_DATA;
  AVPacket *packet = decoder->packet;
  if (!data || av_new_packet(packet, length) < 0) return -1;
  memcpy(packet->data, data, length);
  int status = avcodec_send_packet(decoder->codec, packet);
  av_packet_unref(packet);
  if (status == AVERROR_INVALIDDATA) return ROKAT_VIDEO_DECODE_INVALID_DATA;
  return status >= 0 ? 0 : -1;
}

static int swscale_matrix(enum AVColorSpace colorspace) {
  switch (colorspace) {
    case AVCOL_SPC_BT709: return SWS_CS_ITU709;
    case AVCOL_SPC_FCC: return SWS_CS_FCC;
    case AVCOL_SPC_SMPTE240M: return SWS_CS_SMPTE240M;
    case AVCOL_SPC_BT2020_NCL:
    case AVCOL_SPC_BT2020_CL: return SWS_CS_BT2020;
    default: return SWS_CS_DEFAULT;
  }
}

int rokat_video_decoder_read(void *context, RokatDecodedPicture *picture) {
  VideoDecoder *decoder = context;
  AVFrame *input = decoder->decoded;
  if (!picture || decoder->frame_pending) return -1;

  int status = avcodec_receive_frame(decoder->codec, input);
  if (status == AVERROR_INVALIDDATA) return ROKAT_VIDEO_DECODE_INVALID_DATA;
  if (status == AVERROR(EAGAIN)) return 0;
  if (status < 0) return -1;
  if (input->width <= 0 || input->height <= 0 ||
      (int64_t)input->width * input->height > decoder->codec->max_pixels) {
    av_frame_unref(input);
    return -1;
  }

  int width = input->width, height = input->height;
  if (width > decoder->viewport_width || height > decoder->viewport_height) {
    if ((int64_t)width * decoder->viewport_height > (int64_t)height * decoder->viewport_width) {
      height = (int)(((int64_t)height * decoder->viewport_width + width / 2) / width);
      width = decoder->viewport_width;
    } else {
      width = (int)(((int64_t)width * decoder->viewport_height + height / 2) / height);
      height = decoder->viewport_height;
    }
    if (width < 1) width = 1;
    if (height < 1) height = 1;
  }
  decoder->frame_width = width;
  decoder->frame_height = height;
  decoder->frame_pending = 1;
  *picture = (RokatDecodedPicture){width, height, input->width, input->height};
  return 1;
}

int rokat_video_decoder_copy_frame(void *context, uint8_t *pixels, int capacity, int stride) {
  VideoDecoder *decoder = context;
  AVFrame *input = decoder->decoded;
  if (!decoder->frame_pending) return -1;
  int width = decoder->frame_width;
  int height = decoder->frame_height;
  int status = -1;
  if (!pixels || width <= 0 || height <= 0 || stride < width * 4 ||
      (int64_t)(height - 1) * stride + (int64_t)width * 4 + 16 > capacity)
    goto cleanup;

  decoder->scaler = sws_getCachedContext(decoder->scaler, input->width, input->height, input->format,
      width, height, AV_PIX_FMT_BGRA, SWS_BICUBIC, NULL, NULL, NULL);
  if (!decoder->scaler) goto cleanup;
  const int *matrix = sws_getCoefficients(swscale_matrix(input->colorspace));
  if (sws_setColorspaceDetails(decoder->scaler, matrix, input->color_range == AVCOL_RANGE_JPEG,
      matrix, 1, 0, 1 << 16, 1 << 16) < 0 ||
      sws_scale(decoder->scaler, (const uint8_t *const *)input->data, input->linesize, 0, input->height,
          (uint8_t *const[4]){pixels}, (const int[4]){stride}) != height)
    goto cleanup;
  status = 0;

cleanup:
  decoder->frame_pending = 0;
  decoder->frame_width = 0;
  decoder->frame_height = 0;
  av_frame_unref(input);
  return status;
}

void rokat_video_decoder_destroy(void *context) {
  VideoDecoder *decoder = context;
  if (!decoder) return;
  av_packet_free(&decoder->packet);
  av_frame_free(&decoder->decoded);
  sws_freeContext(decoder->scaler);
  avcodec_free_context(&decoder->codec);
  free(decoder);
}
