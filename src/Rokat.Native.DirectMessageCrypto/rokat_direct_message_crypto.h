#ifndef ROKAT_DIRECT_MESSAGE_CRYPTO_H
#define ROKAT_DIRECT_MESSAGE_CRYPTO_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* Returns 0 and an allocated UTF-8 JSON response on success, or a negative status. */
int32_t rdm_process_json(const uint8_t *input, size_t input_length,
                         uint8_t **output, size_t *output_length);

/* Releases and clears the response allocated by rdm_process_json. */
void rdm_free(void *memory);

#ifdef __cplusplus
}
#endif

#endif
