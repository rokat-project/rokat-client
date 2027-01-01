#include "rokat_webrtc_apm.h"

#include <array>
#include <cmath>
#include <memory>

#include "api/audio/audio_processing.h"
#include "api/audio/builtin_audio_processing_builder.h"
#include "api/environment/environment_factory.h"
#include "api/scoped_refptr.h"

namespace {

constexpr int kSampleRateHz = 48000;
constexpr size_t kChannels = 1;
constexpr size_t kFrameSamples = 480;

webrtc::ProcessingConfig CreateProcessingConfig() {
  webrtc::ProcessingConfig config;
  config.input_stream() = webrtc::StreamConfig(kSampleRateHz, kChannels);
  config.output_stream() = webrtc::StreamConfig(kSampleRateHz, kChannels);
  config.reverse_input_stream() = webrtc::StreamConfig(kSampleRateHz, kChannels);
  config.reverse_output_stream() = webrtc::StreamConfig(kSampleRateHz, kChannels);
  return config;
}

// Owns one configured WebRTC APM instance and its fixed mono stream shape.
class RokatApmInstance final {
 public:
  RokatApmInstance()
      : stream_(kSampleRateHz, kChannels),
        processing_config_(CreateProcessingConfig()),
        apm_(webrtc::BuiltinAudioProcessingBuilder().Build(
            webrtc::CreateEnvironment())) {
    if (apm_) {
      initialized_ = apm_->Initialize(processing_config_) == 0;
    }
  }

  bool IsValid() const { return apm_ != nullptr && initialized_; }

  int Configure(bool echo_cancellation,
                bool noise_suppression,
                int noise_suppression_level,
                bool automatic_gain_control,
                bool high_pass_filter,
                bool pre_amplifier,
                float pre_amplifier_gain) {
    if (!IsValid() || noise_suppression_level < 0 ||
        noise_suppression_level > 3 || !std::isfinite(pre_amplifier_gain) ||
        pre_amplifier_gain < 0.1f || pre_amplifier_gain > 10.0f) {
      return 1;
    }

    webrtc::AudioProcessing::Config config;
    config.pipeline.maximum_internal_processing_rate = kSampleRateHz;
    config.echo_canceller.enabled = echo_cancellation;
    config.echo_canceller.enforce_high_pass_filtering = true;
    config.noise_suppression.enabled = noise_suppression;
    config.noise_suppression.level =
        static_cast<webrtc::AudioProcessing::Config::NoiseSuppression::Level>(
            noise_suppression_level);
    config.high_pass_filter.enabled = high_pass_filter;
    config.pre_amplifier.enabled = pre_amplifier;
    config.pre_amplifier.fixed_gain_factor = pre_amplifier_gain;

    // The legacy AGC1 controller stays disabled. AGC2 is the adaptive digital
    // controller; hardware/input-volume control is intentionally unavailable.
    config.gain_controller1.enabled = false;
    config.gain_controller2.enabled = automatic_gain_control;
    config.gain_controller2.input_volume_controller.enabled = false;
    config.gain_controller2.adaptive_digital.enabled = automatic_gain_control;
    config.gain_controller2.adaptive_digital.initial_gain_db = 3.0f;
    config.gain_controller2.adaptive_digital.max_gain_db = 20.0f;

    apm_->ApplyConfig(config);
    echo_cancellation_ = echo_cancellation;
    return 0;
  }

  int Process(float* samples, int echo_delay_milliseconds) {
    if (!IsValid() || samples == nullptr || echo_delay_milliseconds < 0 ||
        echo_delay_milliseconds > 500) {
      return 1;
    }
    if (echo_cancellation_ &&
        apm_->set_stream_delay_ms(echo_delay_milliseconds) != 0) {
      return 2;
    }

    const float* source[] = {samples};
    float* destination[] = {samples};
    return apm_->ProcessStream(source, stream_, stream_, destination) == 0 ? 0
                                                                          : 2;
  }

  int AnalyzeReverse(const float* samples) {
    if (!IsValid() || samples == nullptr) {
      return 1;
    }
    const float* source[] = {samples};
    std::array<float, kFrameSamples> destination_buffer;
    float* destination[] = {destination_buffer.data()};
    return apm_->ProcessReverseStream(source, stream_, stream_, destination) ==
                   0
               ? 0
               : 2;
  }

  int Reset() {
    if (!IsValid()) {
      return 1;
    }
    initialized_ = apm_->Initialize(processing_config_) == 0;
    return initialized_ ? 0 : 2;
  }

 private:
  webrtc::StreamConfig stream_;
  webrtc::ProcessingConfig processing_config_;
  webrtc::scoped_refptr<webrtc::AudioProcessing> apm_;
  bool echo_cancellation_ = false;
  bool initialized_ = false;
};

}  // namespace

extern "C" {

void* rokat_apm_create() {
  try {
    auto instance = std::make_unique<RokatApmInstance>();
    if (!instance->IsValid()) {
      return nullptr;
    }
    return instance.release();
  } catch (...) {
    return nullptr;
  }
}

void rokat_apm_destroy(void* instance) {
  delete static_cast<RokatApmInstance*>(instance);
}

int rokat_apm_configure(void* instance,
                        int echo_cancellation,
                        int noise_suppression,
                        int noise_suppression_level,
                        int automatic_gain_control,
                        int high_pass_filter,
                        int pre_amplifier,
                        float pre_amplifier_gain) {
  if (instance == nullptr) {
    return 1;
  }
  try {
    return static_cast<RokatApmInstance*>(instance)->Configure(
        echo_cancellation != 0, noise_suppression != 0,
        noise_suppression_level, automatic_gain_control != 0,
        high_pass_filter != 0, pre_amplifier != 0, pre_amplifier_gain);
  } catch (...) {
    return 3;
  }
}

int rokat_apm_process(void* instance,
                      float* samples,
                      int echo_delay_milliseconds) {
  if (instance == nullptr) {
    return 1;
  }
  try {
    return static_cast<RokatApmInstance*>(instance)->Process(
        samples, echo_delay_milliseconds);
  } catch (...) {
    return 3;
  }
}

int rokat_apm_analyze_reverse(void* instance, const float* samples) {
  if (instance == nullptr) {
    return 1;
  }
  try {
    return static_cast<RokatApmInstance*>(instance)->AnalyzeReverse(samples);
  } catch (...) {
    return 3;
  }
}

int rokat_apm_reset(void* instance) {
  if (instance == nullptr) {
    return 1;
  }
  try {
    return static_cast<RokatApmInstance*>(instance)->Reset();
  } catch (...) {
    return 3;
  }
}

}
