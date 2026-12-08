/*
 * subfloat_ct2: thin C ABI over CTranslate2 + SentencePiece for Opus-MT (Marian) translation packs.
 *
 * Contract:
 *  - Every function is noexcept: no C++ exception ever crosses this boundary. Failures are reported as
 *    sf_ct2_status codes plus an optional NUL-terminated UTF-8 message written into a caller-owned buffer.
 *  - All text is UTF-8. Batches are passed as `count` NUL-terminated strings packed back to back.
 *  - Error messages never contain source or translated text.
 *  - A model handle is thread-safe, but callers are expected to serialise calls per handle.
 */
#ifndef SUBFLOAT_CT2_H
#define SUBFLOAT_CT2_H

#include <stdint.h>

#if defined(_WIN32)
#  define SF_CT2_API __declspec(dllexport)
#else
#  define SF_CT2_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

/*
 * 2 adds sf_ct2_translate_options.target_lang_token. Version 1 callers still pass the shorter struct (struct_size
 * without the token) and keep the version 1 behaviour.
 */
#define SF_CT2_ABI_VERSION 2

#define SF_CT2_MAX_LANG_TOKEN_BYTES 32

#define SF_CT2_MAX_BATCH 64
#define SF_CT2_MAX_INPUT_BYTES (1 << 20)

typedef enum sf_ct2_status {
    SF_CT2_OK = 0,
    SF_CT2_E_INVALID_ARGUMENT = 1,
    SF_CT2_E_LOAD_FAILED = 2,
    SF_CT2_E_TRANSLATE_FAILED = 3,
    SF_CT2_E_BUFFER_TOO_SMALL = 4,
    SF_CT2_E_CANCELLED = 5,
    SF_CT2_E_OUT_OF_MEMORY = 6,
    SF_CT2_E_INTERNAL = 7
} sf_ct2_status;

typedef struct sf_ct2_model sf_ct2_model;

typedef struct sf_ct2_load_options {
    int32_t struct_size;   /* sizeof(sf_ct2_load_options) */
    int32_t intra_threads; /* threads per translation, >= 1 */
    int32_t inter_threads; /* parallel translations, >= 1 */
} sf_ct2_load_options;

typedef struct sf_ct2_translate_options {
    int32_t struct_size;          /* sizeof(sf_ct2_translate_options) */
    int32_t beam_size;            /* 1 = greedy (cancellable per token) */
    int32_t no_repeat_ngram_size; /* 0 = off */
    float repetition_penalty;     /* 1.0 = off */
    int32_t max_input_tokens;     /* source tokens kept per line, including the language and end tokens */
    int32_t max_decoding_length;  /* generated tokens per line */
    /*
     * ABI 2, read only when struct_size covers it. NULL or "" = none. Otherwise a vocabulary token that selects the
     * output language of a multilingual Marian model (for example ">>vie<<"); it is prepended to every source line.
     * At most SF_CT2_MAX_LANG_TOKEN_BYTES printable ASCII bytes without spaces, and it must be in the model's source
     * vocabulary, else the call fails with SF_CT2_E_INVALID_ARGUMENT.
     */
    const char* target_lang_token;
} sf_ct2_translate_options;

/* Returns SF_CT2_ABI_VERSION of the compiled library. */
SF_CT2_API int32_t sf_ct2_abi_version(void);

/*
 * Loads an int8 CTranslate2 pack (model.bin, config.json, vocabulary, source.spm, target.spm) from a
 * UTF-8 directory path on the CPU. On success *out_model receives the handle; on failure it is NULL.
 */
SF_CT2_API int32_t sf_ct2_load(
    const char* model_dir,
    const sf_ct2_load_options* options,
    sf_ct2_model** out_model,
    char* error,
    int32_t error_capacity);

/*
 * Translates `count` NUL-terminated UTF-8 strings packed in `input` (`input_length` bytes including the
 * terminators). Writes `count` NUL-terminated UTF-8 translations back to back into `output`, and the
 * number of bytes used (or required, for SF_CT2_E_BUFFER_TOO_SMALL) into *output_length.
 * `cancel_flag` may be NULL; when it points to a non-zero value the call stops at the next decoding
 * step and returns SF_CT2_E_CANCELLED.
 */
SF_CT2_API int32_t sf_ct2_translate_batch(
    sf_ct2_model* model,
    const char* input,
    int32_t input_length,
    int32_t count,
    const sf_ct2_translate_options* options,
    const int32_t* cancel_flag,
    char* output,
    int32_t output_capacity,
    int32_t* output_length,
    char* error,
    int32_t error_capacity);

/* Releases the model and returns freed heap pages to the OS where the C runtime supports it. NULL is a no-op. */
SF_CT2_API void sf_ct2_unload(sf_ct2_model* model);

#ifdef __cplusplus
}
#endif

#endif /* SUBFLOAT_CT2_H */
