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
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Talks to the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200; // The most Maxio returns per page.
    private const string SiteCacheKey = "maxio-site";
    private static readonly TimeSpan SiteCacheDuration = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioSettings> settings, IMemoryCache cache, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var family = Uri.EscapeDataString(_settings.ProductFamilyHandle ?? "");
        var products = await GetAllPagesAsync<ProductResponse>($"product_families/handle:{family}/products.json", cancellationToken);
        var currency = (await GetSiteAsync(cancellationToken))?.Currency;

        // Products without a handle are left out: it is what identifies a plan when subscribing.
        return products
            .Select(p => p.Product)
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan(p.Id, p.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents, currency,
                p.Interval ?? 1, p.IntervalUnit ?? "month", p.RequireCreditCard ?? false))
            .ToList();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response is null ? null : new BillingCustomer(response.Customer.Id);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var request = new CreateCustomerRequest(new CreateCustomer(subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.Reference));
        var response = await PostAsync<CustomerResponse>("customers.json", request, cancellationToken);
        return new BillingCustomer(response.Customer.Id);
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        // Paging is not documented for this endpoint, but it does apply: without it only 20 are returned.
        var subscriptions = await GetAllPagesAsync<SubscriptionResponse>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return subscriptions.Select(s => ToSubscription(s.Subscription)).ToList();
    }

    public async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<SubscriptionResponse>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response is null ? null : ToSubscription(response.Subscription);
    }

    public async Task<Subscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default)
    {
        // eShopOnWeb takes no card details, so the shopper is invoiced. The default, "automatic", is refused
        // without a card on file. Sites on the older statement-based architecture call the same thing "invoice".
        var site = await GetSiteAsync(cancellationToken);
        var collectionMethod = site?.RelationshipInvoicingEnabled == false ? "invoice" : "remittance";

        var request = new CreateSubscriptionRequest(new CreateSubscription(customerId, planHandle, reference, collectionMethod));
        var response = await PostAsync<SubscriptionResponse>("subscriptions.json", request, cancellationToken);
        return ToSubscription(response.Subscription);
    }

    /// <summary>
    /// Site-wide settings, which hardly ever change. They are not worth failing a request over, hence null on error.
    /// </summary>
    private async Task<MaxioSite?> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SiteCacheKey, out MaxioSite? site))
        {
            return site;
        }

        try
        {
            site = (await GetAsync<SiteResponse>("site.json", cancellationToken))?.Site;
        }
        catch (BillingUnavailableException ex)
        {
            _logger.LogWarning(ex, "Could not read the Maxio site settings");
        }

        if (site is not null)
        {
            _cache.Set(SiteCacheKey, site, SiteCacheDuration);
        }

        return site;
    }

    private static Subscription ToSubscription(MaxioSubscription s) => new(
        s.Id,
        s.Reference,
        s.State,
        s.Product?.Id,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        s.Currency,
        s.Product?.Interval,
        s.Product?.IntervalUnit,
        s.CreatedAt,
        s.CurrentPeriodEndsAt,
        s.NextAssessmentAt,
        s.CancelAtEndOfPeriod ?? false);

    private async Task<List<T>> GetAllPagesAsync<T>(string path, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<T>>($"{path}?page={page}&per_page={PageSize}", cancellationToken);
            if (batch is null)
            {
                _logger.LogError("Maxio has no {Path}; check Maxio:ProductFamilyHandle and the site being used", path);
                throw new BillingUnavailableException(isTransient: false);
            }

            items.AddRange(batch);
            if (batch.Count < PageSize)
            {
                return items;
            }
        }
    }

    /// <returns>The resource, or null when Maxio responds 404.</returns>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(HttpMethod.Post, path, body, cancellationToken);

        if (response.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest or HttpStatusCode.Conflict)
        {
            var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
            _logger.LogWarning("Maxio rejected POST {Path}: {Errors}", path, string.Join(" ", errors));

            // The text is the only thing telling this apart: "Reference: must be unique - that value has been taken."
            var isDuplicate = errors.Any(e => e.StartsWith("Reference", StringComparison.OrdinalIgnoreCase)
                && e.Contains("taken", StringComparison.OrdinalIgnoreCase));
            throw new BillingRejectedException(errors, isDuplicate);
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        // Checked on use rather than at startup so that the rest of the API still runs without billing set up.
        if (_settings.GetValidationError() is { } error)
        {
            _logger.LogError("Maxio billing is not configured: {Error}", error);
            throw new BillingUnavailableException(isTransient: false);
        }

        using var request = new HttpRequestMessage(method, new Uri(_settings.GetBaseAddress(), path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ApiKey}:X")));

        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
        }

        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogError(ex, "No response from Maxio for {Method} {Path}", method, request.RequestUri!.AbsolutePath);
            throw new BillingUnavailableException(isTransient: true, ex);
        }
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var isTransient = (int)response.StatusCode >= 500
            || response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout;

        _logger.LogError("Maxio responded {StatusCode} to {Method} {Path}: {Errors}", (int)response.StatusCode,
            response.RequestMessage?.Method, response.RequestMessage?.RequestUri?.AbsolutePath,
            string.Join(" ", ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken))));

        throw new BillingUnavailableException(isTransient);
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw new JsonException("The response body was null.");
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Unexpected response body from Maxio {Path}", response.RequestMessage?.RequestUri?.AbsolutePath);
            throw new BillingUnavailableException(isTransient: false, ex);
        }
    }

    /// <summary>
    /// Maxio reports errors as a string, a list of strings, or an object of them, under "errors".
    /// </summary>
    private static List<string> ParseErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("errors", out var errors)
                ? Flatten(errors).ToList()
                : new List<string>();
        }
        catch (JsonException)
        {
            return new List<string>();
        }

        static IEnumerable<string> Flatten(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => new[] { element.GetString()! },
            JsonValueKind.Array => element.EnumerateArray().SelectMany(Flatten),
            JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Flatten(p.Value).Select(e => $"{p.Name}: {e}")),
            _ => Enumerable.Empty<string>()
        };
    }
}
