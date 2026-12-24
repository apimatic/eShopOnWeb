using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public enum MaxioFailure { Configuration, Conflict, Rejected, RateLimited, Timeout, Upstream, UnknownPlan }

public sealed class MaxioException(MaxioFailure failure) : Exception("Subscription billing request failed.")
{
    public MaxioFailure Failure { get; } = failure;
}

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioClient> _logger;
    internal string Family { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, IMemoryCache cache, ILogger<MaxioClient> logger)
    {
        var settings = options.Value;
        _http = http;
        _http.BaseAddress = settings.GetBaseAddress();
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:X")));
        Family = settings.ProductFamilyHandle!;
        _cache = cache;
        _logger = logger;
    }

    internal async Task<T?> SendAsync<T>(string path, CancellationToken ct, object? body = null, bool allowMissing = false)
        where T : class
    {
        var site = _http.BaseAddress!;
        if (_cache.TryGetValue(site, out _))
            throw new MaxioException(MaxioFailure.RateLimited);

        // Append rather than resolve a relative URI: an override may have a path without a trailing slash.
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post,
            site.AbsoluteUri.TrimEnd('/') + "/" + path);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Billing {Method} returned HTTP {Status}", request.Method, (int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    _cache.Set(site, true, TimeSpan.FromMinutes(2));

                throw new MaxioException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict => MaxioFailure.Conflict,
                    HttpStatusCode.UnprocessableEntity => MaxioFailure.Rejected,
                    HttpStatusCode.TooManyRequests => MaxioFailure.RateLimited,
                    HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => MaxioFailure.Timeout,
                    _ => MaxioFailure.Upstream
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new JsonException();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException(MaxioFailure.Timeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException)
        {
            // Do not propagate provider bodies, URLs, or customer details through the API's error middleware.
            _logger.LogWarning("Billing {Method} failed: {Failure}", request.Method, ex.GetType().Name);
            throw new MaxioException(MaxioFailure.Upstream);
        }
    }
}
