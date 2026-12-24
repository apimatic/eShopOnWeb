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

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
        _http.BaseAddress = options.Value.GetBaseAddress();
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.Value.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken token) where T : class =>
        await SendAsync<T>(path, null, false, token) ?? throw new BillingException(BillingError.InvalidResponse);

    internal Task<T?> LookupAsync<T>(string resource, string reference, CancellationToken token) where T : class =>
        SendAsync<T>($"{resource}/lookup.json?reference={Uri.EscapeDataString(reference)}", null, true, token);

    // Maxio enforces site-wide unique references. If a concurrent writer wins or the
    // response is lost, read the authoritative result; never blindly replay a POST.
    internal async Task<(T Result, bool Created)> FindOrCreateAsync<T>(string resource, string reference,
        object body, CancellationToken token) where T : class
    {
        var existing = await LookupAsync<T>(resource, reference, token);
        if (existing != null) return (existing, false);

        try
        {
            var result = await SendAsync<T>($"{resource}.json", body, false, token);
            return (result!, true);
        }
        catch (BillingException) when (!token.IsCancellationRequested)
        {
            existing = await LookupAsync<T>(resource, reference, token);
            if (existing == null) throw;
            return (existing, false);
        }
    }

    private async Task<T?> SendAsync<T>(string path, object? body, bool allowMissing, CancellationToken token)
        where T : class
    {
        // Preserve an override's entire path prefix, even without a trailing slash.
        var url = $"{_http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}";
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, token);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Billing provider returned HTTP {Status} on {Method}", (int)response.StatusCode, request.Method);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity when body != null => BillingError.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError
                        => BillingError.Unavailable,
                    _ => BillingError.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, token)
                ?? throw new BillingException(BillingError.InvalidResponse);
        }
        catch (JsonException)
        {
            throw new BillingException(BillingError.InvalidResponse);
        }
        catch (HttpRequestException)
        {
            throw new BillingException(BillingError.Unavailable);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new BillingException(BillingError.Unavailable);
        }
    }
}
