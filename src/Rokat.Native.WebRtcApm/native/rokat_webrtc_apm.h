#pragma once

#if defined(_WIN32)
#define ROKAT_APM_EXPORT __declspec(dllexport)
#else
#define ROKAT_APM_EXPORT
#endif

extern "C" {
ROKAT_APM_EXPORT void* rokat_apm_create();
ROKAT_APM_EXPORT void rokat_apm_destroy(void* instance);
ROKAT_APM_EXPORT int rokat_apm_configure(void* instance,
                                         int echo_cancellation,
                                         int noise_suppression,
                                         int noise_suppression_level,
                                         int automatic_gain_control,
                                         int high_pass_filter,
                                         int pre_amplifier,
                                         float pre_amplifier_gain);
ROKAT_APM_EXPORT int rokat_apm_process(void* instance,
                                      float* samples,
                                      int echo_delay_milliseconds);
ROKAT_APM_EXPORT int rokat_apm_analyze_reverse(void* instance,
                                              const float* samples);
ROKAT_APM_EXPORT int rokat_apm_reset(void* instance);
}
