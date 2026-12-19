#include "translation_core.h"

#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <exception>
#include <memory>
#include <mutex>
#include <stdexcept>
#include <string>
#include <vector>

#include <ctranslate2/models/sequence_to_sequence.h>
#include <ctranslate2/translator.h>
#include <sentencepiece_processor.h>

#ifndef TRANSLATION_CORE_VERSION
#define TRANSLATION_CORE_VERSION "0.1.0"
#endif

namespace {

// 每个 batch 最多容纳的行/块数：限制大段粘贴文本的峰值内存。
constexpr size_t kMaxBatchLines = 64;
// 单块源 token 上限：OPUS-MT 位置编码上限为 512，留足前缀与 </s> 余量。
constexpr size_t kDefaultMaxPositions = 512;
constexpr size_t kMaxContentTokens = 384;

}  // namespace

struct TranslationEngine {
  std::unique_ptr<sentencepiece::SentencePieceProcessor> source;
  std::unique_ptr<sentencepiece::SentencePieceProcessor> target;
  std::unique_ptr<ctranslate2::Translator> translator;
  std::string source_prefix_token;
  size_t max_positions = kDefaultMaxPositions;
  // CTranslate2 的 Translator 可并发调用，但 SentencePieceProcessor 的
  // Encode/Decode 并发安全未在本项目固定版本中验证；串行化单引擎调用。
  std::mutex mutex;
};

namespace {

void set_error(char* buffer, int size, const std::string& message) {
  if (buffer == nullptr || size <= 0) {
    return;
  }
  std::snprintf(buffer, static_cast<size_t>(size), "%s", message.c_str());
}

// 模型目录来自 C# 的 UTF-8 字符串；只做字符串拼接，避免 Windows 上
// std::filesystem 按 ANSI 代码页转换而损坏中文路径。
std::string join_path(const std::string& directory, const char* file) {
  if (directory.empty()) {
    return file;
  }
  const char last = directory.back();
  if (last == '/' || last == '\\') {
    return directory + file;
  }
  return directory + "/" + file;
}

std::string take_error_message(const char* prefix, const std::exception& error) {
  return std::string(prefix) + ": " + error.what();
}

struct ModelCapabilities {
  std::string source_prefix_token;
  size_t max_positions = kDefaultMaxPositions;
};

// opus-mt-en-zh 等多目标中文变体模型需要 >>cmn_Hans<< 指定简体中文输出；
// 从已加载的源词表自动探测，无需在 C ABI 上增加语言开关。
ModelCapabilities inspect_model(ctranslate2::Translator& translator) {
  return translator
      .post<ModelCapabilities>(
          [](const ctranslate2::models::SequenceToSequenceReplica& replica) {
            ModelCapabilities caps;
            const auto& model = replica.model();
            if (const auto* seq2seq =
                    dynamic_cast<const ctranslate2::models::SequenceToSequenceModel*>(
                        model.get())) {
              if (seq2seq->get_source_vocabulary().contains(">>cmn_Hans<<")) {
                caps.source_prefix_token = ">>cmn_Hans<<";
              }
            }
            if (const auto* encodings =
                    model->get_variable_if_exists("encoder/position_encodings/encodings")) {
              if (encodings->rank() >= 1 && encodings->dim(0) > 2) {
                caps.max_positions = static_cast<size_t>(encodings->dim(0));
              }
            }
            return caps;
          })
      .get();
}

bool starts_with_spm_space(const std::string& token) {
  // U+2581 '▁' in UTF-8: E2 96 81
  return token.size() >= 3 &&
         static_cast<unsigned char>(token[0]) == 0xE2 &&
         static_cast<unsigned char>(token[1]) == 0x96 &&
         static_cast<unsigned char>(token[2]) == 0x81;
}

bool ends_with(const std::string& text, const char* suffix) {
  const size_t suffix_len = std::strlen(suffix);
  return text.size() >= suffix_len &&
         text.compare(text.size() - suffix_len, suffix_len, suffix) == 0;
}

bool is_boundary_punctuation(const std::string& token) {
  static constexpr const char* kPunct[] = {
      ".", ",", ";", "!", "?", ":",
      "\xE3\x80\x82",  // 。
      "\xEF\xBC\x8C",  // ，
      "\xEF\xBC\x9B",  // ；
      "\xEF\xBC\x81",  // ！
      "\xEF\xBC\x9F",  // ？
      "\xEF\xBC\x9A",  // ：
      "\xE3\x80\x81",  // 、
  };
  for (const char* p : kPunct) {
    if (ends_with(token, p)) {
      return true;
    }
  }
  return false;
}

std::vector<std::vector<std::string>> split_token_chunks(
    const std::vector<std::string>& tokens,
    size_t max_tokens) {
  std::vector<std::vector<std::string>> chunks;
  if (tokens.empty()) {
    return chunks;
  }
  if (tokens.size() <= max_tokens) {
    chunks.push_back(tokens);
    return chunks;
  }

  size_t start = 0;
  while (start < tokens.size()) {
    const size_t remaining = tokens.size() - start;
    if (remaining <= max_tokens) {
      chunks.emplace_back(tokens.begin() + start, tokens.end());
      break;
    }

    const size_t hard_end = start + max_tokens;
    const size_t min_end = start + std::max<size_t>(1, max_tokens / 2);
    size_t split_at = hard_end;

    for (size_t pos = hard_end; pos > min_end; --pos) {
      if (is_boundary_punctuation(tokens[pos - 1])) {
        split_at = pos;
        break;
      }
    }

    if (split_at == hard_end) {
      for (size_t pos = hard_end; pos > min_end; --pos) {
        if (starts_with_spm_space(tokens[pos])) {
          split_at = pos;
          break;
        }
      }
    }

    chunks.emplace_back(tokens.begin() + start, tokens.begin() + split_at);
    start = split_at;
  }
  return chunks;
}

void sanitize_single_line(std::string& text) {
  for (char& c : text) {
    if (c == '\r' || c == '\n') {
      c = ' ';
    }
  }
}

bool is_ascii_byte(char c) {
  return static_cast<unsigned char>(c) < 0x80;
}

void append_chunk_translation(std::string& target, const std::string& chunk) {
  if (chunk.empty()) {
    return;
  }
  if (!target.empty()) {
    const char prev = target.back();
    const char next = chunk.front();
    if (is_ascii_byte(prev) && is_ascii_byte(next) && prev != ' ' && next != ' ') {
      target += ' ';
    }
  }
  target += chunk;
}

// 按换行符（\r\n 或 \n）拆分为多行，保留空行占位；newline 返回重组译文
// 应使用的换行符，原文含 \r\n 则沿用 \r\n，否则用 \n。
std::vector<std::string> split_lines(const std::string& text, std::string& newline) {
  newline = text.find("\r\n") != std::string::npos ? "\r\n" : "\n";

  std::vector<std::string> lines;
  std::string line;
  for (size_t i = 0; i < text.size(); ++i) {
    const char c = text[i];
    if (c == '\n' || c == '\r') {
      lines.push_back(line);
      line.clear();
      if (c == '\r' && i + 1 < text.size() && text[i + 1] == '\n') {
        ++i;
      }
    } else {
      line += c;
    }
  }
  lines.push_back(line);
  return lines;
}

bool is_blank(const std::string& line) {
  return line.find_first_not_of(" \t") == std::string::npos;
}

}  // namespace

