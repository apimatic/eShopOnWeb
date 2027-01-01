using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        var settings = options.Value;
        _http = http;
        _http.BaseAddress = settings.GetBaseAddress();
        FamilyHandle = settings.ProductFamilyHandle!;
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        await SendAsync<T>(path, null, cancellationToken) ?? throw new MaxioException(MaxioError.InvalidResponse);

    internal Task<T?> FindAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        SendAsync<T>(path, null, cancellationToken, allowMissing: true);

    internal async Task<T> PostAsync<T>(string path, object payload, CancellationToken cancellationToken) where T : class =>
        await SendAsync<T>(path, payload, cancellationToken) ?? throw new MaxioException(MaxioError.InvalidResponse);

    private async Task<T?> SendAsync<T>(string path, object? payload, CancellationToken cancellationToken,
        bool allowMissing = false) where T : class
    {
        // Preserve an override's path prefix even without a trailing slash.
        var uri = $"{_http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}";
        using var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post, uri);
        if (payload != null)
            request.Content = JsonContent.Create(payload, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
                return null;

            if (!response.IsSuccessStatusCode)
            {
                throw new MaxioException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict => MaxioError.Conflict,
                    HttpStatusCode.UnprocessableEntity => MaxioError.Rejected,
                    HttpStatusCode.TooManyRequests => MaxioError.RateLimited,
                    _ => MaxioError.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw new MaxioException(MaxioError.InvalidResponse);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException(MaxioError.Timeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            // Neither upstream bodies nor transport errors (which may contain URLs) belong in API responses.
            throw new MaxioException(MaxioError.InvalidResponse);
        }
    }
}
