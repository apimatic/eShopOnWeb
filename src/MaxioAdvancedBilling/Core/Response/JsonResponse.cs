using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Core.Response;

internal sealed class JsonResponse<TResponse> : IResponse<TResponse>
{
    private readonly JsonSerializerOptions _options;

    public JsonResponse(JsonConverter? jsonConverter) => _options = jsonConverter.ToWebReadOptions();

    public HttpCompletionOption Completion => HttpCompletionOption.ResponseContentRead;

    public async ValueTask<TResponse> Map(ResponseContext context, CancellationToken cancellationToken)
    {
        using (context.Response)
        {
            var responseStream = await context.Response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return (await JsonSerializer.DeserializeAsync<TResponse>(responseStream, _options, cancellationToken)
                    .ConfigureAwait(false))!;
            }
            catch (JsonException ex)
            {
                throw ResponseDeserializationException.For(context, typeof(TResponse),
                    $"{context.Call} returned a body that could not be deserialized into {typeof(TResponse).Name}.", ex);
            }
        }
    }
}

internal static class JsonResponse
{
    public static JsonResponse<TResponse> Create<TResponse>(JsonConverter? converter = null) => new(converter);
}