extern "C" {

TranslationEngine* TRANSLATION_CORE_CALL translation_engine_create(
    const char* model_dir,
    int num_threads,
    char* error_message,
    int error_message_size) {
  if (model_dir == nullptr) {
    set_error(error_message, error_message_size, "model_dir is null");
    return nullptr;
  }

  const int threads = num_threads > 0 ? num_threads : 8;

  try {
    auto engine = std::make_unique<TranslationEngine>();

    const std::string source_path = join_path(model_dir, "source.spm");
    engine->source = std::make_unique<sentencepiece::SentencePieceProcessor>();
    if (const auto status = engine->source->Load(source_path); !status.ok()) {
      throw std::runtime_error(
          "failed to load " + source_path + ": " + std::string(status.message()));
    }

    const std::string target_path = join_path(model_dir, "target.spm");
    engine->target = std::make_unique<sentencepiece::SentencePieceProcessor>();
    if (const auto status = engine->target->Load(target_path); !status.ok()) {
      throw std::runtime_error(
          "failed to load " + target_path + ": " + std::string(status.message()));
    }

    ctranslate2::ReplicaPoolConfig config;
    config.num_threads_per_replica = static_cast<size_t>(threads);

    // 参数顺序（CTranslate2 v4.8.3 ReplicaPool 构造函数）：
    // model_path, device, compute_type, device_indices, tensor_parallel, config。
    // DEFAULT 会按模型权重自动选择计算类型：int8 量化模型使用 INT8，
    // 非量化模型使用 float32，避免硬编码 INT8 导致加载失败。
    engine->translator = std::make_unique<ctranslate2::Translator>(
        model_dir,
        ctranslate2::Device::CPU,
        ctranslate2::ComputeType::DEFAULT,
        std::vector<int>{0},
        /*tensor_parallel=*/false,
        config);

    const auto caps = inspect_model(*engine->translator);
    engine->source_prefix_token = caps.source_prefix_token;
    engine->max_positions = caps.max_positions;

    return engine.release();
  } catch (const std::exception& error) {
    set_error(error_message, error_message_size,
              take_error_message("create failed", error));
    return nullptr;
  } catch (...) {
    set_error(error_message, error_message_size, "create failed: unknown error");
    return nullptr;
  }
}

char* TRANSLATION_CORE_CALL translation_engine_translate(
    TranslationEngine* engine,
    const char* text,
    int beam_size,
    int max_decoding_length,
    char* error_message,
    int error_message_size) {
  if (engine == nullptr || text == nullptr) {
    set_error(error_message, error_message_size, "engine or text is null");
    return nullptr;
  }

  try {
    std::lock_guard<std::mutex> lock(engine->mutex);

    // 句子级模型不保留换行（SentencePiece 会把换行当空白吃掉）：
    // 按行拆分批量翻译，再按原换行结构拼回；max_decoding_length 也随之
    // 作用于单行而非整段，避免多行文本被截断。
    std::string newline;
    const std::vector<std::string> lines = split_lines(text, newline);

    std::vector<std::string> translated(lines.size());

    ctranslate2::TranslationOptions options;
    options.beam_size = static_cast<size_t>(beam_size > 0 ? beam_size : 4);
    options.max_input_length = engine->max_positions;
    options.max_decoding_length =
        max_decoding_length > 0
            ? std::min(static_cast<size_t>(max_decoding_length), engine->max_positions)
            : engine->max_positions;
    options.repetition_penalty = 1.1f;
    options.no_repeat_ngram_size = 3;

    const size_t max_content_tokens = std::min(
        kMaxContentTokens,
        engine->max_positions > 2 ? engine->max_positions - 2 : kMaxContentTokens);

    std::vector<std::vector<std::string>> pending;
    std::vector<size_t> pending_lines;
    pending.reserve(kMaxBatchLines);
    pending_lines.reserve(kMaxBatchLines);

    // 翻译并写回当前批次的结果；批次上限避免整篇文本同时展开成 token 矩阵。
    const auto flush = [&]() {
      if (pending.empty()) {
        return;
      }

      const auto results = engine->translator->translate_batch(pending, options);
      if (results.size() != pending.size()) {
        throw std::runtime_error("translation returned unexpected result count");
      }

      for (size_t i = 0; i < results.size(); ++i) {
        std::vector<std::string> target_tokens;
        for (const auto& token : results[i].output()) {
          if (token != "</s>" && token != "<pad>") {
            target_tokens.push_back(token);
          }
        }

        std::string decoded;
        if (!engine->target->Decode(target_tokens, &decoded).ok()) {
          throw std::runtime_error("target detokenization failed");
        }
        sanitize_single_line(decoded);
        append_chunk_translation(translated[pending_lines[i]], decoded);
      }

      pending.clear();
      pending_lines.clear();
    };

    for (size_t i = 0; i < lines.size(); ++i) {
      if (is_blank(lines[i])) {
        continue;
      }

      std::vector<std::string> source_tokens;
      if (!engine->source->Encode(lines[i], &source_tokens).ok()) {
        throw std::runtime_error("source tokenization failed");
      }
      if (source_tokens.empty()) {
        continue;
      }

      auto chunks = split_token_chunks(source_tokens, max_content_tokens);
      for (auto& chunk : chunks) {
        if (!engine->source_prefix_token.empty()) {
          chunk.insert(chunk.begin(), engine->source_prefix_token);
        }
        chunk.push_back("</s>");
        pending.push_back(std::move(chunk));
        pending_lines.push_back(i);

        if (pending.size() >= kMaxBatchLines) {
          flush();
        }
      }
    }
    flush();

    std::string output;
    output.reserve(std::strlen(text));
    for (size_t i = 0; i < lines.size(); ++i) {
      if (i > 0) {
        output += newline;
      }
      output += translated[i];
    }

    char* result = static_cast<char*>(std::malloc(output.size() + 1));
    if (result == nullptr) {
      throw std::bad_alloc();
    }
    std::memcpy(result, output.c_str(), output.size() + 1);
    return result;
  } catch (const std::exception& error) {
    set_error(error_message, error_message_size,
              take_error_message("translate failed", error));
    return nullptr;
  } catch (...) {
    set_error(error_message, error_message_size, "translate failed: unknown error");
    return nullptr;
  }
}

void TRANSLATION_CORE_CALL translation_engine_free_string(char* text) {
  std::free(text);
}

void TRANSLATION_CORE_CALL translation_engine_destroy(TranslationEngine* engine) {
  try {
    delete engine;
  } catch (...) {
    // 析构不应抛异常；即便底层库违规，也不能让异常穿过 C ABI。
  }
}

const char* TRANSLATION_CORE_CALL translation_engine_version(void) {
  return TRANSLATION_CORE_VERSION;
}

}  // extern "C"
