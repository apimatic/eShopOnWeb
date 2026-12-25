using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Core.Response;

internal sealed class JsonSseResponse<TResponse> : IResponse<IAsyncEnumerable<TResponse>>
{
    private readonly JsonSerializerOptions _options;
    private readonly byte[]? _sentinelBytes;
    private readonly Func<SseFrame, byte[]> _readJson;

    public JsonSseResponse(string? sentinel, JsonConverter? jsonConverter, Func<SseFrame, byte[]> readJson)
    {
        _sentinelBytes = sentinel is null ? null : Encoding.UTF8.GetBytes(sentinel);
        _options = jsonConverter.ToWebReadOptions();
        _readJson = readJson;
    }

    public HttpCompletionOption Completion => HttpCompletionOption.ResponseHeadersRead;

    public ValueTask<IAsyncEnumerable<TResponse>> Map(
        ResponseContext context,
        CancellationToken cancellationToken)
    {
        return new ValueTask<IAsyncEnumerable<TResponse>>(Enumerate(cancellationToken));

        async IAsyncEnumerable<TResponse> Enumerate([EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var frame in SseFrameReader
                               .EnumerateFrames(context, _sentinelBytes, ct)
                               .ConfigureAwait(false))
            {
                TResponse value;
                try
                {
                    value = JsonSerializer.Deserialize<TResponse>(_readJson(frame), _options)!;
                }
                catch (JsonException ex)
                {
                    throw ResponseDeserializationException.For(context, typeof(TResponse),
                        $"{context.Call} received a Server-Sent Events frame that could not be deserialized into {typeof(TResponse).Name}.", ex);
                }

                yield return value;
            }
        }
    }
}

internal static class JsonSseResponse
{
    public static JsonSseResponse<TResponse> Create<TResponse>(JsonConverter? converter = null) =>
        new(null, converter, static frame => frame.Data);

    public static JsonSseResponse<TResponse> Create<TResponse>(string sentinel, JsonConverter? converter = null) =>
        new(sentinel, converter, static frame => frame.Data);

    public static JsonSseResponse<TResponse> CreateItem<TResponse>(JsonConverter? converter = null) =>
        new(null, converter, static frame => JsonSerializer.SerializeToUtf8Bytes(frame));

    public static JsonSseResponse<TResponse> CreateItem<TResponse>(string sentinel, JsonConverter? converter = null) =>
        new(sentinel, converter, static frame => JsonSerializer.SerializeToUtf8Bytes(frame));
}
