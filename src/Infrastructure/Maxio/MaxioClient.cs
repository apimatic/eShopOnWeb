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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioException : Exception
{
    internal MaxioException(HttpStatusCode status = HttpStatusCode.BadGateway)
        : base("Billing request failed.") => Status = status;

    public HttpStatusCode Status { get; }
}

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly MaxioConcurrency _concurrency;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, MaxioConcurrency concurrency)
    {
        _http = http;
        _concurrency = concurrency;
        var settings = options.Value;
        if (settings.GetBaseAddress() is { } address && !string.IsNullOrWhiteSpace(settings.ApiKey)
            && !string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            _http.BaseAddress = address;
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:X"));
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }
    }

    internal Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        SendAsync<T>(path, null, ct);

    internal Task<T> PostAsync<T>(string path, object body, CancellationToken ct) where T : class =>
        SendAsync<T>(path, body, ct);

    private async Task<T> SendAsync<T>(string path, object? body, CancellationToken ct) where T : class
    {
        if (_http.BaseAddress is null)
            throw new MaxioException(HttpStatusCode.ServiceUnavailable);

        await _concurrency.Requests.WaitAsync(ct);
        try
        {
            if (_concurrency.IsThrottled)
                throw new MaxioException(HttpStatusCode.TooManyRequests);

            // Preserve an override's path prefix even without a trailing slash.
            var url = $"{_http.BaseAddress.AbsoluteUri.TrimEnd('/')}/{path}";
            using var response = body is null
                ? await _http.GetAsync(url, ct)
                : await _http.PostAsJsonAsync(url, body, Json, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                _concurrency.BackOff();

            if (!response.IsSuccessStatusCode)
                throw new MaxioException(response.StatusCode);

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new MaxioException();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException(HttpStatusCode.GatewayTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            throw new MaxioException();
        }
        finally
        {
            _concurrency.Requests.Release();
        }
    }
}
