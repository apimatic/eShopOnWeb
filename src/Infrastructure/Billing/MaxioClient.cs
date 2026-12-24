using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly MaxioConcurrency _limits;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, MaxioConcurrency limits, ILogger<MaxioClient> logger)
    {
        _http = http;
        _limits = limits;
        _logger = logger;
        _http.BaseAddress = options.Value.GetBaseAddress();
        Family = options.Value.ProductFamilyHandle!;
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.Value.ApiKey}:X"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.Timeout = TimeSpan.FromSeconds(120);
    }

    internal string Family { get; }

    internal async Task<Customer?> LookupAsync(string reference, CancellationToken ct)
    {
        var result = await SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, ct, allowMissing: true);
        return result == null ? null : result.Customer ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        (await SendAsync<T>(path, null, ct))!;

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken ct) where T : class =>
        (await SendAsync<T>(path, body, ct))!;

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken ct, bool allowMissing = false) where T : class
    {
        // Relative URLs must retain any path prefix in the configured API base, even without a trailing slash.
        var address = _http.BaseAddress!.AbsoluteUri;
        var url = address.EndsWith('/') ? address + path : address + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);

        await _limits.Requests.WaitAsync(ct);
        try
        {
            if (_limits.Paused) throw new BillingException(BillingFailure.Unavailable);
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound && allowMissing) return null;
            if (!response.IsSuccessStatusCode)
            {
                // Never log URLs, request headers, customer data or upstream error bodies.
                _logger.LogWarning("Billing {Method} for {Resource} returned HTTP {Status}", request.Method, typeof(T).Name, (int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.TooManyRequests) _limits.BackOff();
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict => BillingFailure.Conflict,
                    HttpStatusCode.UnprocessableEntity when body != null => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingFailure.Unavailable,
                    HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => BillingFailure.Timeout,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
        finally
        {
            _limits.Requests.Release();
        }
    }
}
