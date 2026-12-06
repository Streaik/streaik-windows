using System.Text.Json;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

/// <summary>Observes native frames once, independently of which parts are rendered or replayed.</summary>
internal sealed class DirectChatMetrics(ChatProtocol protocol, ProviderProfile provider, string requestedModel, TimeProvider clock)
{
    private const long MaxSafeTokens = 9_007_199_254_740_991;
    private readonly long _started = clock.GetTimestamp();
    private long? _first, _last, _input, _output, _total, _cacheRead, _cacheWrite;
    private string? _resolvedModel;
    private double? _reportedCost;
    private (long Input, long Output)? _chatPricingTokens;
    private bool _unpriced, _invalidUsage, _failed;

    internal void Observe(JsonElement frame)
    {
        var type = String(frame, "type");
        var envelope = protocol switch
        {
            ChatProtocol.Responses => Value(frame, "response"),
            ChatProtocol.Messages => Value(frame, "message"),
            _ => frame
        };
        if (String(envelope, "model") is { Length: > 0 } model) _resolvedModel = model;
        var usage = Value(frame, "usage");
        if (usage.ValueKind != JsonValueKind.Object) usage = Value(envelope, "usage");
        _unpriced |= UnpricedTier(frame) || UnpricedTier(envelope) || UnpricedTier(usage) || HasExtraUsage(usage);

        var hasOutput = protocol switch
        {
            ChatProtocol.Responses => ObserveResponses(frame, envelope, usage, type),
            ChatProtocol.Messages => ObserveMessages(frame, usage, type),
            ChatProtocol.ChatCompletions => ObserveCompletions(frame, usage),
            _ => false
        };
        if (!hasOutput) return;
        _last = clock.GetTimestamp();
        _first ??= _last;
    }

    private bool ObserveResponses(JsonElement frame, JsonElement response, JsonElement usage, string? type)
    {
        if (type is "response.output_item.added" or "response.output_item.done") _unpriced |= UnpricedResponseItem(Value(frame, "item"));
        if (type == "response.completed")
        {
            Read(ref _input, usage, "input_tokens");
            Read(ref _output, usage, "output_tokens");
            _total = Tokens(Value(usage, "total_tokens"));
            var details = Value(usage, "input_tokens_details");
            Read(ref _cacheRead, details, "cached_tokens");
            Read(ref _cacheWrite, details, "cache_write_tokens");
            if (Value(response, "output") is { ValueKind: JsonValueKind.Array } output)
                _unpriced |= output.EnumerateArray().Any(UnpricedResponseItem);
        }
        return type is "response.output_text.delta" or "response.refusal.delta" or "response.reasoning_text.delta"
            or "response.reasoning_summary_text.delta" or "response.function_call_arguments.delta" or "response.mcp_call_arguments.delta"
            or "response.custom_tool_call_input.delta" or "response.code_interpreter_call_code.delta" or "response.shell_call_command.delta"
            && Has(frame, "delta");
    }

    private bool ObserveMessages(JsonElement frame, JsonElement usage, string? type)
    {
        if (type is "message_start" or "message_delta" or "message_stop")
        {
            // Anthropic reports uncached input separately, and sends cumulative output on message_delta.
            Read(ref _input, usage, "input_tokens");
            Read(ref _output, usage, "output_tokens");
            Read(ref _cacheRead, usage, "cache_read_input_tokens");
            Read(ref _cacheWrite, usage, "cache_creation_input_tokens");
            _failed |= FailedReason(String(Value(frame, "delta"), "stop_reason"));
        }
        if (type == "content_block_start" && String(Value(frame, "content_block"), "type") is { } block)
            _unpriced |= block is "server_tool_use" or "mcp_tool_use" or "advisor_tool_use" || block.EndsWith("_tool_result", StringComparison.Ordinal);
        if (type != "content_block_delta") return false;
        var delta = Value(frame, "delta");
        return String(delta, "type") switch
        {
            "text_delta" => Has(delta, "text"),
            "thinking_delta" => Has(delta, "thinking"),
            "input_json_delta" => Has(delta, "partial_json"),
            _ => false
        };
    }

    private bool ObserveCompletions(JsonElement frame, JsonElement usage)
    {
        // Chat cost-only tails must not replace counters or their cache details with zeros.
        Read(ref _input, usage, "prompt_tokens");
        Read(ref _output, usage, "completion_tokens");
        if (Tokens(Value(usage, "prompt_tokens")) is { } input && Tokens(Value(usage, "completion_tokens")) is { } output)
        {
            _chatPricingTokens = (input, output);
            var details = Value(usage, "prompt_tokens_details");
            _cacheRead = _cacheWrite = null;
            Read(ref _cacheRead, details, "cached_tokens");
            Read(ref _cacheWrite, details, "cache_write_tokens");
        }
        if (provider.Id == "openrouter") _reportedCost = ReplyUsage.Number(Value(usage, "cost")) ?? _reportedCost;

        if (Value(frame, "choices") is not { ValueKind: JsonValueKind.Array } choices || choices.GetArrayLength() == 0) return false;
        var choice = choices[0];
        _failed |= FailedReason(String(choice, "finish_reason"));
        var delta = Value(choice, "delta");
        return Has(delta, "content") || Has(delta, "refusal") || Has(delta, "reasoning") || Has(delta, "reasoning_content")
            || Has(delta, "thinking") || Has(Value(delta, "function_call"), "arguments")
            || Value(delta, "tool_calls") is { ValueKind: JsonValueKind.Array } calls && calls.EnumerateArray().Any(call => Has(Value(call, "function"), "arguments"));
    }

