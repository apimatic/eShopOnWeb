using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        options.Value.Configure(http);
        FamilyHandle = options.Value.ProductFamilyHandle;
        _http = http;
        _logger = logger;
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken token) where T : class =>
        await SendAsync<T>(path, null, false, token) ?? throw new BillingException(BillingFailure.InvalidResponse);

    internal Task<T?> LookupAsync<T>(string path, CancellationToken token) where T : class =>
        SendAsync<T>(path, null, true, token);

    internal async Task<T> PostAsync<T>(string path, object payload, CancellationToken token) where T : class =>
        await SendAsync<T>(path, payload, false, token) ?? throw new BillingException(BillingFailure.InvalidResponse);

    private async Task<T?> SendAsync<T>(string path, object? payload, bool allowMissing, CancellationToken token) where T : class
    {
        using var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (payload != null) request.Content = JsonContent.Create(payload, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, token);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                // Never log customer data, credentials, URLs or Maxio error bodies.
                _logger.LogWarning("Maxio {Method} returned HTTP {Status}", request.Method, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity when payload != null => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, token)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout);
        }
        catch (HttpRequestException)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
        catch (JsonException)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
    }
}
