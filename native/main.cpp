#include "chat.h"
#include "llama.h"
#include "sampling.h"
#include <nlohmann/json.hpp>

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <fcntl.h>
#include <io.h>
#include <iostream>
#include <memory>
#include <stdexcept>
#include <string>
#include <thread>
#include <utility>
#include <vector>

namespace {
using json = nlohmann::json;
using Model = std::unique_ptr<llama_model, decltype(&llama_model_free)>;
using Context = std::unique_ptr<llama_context, decltype(&llama_free)>;
using Sampler = std::unique_ptr<llama_sampler, decltype(&llama_sampler_free)>;
using ToolSampler = std::unique_ptr<common_sampler, decltype(&common_sampler_free)>;
using Batch = std::unique_ptr<llama_batch_ext, decltype(&llama_batch_ext_free)>;

class RequestError : public std::runtime_error {
public:
    using std::runtime_error::runtime_error;
};

void frame(char type, const std::string & payload) {
    const auto size = static_cast<uint32_t>(payload.size());
    unsigned char header[] = { static_cast<unsigned char>(type),
        static_cast<unsigned char>(size), static_cast<unsigned char>(size >> 8),
        static_cast<unsigned char>(size >> 16), static_cast<unsigned char>(size >> 24) };
    if (std::fwrite(header, 1, sizeof(header), stdout) != sizeof(header) ||
        std::fwrite(payload.data(), 1, size, stdout) != size || std::fflush(stdout) != 0) {
        std::exit(1);
    }
}

class Runtime {
    Model model{nullptr, llama_model_free};
    common_chat_templates_ptr templates;
    Context ctx{nullptr, llama_free};
    Batch batch{nullptr, llama_batch_ext_free};
    std::vector<llama_token> last_tokens;
    int last_limit = 0;
    int loaded_gpu_layers = 0;
    std::string loaded_path;

    void load(const std::string & path, int gpu_layers) {
        auto params = llama_model_default_params();
        params.n_gpu_layers = gpu_layers;
        model.reset(llama_model_load_from_file(path.c_str(), params));
        if (!model || !llama_model_has_decoder(model.get()) || llama_model_has_encoder(model.get())) {
            throw std::runtime_error("model");
        }
        try {
            templates = common_chat_templates_init(model.get(), "");
        } catch (const std::bad_alloc &) {
            throw;
        } catch (const std::exception &) {
            throw std::runtime_error("model");
        }
        if (!templates) throw std::runtime_error("model");
        loaded_path = path;
        loaded_gpu_layers = gpu_layers;
    }

    void clear_cache() {
        last_tokens.clear();
        if (ctx) llama_memory_clear(llama_get_memory(ctx.get()), true);
    }

    void decode(const llama_token * tokens, int count, int pos, bool logits) {
        auto * batch = this->batch.get();
        llama_batch_ext_clear(batch);
        for (int i = 0; i < count; ++i) {
            const llama_pos position = pos + i;
            const auto idx = llama_batch_ext_add_token(batch, 0, tokens[i]);
            if (idx < 0) { clear_cache(); throw std::runtime_error("decode"); }
            llama_batch_ext_set_pos(batch, idx, &position);
        }
        llama_batch_ext_set_output_logits(batch, count - 1, logits);
        if (llama_process(ctx.get(), LLAMA_PROCESS_TYPE_DECODE, batch) != 0) {
            clear_cache();
            throw std::runtime_error("decode");
        }
    }

    static int integer(const json & r, const char * key, int fallback, int low, int high) {
        const auto it = r.find(key);
        if (it == r.end()) return fallback;
        if (!it->is_number_integer() || *it < low || *it > high) throw RequestError("parameters");
        return it->get<int>();
    }

