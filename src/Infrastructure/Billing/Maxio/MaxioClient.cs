using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Typed client for the Maxio Advanced Billing operations used by the store. Each public method is one
/// operation of the OpenAPI specification; failures surface as <see cref="BillingException"/>.
/// </summary>
public class MaxioClient
{
    private const int MaxReadRetries = 2;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>listProductsForProductFamily, addressing the family by handle.</summary>
    public async Task<IReadOnlyList<ProductResponse>> ListProductsForProductFamilyAsync(
        string familyHandle, int page, int perPage, CancellationToken cancellationToken)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?page={page}&per_page={perPage}";
        return await GetAsync<List<ProductResponse>>(path, cancellationToken)
            ?? throw new BillingException(BillingFailure.NotConfigured,
                "Billing is not available: the configured product family was not found.");
    }

    /// <summary>readCustomerByReference. Null when no customer has the reference.</summary>
    public Task<CustomerResponse?> ReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken) =>
        GetAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

    /// <summary>createCustomer</summary>
    public Task<CustomerResponse> CreateCustomerAsync(CreateCustomerRequest request, CancellationToken cancellationToken) =>
        PostAsync<CreateCustomerRequest, CustomerResponse>("customers.json", request, cancellationToken);

    /// <summary>listCustomerSubscriptions</summary>
    public async Task<IReadOnlyList<SubscriptionResponse>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken) =>
        await GetAsync<List<SubscriptionResponse>>($"customers/{customerId}/subscriptions.json", cancellationToken)
            ?? throw new BillingException(BillingFailure.Unexpected, "The billing system no longer knows this customer.");

    /// <summary>findSubscription. Null when no subscription has the reference.</summary>
    public Task<SubscriptionResponse?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        GetAsync<SubscriptionResponse>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

    /// <summary>createSubscription</summary>
    public Task<SubscriptionResponse> CreateSubscriptionAsync(CreateSubscriptionRequest request, CancellationToken cancellationToken) =>
        PostAsync<CreateSubscriptionRequest, SubscriptionResponse>("subscriptions.json", request, cancellationToken);

    /// <summary>Reads are safe to repeat, so transient failures are retried. Returns null on 404.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var response = await SendAsync(HttpMethod.Get, path, content: null, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound) return null;

                if (attempt < MaxReadRetries && IsTransient(response.StatusCode))
                {
                    await Task.Delay(RetryDelay(response, attempt), cancellationToken);
                    continue;
                }

                return await ReadAsync<T>(response, path, cancellationToken);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.Unavailable
                && ex.InnerException is not null && attempt < MaxReadRetries)
            {
                await Task.Delay(RetryDelay(null, attempt), cancellationToken);
            }
        }
    }

    // Writes are never retried here: the caller first has to check whether the write took effect.
    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken cancellationToken)
        where TResponse : class
    {
        using var content = JsonContent.Create(body, options: Json);
        // Buffer so a Content-Length is sent rather than a chunked body.
        await content.LoadIntoBufferAsync();
        using var response = await SendAsync(HttpMethod.Post, path, content, cancellationToken);
        return await ReadAsync<TResponse>(response, path, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(BaseAddress(), path)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            return await _http.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} got no response", method, WithoutQuery(path));
            throw new BillingException(BillingFailure.Unavailable, "The billing system could not be reached. Please try again.", ex);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, string path, CancellationToken cancellationToken)
        where T : class
    {
        if (!response.IsSuccessStatusCode)
        {
            throw await FailureAsync(response, path, cancellationToken);
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw new JsonException("Empty response body.");
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body for {Path}", WithoutQuery(path));
            throw new BillingException(BillingFailure.Unexpected, "The billing system returned an unreadable response.", ex);
        }
    }

    private async Task<BillingException> FailureAsync(HttpResponseMessage response, string path, CancellationToken cancellationToken)
    {
        var status = response.StatusCode;
        var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
        _logger.LogWarning("Maxio request for {Path} failed with {StatusCode}: {Errors}",
            WithoutQuery(path), (int)status, string.Join("; ", errors));

        return status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new BillingException(BillingFailure.NotConfigured,
                "Billing is not available: the billing system refused this application's credentials."),
            HttpStatusCode.UnprocessableEntity => new BillingException(BillingFailure.Rejected,
                errors.Count > 0
                    ? $"The billing system rejected the request: {string.Join("; ", errors)}"
                    : "The billing system rejected the request."),
            _ when IsTransient(status) => new BillingException(BillingFailure.Unavailable,
                "The billing system is temporarily unavailable. Please try again."),
            _ => new BillingException(BillingFailure.Unexpected, "The billing system could not process the request.")
        };
    }

    /// <summary>
    /// The specification's error bodies carry <c>errors</c> as a list of messages (Error-List-Response)
    /// or, for customers, as an object naming the field (Customer-Error-Response).
    /// </summary>
    private static IReadOnlyList<string> ParseErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            return errors.ValueKind switch
            {
                JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                JsonValueKind.Object => errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}").ToList(),
                _ => new[] { errors.ToString() }
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private Uri BaseAddress()
    {
        var missing = _options.MissingSettings();
        try
        {
            if (missing.Count > 0)
            {
                throw new InvalidOperationException($"Missing settings: {string.Join(", ", missing)}");
            }
            return _options.ResolveBaseAddress();
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError("Maxio is not configured. {Reason}", ex.Message);
            throw new BillingException(BillingFailure.NotConfigured, "Billing is not configured for this deployment.", ex);
        }
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status == HttpStatusCode.TooManyRequests || (int)status >= 500;

    private static TimeSpan RetryDelay(HttpResponseMessage? response, int attempt)
    {
        var backoff = TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt));
        var requested = response?.Headers.RetryAfter?.Delta;
        if (requested is null) return backoff;

        var cap = TimeSpan.FromSeconds(5);
        return requested.Value > cap ? cap : requested.Value;
    }

    // Query strings carry shopper references (derived from e-mail addresses), so keep them out of logs.
    private static string WithoutQuery(string path) => path.Split('?')[0];
}
