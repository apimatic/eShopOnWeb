using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Core.ErrorResponse;

public sealed class RawError
{
    private static readonly JsonSerializerOptions SerializerOptions = new() { RespectNullableAnnotations = true };

    private readonly byte[] _content;

    public HttpStatusCode StatusCode { get; }

    private RawError(HttpStatusCode statusCode, byte[] content)
    {
        StatusCode = statusCode;
        _content = content;
    }

    internal static async Task<RawError> Create(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return new RawError(response.StatusCode, content);
    }

    public ReadOnlyMemory<byte> ReadAsBytes() => _content;

    public string ReadAsString() => Encoding.UTF8.GetString(_content);

    public T? ReadAsJson<T>() => JsonSerializer.Deserialize<T>(_content, SerializerOptions);
}

internal sealed class RawErrorResponse : IErrorResponse<RawError>
{
    public static RawErrorResponse Instance { get; } = new();

    private RawErrorResponse() { }

    public Task<RawError> Map(ResponseContext context, CancellationToken cancellationToken) =>
        RawError.Create(context.Response, cancellationToken);
}
