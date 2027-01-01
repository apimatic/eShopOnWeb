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
        if (!settings.IsValid())
        {
            logger.LogError("Maxio configuration is missing or invalid");
            throw new BillingException(BillingFailure.Unavailable);
        }

        FamilyHandle = settings.ProductFamilyHandle;
        _logger = logger;
        _http = http;
        _http.BaseAddress = new Uri(string.IsNullOrWhiteSpace(settings.BaseUrl)
            ? $"https://{settings.Subdomain}.chargify.com/"
            : settings.BaseUrl);
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:X"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, null, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, body, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    internal Task<CustomerResponse?> FindCustomerAsync(string reference, CancellationToken ct) =>
        SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null, ct, allowNotFound: true);

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken ct,
        bool allowNotFound = false) where T : class
    {
        // Keep any prefix on the configured base address, even without a trailing slash.
        var address = _http.BaseAddress!.AbsoluteUri;
        var url = address.EndsWith('/') ? address + path : address + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Method} for {Resource} returned {Status}",
                    request.Method, typeof(T).Name, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict when body != null => BillingFailure.EnrollmentPending,
                    HttpStatusCode.UnprocessableEntity when body != null => BillingFailure.EnrollmentRejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError
                        => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio request for {Resource} timed out", typeof(T).Name);
            throw new BillingException(BillingFailure.Unavailable);
        }
        catch (HttpRequestException)
        {
            _logger.LogWarning("Could not reach Maxio for {Resource}", typeof(T).Name);
            throw new BillingException(BillingFailure.Unavailable);
        }
        catch (JsonException)
        {
            _logger.LogWarning("Invalid Maxio response for {Resource}", typeof(T).Name);
            throw new BillingException(BillingFailure.InvalidResponse);
        }
    }
}
