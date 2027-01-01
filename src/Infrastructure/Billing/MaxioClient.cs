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
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
        var settings = options.Value;
        _http.BaseAddress = settings.GetBaseAddress();
        FamilyHandle = settings.ProductFamilyHandle!;
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:X"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    internal Task<CustomerResponse?> LookupAsync(string reference, CancellationToken ct) =>
        RequestAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            ct, body: null, allowNotFound: true);

    internal async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null)
        where T : class =>
        await RequestAsync<T>(path, ct, body, allowNotFound: false) ?? throw new BillingException();

    private async Task<T?> RequestAsync<T>(string path, CancellationToken ct, object? body, bool allowNotFound)
        where T : class
    {
        // Keep a configured base path even when the override has no trailing slash.
        var url = _http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path;
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound)
                {
                    return null;
                }

                _logger.LogWarning("Maxio {Method} for {Resource} returned {StatusCode}",
                    request.Method, typeof(T).Name, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict => BillingFailure.Conflict,
                    HttpStatusCode.UnprocessableEntity => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingFailure.Unavailable,
                    HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => BillingFailure.Timeout,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new BillingException();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} for {Resource} timed out", request.Method, typeof(T).Name);
            throw new BillingException(BillingFailure.Timeout);
        }
        catch (HttpRequestException)
        {
            _logger.LogWarning("Maxio {Method} for {Resource} failed", request.Method, typeof(T).Name);
            throw new BillingException(BillingFailure.Unavailable);
        }
        catch (JsonException)
        {
            _logger.LogWarning("Maxio returned invalid data for {Resource}", typeof(T).Name);
            throw new BillingException();
        }
    }
}
