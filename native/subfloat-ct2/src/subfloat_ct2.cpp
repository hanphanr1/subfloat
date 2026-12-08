#include "subfloat_ct2.h"

#include <cstddef>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <limits>
#include <memory>
#include <mutex>
#include <new>
#include <string>
#include <utility>
#include <vector>

#include <ctranslate2/models/model_reader.h>
#include <ctranslate2/models/sequence_to_sequence.h>
#include <ctranslate2/translator.h>
#include <sentencepiece_processor.h>

#if defined(__GLIBC__) || defined(_WIN32)
#  include <malloc.h>
#endif

#if defined(_MSC_VER)
#  include <intrin.h>
#endif

struct sf_ct2_model {
    std::unique_ptr<ctranslate2::Translator> translator;
    // Held by the translator's replica as well; kept here to check language tokens against the source vocabulary.
    std::shared_ptr<const ctranslate2::models::SequenceToSequenceModel> network;
    sentencepiece::SentencePieceProcessor source;
    sentencepiece::SentencePieceProcessor target;
};

namespace {

constexpr const char* kEndToken = "</s>";

// Paths arrive as UTF-8; std::filesystem keeps non-ASCII directories working on Windows.
std::filesystem::path utf8_path(const std::string& value) {
    return std::filesystem::u8path(value);
}

class Utf8ModelReader final : public ctranslate2::models::ModelReader {
public:
    explicit Utf8ModelReader(std::filesystem::path directory)
        : _directory(std::move(directory)) {
    }

    // Only the pack directory name: CTranslate2 quotes the model id in its errors, and the full path holds the user name.
    std::string get_model_id() const override {
        return _directory.filename().u8string();
    }

