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
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        var settings = options.Value;
        _http = http;
        _http.BaseAddress = settings.GetBaseAddress();
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.MaxResponseContentBufferSize = 16 * 1024 * 1024;
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:X")));
        FamilyHandle = settings.ProductFamilyHandle!;
        _logger = logger;
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken token) where T : class =>
        (await SendAsync<T>(path, null, token))!;

    internal Task<T?> LookupAsync<T>(string path, CancellationToken token) where T : class =>
        SendAsync<T>(path, null, token, HttpStatusCode.NotFound);

    // Maxio reports a duplicate reference as a validation error. The caller must
    // re-read by reference before treating a rejected write as a successful replay.
    internal Task<T?> CreateAsync<T>(string path, object body, CancellationToken token) where T : class =>
        SendAsync<T>(path, body, token, HttpStatusCode.UnprocessableEntity);

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken token,
        HttpStatusCode? expectedError = null) where T : class
    {
        // Append rather than resolve a relative URI: preserve a configured base path even without a trailing slash.
        var url = _http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await _http.SendAsync(request, token);
            if (response.StatusCode == expectedError) return null;
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Billing {Method} returned HTTP {Status}", request.Method, (int)response.StatusCode);
                throw new BillingException(BillingFailure.Unavailable);
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, token)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (JsonException)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (HttpRequestException)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
    }
}
