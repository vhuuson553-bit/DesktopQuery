using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace DesktopSearch;

internal enum DeepSeekStreamStage { BatchStarted, Reasoning, Answer }

internal readonly record struct DeepSeekStreamUpdate(int Batch, int BatchCount, DeepSeekStreamStage Stage, string? Text = null);

internal static class DeepSeekClassificationStream
{
    private const int MaxAnswerLength = 256_000;

    public static async Task<string> ReadAsync(HttpContent content, Action<DeepSeekStreamStage, string?> progress, CancellationToken token)
    {
        using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var mediaType = content.Headers.ContentType?.MediaType;
        var firstLine = await reader.ReadLineAsync(token).ConfigureAwait(false);
        while (firstLine is not null && string.IsNullOrWhiteSpace(firstLine))
            firstLine = await reader.ReadLineAsync(token).ConfigureAwait(false);

        if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase) ||
            firstLine?.StartsWith("data:", StringComparison.Ordinal) == true ||
            firstLine?.StartsWith(':') == true)
            return await ReadEventsAsync(reader, firstLine, progress, token).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(firstLine + await reader.ReadToEndAsync(token).ConfigureAwait(false));
        var choices = doc.RootElement.GetProperty("choices");
        if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            throw new JsonException("DeepSeek 未返回归类建议。");
        var choice = choices[0];
        CheckFinishReason(GetText(choice, "finish_reason"));
        var message = choice.GetProperty("message");
        if (GetText(message, "reasoning_content") is { Length: > 0 } reasoning)
            progress(DeepSeekStreamStage.Reasoning, reasoning);
        progress(DeepSeekStreamStage.Answer, null);
        return GetText(message, "content") ?? "";
    }

    private static async Task<string> ReadEventsAsync(StreamReader reader, string? line,
        Action<DeepSeekStreamStage, string?> progress, CancellationToken token)
    {
        var answer = new StringBuilder();
        var eventData = new StringBuilder();
        var writing = false;
        var finished = false;
        do
        {
            if (line is not null && line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (eventData.Length > 0)
                    eventData.Append('\n');
                eventData.Append(line.AsSpan(5).TrimStart(' '));
            }
            else if (string.IsNullOrEmpty(line) && eventData.Length > 0)
            {
                var data = eventData.ToString();
                eventData.Clear();
                if (data.Trim() == "[DONE]")
                {
                    finished = true;
                    break;
                }
                using var doc = JsonDocument.Parse(data);
                if (doc.RootElement.TryGetProperty("error", out var apiError))
                    throw new InvalidOperationException(GetText(apiError, "message") ?? "DeepSeek 流式请求失败。");
                if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                    choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
                {
                    var choice = choices[0];
                    if (choice.TryGetProperty("delta", out var delta))
                    {
                        if (GetText(delta, "reasoning_content") is { Length: > 0 } reasoning)
                            progress(DeepSeekStreamStage.Reasoning, reasoning);
                        if (GetText(delta, "content") is { Length: > 0 } text)
                        {
                            if (answer.Length + text.Length > MaxAnswerLength)
                                throw new JsonException("DeepSeek 返回的归类结果过长。");
                            answer.Append(text);
                            if (!writing)
                            {
                                writing = true;
                                progress(DeepSeekStreamStage.Answer, null);
                            }
                        }
                    }
                    var reason = GetText(choice, "finish_reason");
                    CheckFinishReason(reason);
                    finished |= reason == "stop";
                }
            }
            if (line is null)
                break;
            line = await reader.ReadLineAsync(token).ConfigureAwait(false);
        } while (true);

        if (!finished)
            throw new IOException("DeepSeek 的回复在完成前中断。");
        return answer.ToString();
    }

    private static string? GetText(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void CheckFinishReason(string? reason)
    {
        if (reason == "length")
            throw new JsonException("DeepSeek 的输出达到长度上限，归类结果不完整。");
        if (reason is not null and not "stop")
            throw new JsonException("DeepSeek 未完成归类回复。");
    }
}