    static double number(const json & r, const char * key, double fallback, double low, double high) {
        const auto it = r.find(key);
        if (it == r.end()) return fallback;
        if (!it->is_number()) throw RequestError("parameters");
        const auto n = it->get<double>();
        if (!std::isfinite(n) || n < low || n > high) throw RequestError("parameters");
        return n;
    }

public:
    void run(const json & request) {
        const auto start = std::chrono::steady_clock::now();
        const auto ms = [](auto from, auto to) { return std::chrono::duration_cast<std::chrono::milliseconds>(to - from).count(); };
        const auto & requested_limit = request.at("limit");
        if (!requested_limit.is_number_integer() || requested_limit < 256 || requested_limit > 1048576)
            throw RequestError("limit");
        const int limit = requested_limit.get<int>();
        const auto path = request.at("path").get<std::string>();
        const auto & messages = request.at("messages");
        if (!messages.is_array()) throw RequestError("json");
        const int max_tokens = integer(request, "max_tokens", 4096, 64, 32768);
        const double temperature = number(request, "temperature", 0.65, 0, 2);
        const double top_p = number(request, "top_p", 0.92, 0.000001, 1);
        const int top_k = integer(request, "top_k", 40, 1, 1000);
        const double repeat_penalty = number(request, "repeat_penalty", 1, 0.1, 4);
        int threads = integer(request, "threads", 0, 0, 256);
        if (threads == 0) threads = static_cast<int>(std::clamp(std::thread::hardware_concurrency() / 2, 1u, 12u));
        int gpu_layers = integer(request, "gpu_layers", 0, 0, 9999);
#if !L1NYUX_GPU
        gpu_layers = 0;
#else
        if (!llama_supports_gpu_offload()) gpu_layers = 0;
#endif
        bool thinking = false;
        if (request.contains("enable_thinking")) {
            if (!request["enable_thinking"].is_boolean()) throw RequestError("parameters");
            thinking = request["enable_thinking"].get<bool>();
        }
        std::vector<std::string> stops;
        if (request.contains("stop")) {
            if (!request["stop"].is_array() || request["stop"].size() > 32) throw RequestError("parameters");
            for (const auto & s : request["stop"]) {
                if (!s.is_string()) throw RequestError("parameters");
                const auto value = s.get<std::string>();
                if (value.empty() || value.size() > 1024) throw RequestError("parameters");
                stops.push_back(value);
            }
        }
        common_chat_templates_inputs input;
        input.enable_thinking = thinking;
        input.reasoning_format = thinking ? COMMON_REASONING_FORMAT_AUTO : COMMON_REASONING_FORMAT_NONE;
        try {
            input.messages = common_chat_msgs_parse_oaicompat(common_json::parse(messages.dump()));
            if (request.contains("tools") && !request["tools"].is_null()) {
                input.tools = common_chat_tools_parse_oaicompat(common_json::parse(request["tools"].dump()));
            }
        } catch (const std::bad_alloc &) {
            throw;
        } catch (const std::exception &) {
            throw RequestError("json");
        }
        if (!model) load(path, gpu_layers);
        if (path != loaded_path || gpu_layers != loaded_gpu_layers) throw RequestError("restart");
        if (!input.tools.empty() && !common_chat_templates_get_caps(templates.get()).value("supports_tool_calls", false)) {
            input.tools.clear();
        }
        const bool tools = !input.tools.empty();
        const bool structured = thinking || tools;
        input.force_pure_content = !structured;
        input.parallel_tool_calls = tools;
        const auto * vocab = llama_model_get_vocab(model.get());
        common_chat_params formatted;
        try {
            formatted = common_chat_templates_apply(templates.get(), input);
        } catch (const std::bad_alloc &) {
            throw;
        } catch (const std::exception &) {
            // Some templates support conversational roles only.
            if (input.messages.size() < 2 || input.messages.front().role != "system" ||
                input.messages[1].role != "user") throw RequestError("template");
            input.messages[1].content = input.messages[0].content + "\n\n" + input.messages[1].content;
            input.messages.erase(input.messages.begin());
            try { formatted = common_chat_templates_apply(templates.get(), input); }
            catch (const std::bad_alloc &) { throw; }
            catch (const std::exception &) { throw RequestError("template"); }
        }
        std::vector<llama_token> tokens;
        bool first = true;
        for (const auto & part : formatted.prompt.parts) {
            auto segment = common_tokenize(vocab, part.text, first, !part.is_input);
            tokens.insert(tokens.end(), segment.begin(), segment.end());
            first = false;
        }
        const int prompt = static_cast<int>(tokens.size());
        frame('P', std::to_string(prompt));
        if (prompt == 0 || prompt >= limit) throw RequestError("context:" + std::to_string(prompt));

        if (!ctx || last_limit != limit) {
            batch.reset();
            ctx.reset();
            last_tokens.clear();
            auto config = llama_context_default_params();
            config.n_ctx = limit;
            config.n_batch = std::min(512, limit);
            config.n_ubatch = config.n_batch;
            config.n_threads = threads;
            config.n_threads_batch = threads;
            ctx.reset(llama_init_from_model(model.get(), config));
            if (!ctx) throw std::runtime_error("memory");
            batch.reset(llama_batch_ext_init(ctx.get()));
            if (!batch) { ctx.reset(); throw std::runtime_error("memory"); }
            last_limit = limit;
        }
        llama_set_n_threads(ctx.get(), threads, threads);
        const int available = std::min(limit, static_cast<int>(llama_n_ctx(ctx.get())));
        if (prompt >= available) throw RequestError("context:" + std::to_string(prompt));
        int common = 0;
        while (common < prompt && common < static_cast<int>(last_tokens.size()) && tokens[common] == last_tokens[common]) ++common;
        common = std::min(common, prompt - 1);
        // Recurrent models may not support removing just part of a sequence.
        if (!llama_memory_seq_rm(llama_get_memory(ctx.get()), 0, common, -1) ||
            (common > 0 && (llama_memory_seq_pos_min(llama_get_memory(ctx.get()), 0) != 0 ||
                llama_memory_seq_pos_max(llama_get_memory(ctx.get()), 0) < common - 1))) {
            clear_cache();
            common = 0;
        }
        const auto prompt_start = std::chrono::steady_clock::now();
        for (int pos = common; pos < prompt;) {
            const int count = std::min(std::min(512, limit), prompt - pos);
            decode(tokens.data() + pos, count, pos, pos + count == prompt);
            pos += count;
        }
        last_tokens = tokens;
        const auto prompt_end = std::chrono::steady_clock::now();

        Sampler sampler(nullptr, llama_sampler_free);
        ToolSampler tool_sampler(nullptr, common_sampler_free);
        if (tools && !formatted.grammar.empty()) {
            common_params_sampling settings;
            settings.top_k = top_k;
            settings.top_p = static_cast<float>(top_p);
            settings.temp = static_cast<float>(temperature);
            settings.penalty_repeat = static_cast<float>(repeat_penalty);
            settings.min_keep = 1;
            settings.samplers = {COMMON_SAMPLER_TYPE_PENALTIES, COMMON_SAMPLER_TYPE_TOP_K,
                COMMON_SAMPLER_TYPE_TOP_P, COMMON_SAMPLER_TYPE_TEMPERATURE};
            settings.grammar = {COMMON_GRAMMAR_TYPE_TOOL_CALLS, formatted.grammar};
            settings.grammar_lazy = formatted.grammar_lazy;
            settings.generation_prompt = formatted.generation_prompt;
            try {
                common_sampling_add_preserved_tokens(settings, vocab, formatted.preserved_tokens);
                common_sampling_add_grammar_triggers(settings, vocab, std::move(formatted.grammar_triggers));
                tool_sampler.reset(common_sampler_init(model.get(), settings));
            } catch (const std::runtime_error &) { throw RequestError("template"); }
            if (!tool_sampler) throw RequestError("template");
            for (const auto token : tokens) common_sampler_accept(tool_sampler.get(), token, false);
        } else {
            sampler.reset(llama_sampler_chain_init(llama_sampler_chain_default_params()));
            if (!sampler) throw std::runtime_error("memory");
            llama_sampler_chain_add(sampler.get(), llama_sampler_init_penalties(llama_vocab_n_tokens(vocab), 64, static_cast<float>(repeat_penalty), 0, 0));
            llama_sampler_chain_add(sampler.get(), llama_sampler_init_top_k(top_k));
            llama_sampler_chain_add(sampler.get(), llama_sampler_init_top_p(static_cast<float>(top_p), 1));
            llama_sampler_chain_add(sampler.get(), llama_sampler_init_temp(static_cast<float>(temperature)));
            llama_sampler_chain_add(sampler.get(), llama_sampler_init_dist(LLAMA_DEFAULT_SEED));
            for (const auto token : tokens) llama_sampler_accept(sampler.get(), token);
        }
        common_chat_parser_params parser(formatted);
        parser.parser = std::move(formatted.parser);
        parser.generation_prompt = common_chat_input_tokenize(vocab, formatted.generation_prompt);
        common_chat_input pending, generated;
        std::string content, reasoning;
        auto last_parse = prompt_end - std::chrono::milliseconds(25);
        common_chat_msg last_partial;
        const auto emit = [&](const common_chat_input & chunk, bool final) {
            if (!structured) { if (!chunk.empty()) frame('T', chunk.text); return; }
            generated.append(chunk);
            const auto now = std::chrono::steady_clock::now();
            if (!final && (chunk.empty() || ms(last_parse, now) < 25)) return;
            last_parse = now;
            common_chat_msg parsed;
            try { parsed = common_chat_parse(generated, !final, parser); }
            catch (const std::runtime_error &) {
                if (!final) return;
                try { parsed = common_chat_parse(generated, true, parser); }
                catch (const std::runtime_error &) { parsed = last_partial; }
                // A partial parse may expose a complete JSON object before the closing tool delimiter.
                parsed.tool_calls.clear();
            }
            const auto delta = [final](char type, char replace, std::string & previous, const std::string & next) {
                if (next.compare(0, previous.size(), previous) == 0) {
                    if (next.size() > previous.size()) frame(type, next.substr(previous.size()));
                } else {
                    if (!final) return;
                    if (next.size() > 1048576) throw RequestError("output");
                    frame(replace, next);
                }
                previous = next;
            };
            delta('R', 'r', reasoning, parsed.reasoning_content);
            delta('T', 't', content, parsed.content);
            if (!final) last_partial = std::move(parsed);
            if (final && tools) {
                std::vector<std::string> calls;
                for (const auto & call : parsed.tool_calls) {
                    if (!std::any_of(input.tools.begin(), input.tools.end(), [&](const auto & tool) { return tool.name == call.name; })) continue;
                    const auto args = json::parse(call.arguments, nullptr, false);
                    if (!args.is_object()) continue;
                    auto payload = json{{"name", call.name}, {"arguments", args.dump()}}.dump();
                    if (payload.size() > 1048576 || calls.size() == 32) throw RequestError("output");
                    calls.push_back(std::move(payload));
                }
                for (const auto & call : calls) frame('C', call);
            }
        };
        stops.insert(stops.end(), formatted.additional_stops.begin(), formatted.additional_stops.end());
        int output = 0;
        long long ttft = 0;
        const int max_output = std::min(available - prompt, max_tokens);
        const auto gen_start = std::chrono::steady_clock::now();
        while (output < max_output) {
            const auto token = tool_sampler ? common_sampler_sample(tool_sampler.get(), ctx.get(), -1) : llama_sampler_sample(sampler.get(), ctx.get(), -1);
            if (tool_sampler) common_sampler_accept(tool_sampler.get(), token, true);
            if (output == 0) ttft = ms(start, std::chrono::steady_clock::now());
            // Keep every generated token in both memory and last_tokens, including the
            // last sampled token and EOG, so the next prompt can reuse the whole history.
            decode(&token, 1, static_cast<int>(last_tokens.size()), true);
            last_tokens.push_back(token);
            if (llama_vocab_is_eog(vocab, token)) break;
            ++output;
            pending.append(common_token_to_piece(vocab, token, structured), token);
            size_t keep = 0;
            bool stop = false;
            size_t cut = pending.size();
            for (const auto & marker : stops) {
                if (marker.empty()) continue;
                const auto index = pending.text.find(marker);
                if (index != std::string::npos) {
                    cut = std::min(cut, index);
                    stop = true;
                } else {
                    for (size_t n = std::min(marker.size() - 1, pending.size()); n > keep; --n) {
                        if (pending.text.compare(pending.size() - n, n, marker, 0, n) == 0) { keep = n; break; }
                    }
                }
            }
            const auto send = stop ? cut : pending.size() - keep;
            emit(pending.substr(0, send), false);
            pending = stop ? common_chat_input() : pending.substr(send);
            if (stop) break;
        }
        emit(pending, true);
        const auto end = std::chrono::steady_clock::now();
        const auto gen_ms = ms(gen_start, end);
        const double seconds = std::chrono::duration<double>(end - gen_start).count();
        frame('M', json{{"ttft_ms", ttft}, {"prompt_ms", ms(prompt_start, prompt_end)},
            {"gen_ms", gen_ms}, {"total_ms", ms(start, end)},
            {"tok_per_sec", seconds > 0 ? output / seconds : 0}, {"kv_reused", common}}.dump());
        frame('D', std::to_string(output));
    }