    std::unique_ptr<std::istream> get_file(const std::string& filename, const bool binary) override {
        std::ios_base::openmode mode = std::ios_base::in;
        if (binary) {
            mode |= std::ios_base::binary;
        }

        auto stream = std::make_unique<std::ifstream>(_directory / utf8_path(filename), mode);
        if (!stream->is_open()) {
            return nullptr;
        }

        return stream;
    }

private:
    std::filesystem::path _directory;
};

void clear_error(char* error, int32_t capacity) noexcept {
    if (error != nullptr && capacity > 0) {
        error[0] = '\0';
    }
}

void set_error(char* error, int32_t capacity, const char* message) noexcept {
    if (error == nullptr || capacity <= 0 || message == nullptr) {
        return;
    }

    size_t length = std::strlen(message);
    const size_t limit = static_cast<size_t>(capacity) - 1;
    if (length > limit) {
        length = limit;
        // Never cut a UTF-8 sequence in half.
        while (length > 0 && (static_cast<unsigned char>(message[length]) & 0xC0) == 0x80) {
            --length;
        }
    }

    std::memcpy(error, message, length);
    error[length] = '\0';
}

// The managed side raises the flag from another thread; read it atomically (relaxed: it guards no other data).
bool is_cancelled(const int32_t* flag) noexcept {
    if (flag == nullptr) {
        return false;
    }

#if defined(_MSC_VER)
    return __iso_volatile_load32(reinterpret_cast<const volatile int*>(flag)) != 0;
#else
    return __atomic_load_n(flag, __ATOMIC_RELAXED) != 0;
#endif
}

// glibc raises its mmap threshold (up to 32 MiB) after the first large block is freed. From then on model weights and
// Ruy scratch buffers land in per-thread malloc arenas, which malloc_trim cannot shrink, and every load/unload cycle
// strands ~32 MB. Pinning the threshold keeps blocks >= 128 KiB on mmap, so unloading hands them straight back to the OS.
// Process-wide and set once; 128 KiB is glibc's own starting value, so small allocations are unaffected.
void pin_mmap_threshold() noexcept {
#if defined(__GLIBC__)
    static std::once_flag once;
    try {
        std::call_once(once, [] { mallopt(M_MMAP_THRESHOLD, 128 * 1024); });
    } catch (...) {
    }
#endif
}

void release_heap() noexcept {
#if defined(__GLIBC__)
    malloc_trim(0);
#elif defined(_WIN32)
    _heapmin();
#endif
}

bool load_sentencepiece(
    const std::filesystem::path& path,
    sentencepiece::SentencePieceProcessor& processor,
    std::string& message) {
    std::ifstream stream(path, std::ios_base::in | std::ios_base::binary);
    if (!stream.is_open()) {
        message = "cannot open " + path.filename().u8string();
        return false;
    }

    std::string bytes((std::istreambuf_iterator<char>(stream)), std::istreambuf_iterator<char>());
    const auto status = processor.LoadFromSerializedProto(bytes);
    if (!status.ok()) {
        message = "invalid " + path.filename().u8string();
        return false;
    }

    return true;
}

bool is_special_token(const std::string& token) {
    return token == kEndToken || token == "<s>" || token == "<pad>" || token == "<unk>";
}

// ABI 1 callers pass the struct without target_lang_token.
constexpr int32_t kTranslateOptionsV1Size = static_cast<int32_t>(offsetof(sf_ct2_translate_options, target_lang_token));
constexpr int32_t kTranslateOptionsV2Size = static_cast<int32_t>(sizeof(sf_ct2_translate_options));

const char* lang_token(const sf_ct2_translate_options* options) noexcept {
    if (options->struct_size < kTranslateOptionsV2Size || options->target_lang_token == nullptr
        || options->target_lang_token[0] == '\0') {
        return nullptr;
    }

    return options->target_lang_token;
}

// Bounded scan: printable ASCII without spaces, NUL-terminated within SF_CT2_MAX_LANG_TOKEN_BYTES.
bool valid_lang_token(const char* token) noexcept {
    if (token == nullptr) {
        return true;
    }

    for (int32_t i = 0; i <= SF_CT2_MAX_LANG_TOKEN_BYTES; ++i) {
        const unsigned char c = static_cast<unsigned char>(token[i]);
        if (c == '\0') {
            return true;
        }

        if (c < 0x21 || c > 0x7E) {
            return false;
        }
    }

    return false;
}

bool valid_translate_options(const sf_ct2_translate_options* options) {
    return options != nullptr
        && options->struct_size >= kTranslateOptionsV1Size
        && options->beam_size >= 1 && options->beam_size <= 8
        && options->no_repeat_ngram_size >= 0 && options->no_repeat_ngram_size <= 16
        && options->repetition_penalty >= 1.0f && options->repetition_penalty <= 4.0f
        && options->max_input_tokens >= 2 && options->max_input_tokens <= 1024
        && options->max_decoding_length >= 1 && options->max_decoding_length <= 1024
        && valid_lang_token(lang_token(options));
}

}  // namespace