    internal void Complete(ReplyAccumulator reply)
    {
        if (_failed) return;
        var read = _cacheRead ?? 0;
        var write = _cacheWrite ?? 0;
        var input = protocol == ChatProtocol.Messages && _input is { } ordinary ? Safe(ordinary + read + write) : _input;
        var total = _total ?? (input is { } i && _output is { } o ? Safe(i + o) : null);
        var cost = provider.Id == "openrouter" ? _reportedCost : protocol == ChatProtocol.ChatCompletions
            ? Estimate(_chatPricingTokens?.Input, _chatPricingTokens?.Output, read, write) : Estimate(input, _output, read, write);
        var ttft = _first is { } first ? Duration(_started, first) : (double?)null;
        var interval = _first is { } from && _last is { } to ? Duration(from, to) : 0;
        double? tps = interval > 0 && _output is { } output ? output / interval : null;
        reply.RecordDirectMetrics(input, _output, total, cost, ttft, tps);
    }

    private double? Estimate(long? input, long? output, long read, long write)
    {
        if (_unpriced || _invalidUsage || input is not { } prompt || output is not { } completion
            || read + write > prompt || prompt + completion == 0) return null;
        var prefix = provider.Id + "/";
        var resolved = _resolvedModel is { } id ? id.StartsWith(prefix, StringComparison.Ordinal) ? id : prefix + id : null;
        var rates = Rates(resolved) ?? Rates(requestedModel);
        if (rates is not { } price || read > 0 && price.Read is null || write > 0 && price.Write is null) return null;
        var cost = (prompt - read - write) * price.Input + completion * price.Output + read * (price.Read ?? 0) + write * (price.Write ?? 0);
        return double.IsFinite(cost) ? cost : null;
    }

    private (double Input, double Output, double? Read, double? Write)? Rates(string? id)
    {
        if (id is null || provider.TokenPricing?.TryGetValue(id, out var row) != true ||
            ReplyUsage.Number(Value(row, "input")) is not { } input || ReplyUsage.Number(Value(row, "output")) is not { } output) return null;
        return (input, output, ReplyUsage.Number(Value(row, "cacheRead")), ReplyUsage.Number(Value(row, "cacheWrite")));
    }

    private void Read(ref long? count, JsonElement usage, string key)
    {
        var value = Value(usage, key);
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return;
        if (Tokens(value) is { } tokens) count = tokens;
        else _invalidUsage = true;
    }

    private double Duration(long start, long end) => clock.GetElapsedTime(start, end).TotalSeconds;
    private static long? Safe(long value) => value <= MaxSafeTokens ? value : null;
    private static long? Tokens(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var count)
        && count >= 0 && count <= MaxSafeTokens && count == Math.Truncate(count) ? (long)count : null;
    private static bool Has(JsonElement value, string key) => String(value, key) is { Length: > 0 };
    private static bool FailedReason(string? reason) => reason is "error" or "interrupted" or "abort" or "cancelled" or "canceled";
    private static bool UnpricedTier(JsonElement value) => Value(value, "service_tier") is var tier
        && tier.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
        && String(value, "service_tier") is not ("auto" or "default" or "standard");

    private static bool UnpricedResponseItem(JsonElement item) => String(item, "type") is { } type
        && type is not ("message" or "reasoning" or "function_call" or "custom_tool_call");

    private static bool HasExtraUsage(JsonElement usage)
    {
        var prompt = Value(usage, "prompt_tokens_details");
        if (prompt.ValueKind != JsonValueKind.Object) prompt = Value(usage, "input_tokens_details");
        var completion = Value(usage, "completion_tokens_details");
        if (completion.ValueKind != JsonValueKind.Object) completion = Value(usage, "output_tokens_details");
        return Positive(prompt, "audio_tokens") || Positive(prompt, "image_tokens") || Positive(prompt, "orchestration_input_tokens")
            || Positive(completion, "audio_tokens") || Positive(completion, "image_tokens") || Positive(completion, "orchestration_output_tokens")
            || Positive(Value(usage, "cache_creation"), "ephemeral_1h_input_tokens")
            || Value(usage, "server_tool_use").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            || Value(usage, "iterations") is { ValueKind: JsonValueKind.Array } iterations && iterations.GetArrayLength() > 0;
    }

    private static bool Positive(JsonElement value, string key) => Value(value, key) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetDouble(out var parsed) && parsed > 0;
}
