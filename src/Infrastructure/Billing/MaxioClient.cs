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
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
        _http.BaseAddress = options.Value.GetBaseAddress();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.Value.ApiKey}:x")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        Family = options.Value.ProductFamilyHandle ?? string.Empty;
    }

    internal string Family { get; }

    internal async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, null, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    internal Task<CustomerResponse?> LookupAsync(string reference, CancellationToken ct) =>
        SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, ct, true);

    // Maxio consumes the token even on failure. Never replay a write blindly or infer
    // success from HTTP 409. Read back the resource associated with this shopper.
    internal async Task<(T Response, bool Created)> CreateAsync<T>(string path, object body, Func<Task<T?>> readBack, CancellationToken ct)
        where T : class
    {
        try
        {
            var result = await SendAsync<T>(path, body, ct);
            return (result ?? throw new BillingException(BillingFailure.InvalidResponse), true);
        }
        catch (BillingException) when (!ct.IsCancellationRequested)
        {
            var existing = await readBack();
            if (existing != null)
                return (existing, false);

            throw;
        }
    }

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken ct, bool allowMissing = false)
        where T : class
    {
        // An unconfigured billing integration must not disable ordinary commerce.
        if (_http.BaseAddress == null)
            throw new BillingException(BillingFailure.Unavailable);

        // Keep a proxy's entire path prefix even if it lacks a trailing slash.
        if (!_http.BaseAddress.AbsoluteUri.EndsWith('/'))
            path = $"{_http.BaseAddress.AbsoluteUri}/{path}";

        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body != null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
                return null;

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Method} returned HTTP {Status}", request.Method, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict when body != null => BillingFailure.Pending,
                    HttpStatusCode.UnprocessableEntity when body != null => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogWarning("Maxio request failed with {ErrorType}", ex.GetType().Name);
            throw new BillingException(ex is JsonException or NotSupportedException
                ? BillingFailure.InvalidResponse : BillingFailure.Unavailable);
        }
    }
}