    void reset_after_failure() { clear_cache(); }
};
}

int main() {
    _setmode(_fileno(stdin), _O_BINARY);
    _setmode(_fileno(stdout), _O_BINARY);
    llama_backend_init();
    int status = 0;
    {
        Runtime runtime;
        std::string line;
        try {
            while (std::getline(std::cin, line)) {
                try {
                    const auto request = json::parse(line);
                    if (request == json{{"op", "ping"}, {"version", 1}}) frame('H', "spectra-local/1");
                    else runtime.run(request);
                }
                catch (const RequestError & e) { frame('E', e.what()); }
                catch (const json::exception &) { frame('E', "json"); }
                catch (const std::runtime_error & e) {
                    if (std::string(e.what()) != "decode") throw;
                    runtime.reset_after_failure();
                    frame('E', "decode");
                }
            }
            if (std::cin.bad()) status = 1;
        } catch (const std::bad_alloc &) {
            frame('E', "memory");
            status = 1;
        } catch (const std::runtime_error & e) {
            const std::string code = e.what();
            frame('E', code == "model" || code == "memory" || code == "decode" ? code : "inference");
            status = 1;
        } catch (const std::exception &) {
            frame('E', "inference");
            status = 1;
        }
    }
    llama_backend_free();
    return status;
}
