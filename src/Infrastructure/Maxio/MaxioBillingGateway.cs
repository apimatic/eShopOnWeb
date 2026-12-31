using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Talks to Maxio Advanced Billing as described by the OpenAPI specification in maxio-spec/.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200; // the maximum the spec allows
    private const string CurrencyCacheKey = "maxio-site-currency";

    // Plans are billed without a payment method on file, so charges must go onto an invoice: with
    // "automatic" collection Maxio refuses to enroll a customer it cannot charge right away.
    private const string CollectionMethod = "remittance";

    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioSettings> settings, IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _settings = settings;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var productsTask = ListProductsAsync(cancellationToken);
        var currencyTask = GetSiteCurrencyAsync(cancellationToken);
        await Task.WhenAll(productsTask, currencyTask);

        var currency = await currencyTask;
        return (await productsTask)
            // Handles are optional in Maxio, but they are the only stable way to refer to a plan.
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan(
                p.Handle!,
                p.Name ?? p.Handle!,
                p.Description,
                FromCents(p.PriceInCents),
                currency,
                p.Interval ?? 1,
                p.IntervalUnit ?? "month",
                p.RequireCreditCard))
            .ToList();
    }

    public async Task<long?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetOrDefaultAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response?.Customer.Id;
    }

    public async Task<long> CreateCustomerAsync(string reference, Shopper shopper, CancellationToken cancellationToken = default)
    {
        // Maxio insists on a first and last name, neither of which eShopOnWeb collects.
        var request = new CreateCustomerRequest(
            new CreateCustomer(shopper.UserName.Split('@')[0], "Shopper", shopper.Email, reference));

        var response = await PostAsync<CreateCustomerRequest, CustomerResponse>("customers.json", request, cancellationToken);
        return response.Customer.Id;
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<List<SubscriptionResponse>>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return response.Where(r => r.Subscription is not null).Select(r => Map(r.Subscription!)).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetOrDefaultAsync<SubscriptionResponse>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response?.Subscription is null ? null : Map(response.Subscription);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(string reference, long customerId, string planHandle,
        CancellationToken cancellationToken = default)
    {
        var request = new CreateSubscriptionRequest(
            new CreateSubscription(planHandle, customerId, reference, CollectionMethod));

        var response = await PostAsync<CreateSubscriptionRequest, SubscriptionResponse>("subscriptions.json", request, cancellationToken);
        return Map(response.Subscription
            ?? throw new BillingUnavailableException("Maxio's response to creating a subscription did not contain one."));
    }

    private async Task<List<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString(GetSettings().ProductFamilyHandle!);
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var response = await GetAsync<List<ProductResponse>>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", cancellationToken);
            products.AddRange(response.Select(r => r.Product));
            if (response.Count < PageSize)
            {
                return products;
            }
        }
    }

    // Products do not carry their currency; it is a property of the site and practically never changes.
    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CurrencyCacheKey, out string? currency))
        {
            return currency;
        }

        try
        {
            currency = (await GetAsync<SiteResponse>("site.json", cancellationToken)).Site.Currency;
            return _cache.Set(CurrencyCacheKey, currency, TimeSpan.FromHours(1));
        }
        catch (Exception ex) when (ex is BillingUnavailableException or BillingRejectedException)
        {
            // Not worth hiding the plans for.
            _logger.LogWarning(ex, "Could not determine the currency of the Maxio site");
            return null;
        }
    }

    private static CustomerSubscription Map(MaxioSubscription s)
    {
        var state = s.State ?? "unknown";
        var cancelAtEndOfPeriod = s.CancelAtEndOfPeriod ?? false;

        // Maxio keeps reporting an assessment date for subscriptions that will not be billed again.
        var willBeBilled = !CustomerSubscription.IsEndedState(state) && !cancelAtEndOfPeriod;

        return new CustomerSubscription(
            s.Id,
            s.Reference,
            state,
            s.Product?.Handle,
            s.Product?.Name,
            FromCents(s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0),
            s.Currency,
            s.Product?.Interval,
            s.Product?.IntervalUnit,
            willBeBilled ? s.NextAssessmentAt ?? s.CurrentPeriodEndsAt : null,
            s.CurrentPeriodEndsAt,
            cancelAtEndOfPeriod,
            s.CreatedAt);
    }

    private static decimal FromCents(long cents) => cents / 100m;

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        await GetOrDefaultAsync<T>(path, cancellationToken)
        ?? throw new BillingUnavailableException($"Maxio returned 404 for GET {WithoutQuery(path)}.");

    private async Task<T?> GetOrDefaultAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, GetUri(path));
        return await SendAsync<T>(request, path, cancellationToken);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken cancellationToken)
        where TResponse : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, GetUri(path))
        {
            Content = JsonContent.Create(body, options: _json)
        };
        return await SendAsync<TResponse>(request, path, cancellationToken)
            ?? throw new BillingUnavailableException($"Maxio returned 404 for POST {path}.");
    }

    /// <returns>The response body, or null when Maxio answered 404.</returns>
    private async Task<T?> SendAsync<T>(HttpRequestMessage request, string path, CancellationToken cancellationToken) where T : class
    {
        // Basic authentication with the API key as the user name and "x" as the password, per the spec.
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{GetSettings().ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var operation = $"{request.Method} {WithoutQuery(path)}";
        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(_json, cancellationToken)
                    ?? throw new BillingUnavailableException($"Maxio returned an empty response for {operation}.");
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
            _logger.LogWarning("Maxio returned {StatusCode} for {Operation}: {Errors}",
                (int)response.StatusCode, operation, string.Join(" ", errors));

            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                throw new BillingRejectedException(errors);
            }

            throw new BillingUnavailableException($"Maxio returned {(int)response.StatusCode} for {operation}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or IOException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new BillingUnavailableException($"{operation} to Maxio failed: {ex.Message}", ex);
        }
    }

    private MaxioSettings GetSettings()
    {
        try
        {
            return _settings.Value;
        }
        catch (OptionsValidationException ex)
        {
            throw new BillingUnavailableException($"Maxio is not configured: {ex.Message}", ex);
        }
    }

    // Appending keeps any path the base address has, which resolving a relative URI could drop.
    private Uri GetUri(string path) => new($"{GetSettings().GetApiBaseAddress().TrimEnd('/')}/{path}");

    private static string WithoutQuery(string path) => path.Split('?')[0];

    // "errors" is a list of messages, or for some failures an object with messages per field.
    private static IReadOnlyCollection<string> ParseErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errors))
            {
                return GetMessages(errors).ToList();
            }
        }
        catch (JsonException)
        {
            // Not something the spec describes, such as a proxy's HTML page.
        }

        return Array.Empty<string>();
    }

    private static IEnumerable<string> GetMessages(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => new[] { element.GetString()! },
        JsonValueKind.Array => element.EnumerateArray().SelectMany(GetMessages),
        JsonValueKind.Object => element.EnumerateObject().SelectMany(p => GetMessages(p.Value).Select(m => $"{p.Name}: {m}")),
        _ => Enumerable.Empty<string>()
    };
}