extern "C" {

SF_CT2_API int32_t sf_ct2_abi_version(void) {
    return SF_CT2_ABI_VERSION;
}

SF_CT2_API int32_t sf_ct2_load(
    const char* model_dir,
    const sf_ct2_load_options* options,
    sf_ct2_model** out_model,
    char* error,
    int32_t error_capacity) {
    clear_error(error, error_capacity);
    if (out_model != nullptr) {
        *out_model = nullptr;
    }

    if (model_dir == nullptr || model_dir[0] == '\0' || options == nullptr || out_model == nullptr
        || options->struct_size < static_cast<int32_t>(sizeof(sf_ct2_load_options))
        || options->intra_threads < 1 || options->intra_threads > 64
        || options->inter_threads < 1 || options->inter_threads > 16) {
        set_error(error, error_capacity, "invalid load arguments");
        return SF_CT2_E_INVALID_ARGUMENT;
    }

    pin_mmap_threshold();
    try {
        const std::filesystem::path directory = utf8_path(model_dir);
        auto model = std::make_unique<sf_ct2_model>();

        std::string message;
        if (!load_sentencepiece(directory / "source.spm", model->source, message)
            || !load_sentencepiece(directory / "target.spm", model->target, message)) {
            set_error(error, error_capacity, message.c_str());
            return SF_CT2_E_LOAD_FAILED;
        }

        ctranslate2::models::ModelLoader loader(std::make_shared<Utf8ModelReader>(directory));
        loader.device = ctranslate2::Device::CPU;
        loader.compute_type = ctranslate2::ComputeType::INT8;
        loader.num_replicas_per_device = static_cast<size_t>(options->inter_threads);

        ctranslate2::ReplicaPoolConfig config;
        config.num_threads_per_replica = static_cast<size_t>(options->intra_threads);

        model->translator = std::make_unique<ctranslate2::Translator>(loader, config);
        model->network = std::dynamic_pointer_cast<const ctranslate2::models::SequenceToSequenceModel>(
            model->translator->get_first_replica().model());
        if (model->network == nullptr) {
            set_error(error, error_capacity, "the pack is not a sequence-to-sequence model");
            return SF_CT2_E_LOAD_FAILED;
        }

        *out_model = model.release();
        return SF_CT2_OK;
    } catch (const std::bad_alloc&) {
        release_heap();
        set_error(error, error_capacity, "out of memory while loading the model");
        return SF_CT2_E_OUT_OF_MEMORY;
    } catch (const std::exception& ex) {
        release_heap();
        set_error(error, error_capacity, ex.what());
        return SF_CT2_E_LOAD_FAILED;
    } catch (...) {
        release_heap();
        set_error(error, error_capacity, "unknown native error while loading the model");
        return SF_CT2_E_INTERNAL;
    }
}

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
    int32_t error_capacity) {
    clear_error(error, error_capacity);
    if (output_length != nullptr) {
        *output_length = 0;
    }

    if (model == nullptr || model->translator == nullptr || output_length == nullptr
        || count < 0 || count > SF_CT2_MAX_BATCH
        || input_length < 0 || input_length > SF_CT2_MAX_INPUT_BYTES
        || (input_length > 0 && input == nullptr)
        || output_capacity < 0 || (output_capacity > 0 && output == nullptr)
        || !valid_translate_options(options)) {
        set_error(error, error_capacity, "invalid translate arguments");
        return SF_CT2_E_INVALID_ARGUMENT;
    }

    try {
        std::vector<std::string> lines;
        lines.reserve(static_cast<size_t>(count));
        size_t position = 0;
        const size_t length = static_cast<size_t>(input_length);
        for (int32_t i = 0; i < count; ++i) {
            const void* terminator = position < length
                ? std::memchr(input + position, '\0', length - position)
                : nullptr;
            if (terminator == nullptr) {
                set_error(error, error_capacity, "input batch is not NUL-terminated");
                return SF_CT2_E_INVALID_ARGUMENT;
            }

            const size_t end = static_cast<size_t>(static_cast<const char*>(terminator) - input);
            lines.emplace_back(input + position, end - position);
            position = end + 1;
        }

        if (position != length) {
            set_error(error, error_capacity, "input batch has trailing bytes");
            return SF_CT2_E_INVALID_ARGUMENT;
        }

        if (is_cancelled(cancel_flag)) {
            return SF_CT2_E_CANCELLED;
        }

        // An unknown token would silently become <unk> and the model would pick its own output language.
        const char* token = lang_token(options);
        if (token != nullptr && !model->network->get_source_vocabulary().contains(token)) {
            set_error(error, error_capacity, "target language token is not in the model vocabulary");
            return SF_CT2_E_INVALID_ARGUMENT;
        }

        const size_t reserved_pieces = token != nullptr ? 2 : 1;
        if (static_cast<size_t>(options->max_input_tokens) <= reserved_pieces) {
            set_error(error, error_capacity, "invalid translate arguments");
            return SF_CT2_E_INVALID_ARGUMENT;
        }

        const size_t max_source_pieces = static_cast<size_t>(options->max_input_tokens) - reserved_pieces;
        std::vector<std::vector<std::string>> batch;
        std::vector<size_t> batch_index;
        batch.reserve(lines.size());
        batch_index.reserve(lines.size());
        for (size_t i = 0; i < lines.size(); ++i) {
            if (lines[i].empty()) {
                continue;
            }

            std::vector<std::string> pieces;
            if (!model->source.Encode(lines[i], &pieces).ok()) {
                set_error(error, error_capacity, "source tokenisation failed");
                return SF_CT2_E_TRANSLATE_FAILED;
            }

            if (pieces.empty()) {
                continue;
            }

            if (pieces.size() > max_source_pieces) {
                pieces.resize(max_source_pieces);
            }

            if (token != nullptr) {
                pieces.insert(pieces.begin(), token);
            }

            pieces.emplace_back(kEndToken);
            batch.push_back(std::move(pieces));
            batch_index.push_back(i);
        }

        std::vector<std::string> translations(lines.size());
        if (!batch.empty()) {
            ctranslate2::TranslationOptions translate_options;
            translate_options.beam_size = static_cast<size_t>(options->beam_size);
            translate_options.no_repeat_ngram_size = static_cast<size_t>(options->no_repeat_ngram_size);
            translate_options.repetition_penalty = options->repetition_penalty;
            translate_options.max_input_length = static_cast<size_t>(options->max_input_tokens);
            translate_options.max_decoding_length = static_cast<size_t>(options->max_decoding_length);
            translate_options.num_hypotheses = 1;
            translate_options.return_end_token = false;
            if (cancel_flag != nullptr && options->beam_size == 1) {
                translate_options.callback = [cancel_flag](ctranslate2::GenerationStepResult) {
                    return is_cancelled(cancel_flag);
                };
            }

            const std::vector<ctranslate2::TranslationResult> results =
                model->translator->translate_batch(batch, translate_options);
            if (is_cancelled(cancel_flag)) {
                return SF_CT2_E_CANCELLED;
            }

            if (results.size() != batch.size()) {
                set_error(error, error_capacity, "unexpected translation result count");
                return SF_CT2_E_INTERNAL;
            }

            for (size_t k = 0; k < results.size(); ++k) {
                if (results[k].hypotheses.empty()) {
                    continue;
                }

                std::vector<std::string> pieces;
                pieces.reserve(results[k].hypotheses[0].size());
                for (const std::string& token : results[k].hypotheses[0]) {
                    if (!is_special_token(token)) {
                        pieces.push_back(token);
                    }
                }

                std::string text;
                if (!model->target.Decode(pieces, &text).ok()) {
                    set_error(error, error_capacity, "target detokenisation failed");
                    return SF_CT2_E_TRANSLATE_FAILED;
                }

                for (char& c : text) {
                    if (c == '\0') {
                        c = ' ';
                    }
                }

                translations[batch_index[k]] = std::move(text);
            }
        }

        size_t required = 0;
        for (const std::string& text : translations) {
            required += text.size() + 1;
        }

        if (required > static_cast<size_t>(std::numeric_limits<int32_t>::max())) {
            set_error(error, error_capacity, "translation output too large");
            return SF_CT2_E_INTERNAL;
        }

        *output_length = static_cast<int32_t>(required);
        if (required > static_cast<size_t>(output_capacity)) {
            set_error(error, error_capacity, "output buffer too small");
            return SF_CT2_E_BUFFER_TOO_SMALL;
        }

        char* cursor = output;
        for (const std::string& text : translations) {
            std::memcpy(cursor, text.data(), text.size());
            cursor += text.size();
            *cursor++ = '\0';
        }

        return SF_CT2_OK;
    } catch (const std::bad_alloc&) {
        set_error(error, error_capacity, "out of memory while translating");
        return SF_CT2_E_OUT_OF_MEMORY;
    } catch (const std::exception&) {
        // Upstream messages can quote tokens, so only a fixed message crosses the boundary.
        set_error(error, error_capacity, "native translation failed");
        return SF_CT2_E_TRANSLATE_FAILED;
    } catch (...) {
        set_error(error, error_capacity, "unknown native error while translating");
        return SF_CT2_E_INTERNAL;
    }
}

SF_CT2_API void sf_ct2_unload(sf_ct2_model* model) {
    if (model == nullptr) {
        return;
    }

    try {
        delete model;
    } catch (...) {
    }

    release_heap();
}

}  // extern "C"
