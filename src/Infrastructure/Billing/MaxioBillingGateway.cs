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
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Maxio Advanced Billing client, written against the OpenAPI specification in maxio-spec/.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int MaxPageSize = 200;
    private static readonly TimeSpan _siteCacheDuration = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    // States the spec classes as "End of Life", except on_hold and suspended, which can resume.
    private static readonly HashSet<string> _endedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioSettings> settings, IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync()
    {
        var familyHandle = Uri.EscapeDataString(_settings.ProductFamilyHandle ?? string.Empty);
        var products = new List<MaxioProduct>();

        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<ProductResponse>>(
                $"product_families/handle:{familyHandle}/products.json?page={page}&per_page={MaxPageSize}");
            if (batch is null)
            {
                _logger.LogError("Maxio product family '{ProductFamilyHandle}' does not exist. Check Maxio:ProductFamilyHandle.",
                    _settings.ProductFamilyHandle);
                throw new BillingUnavailableException();
            }

            products.AddRange(batch.Select(item => item.Product).OfType<MaxioProduct>());
            if (batch.Count < MaxPageSize)
            {
                break;
            }
        }

        var currency = (await GetSiteAsync())?.Currency;

        // A product without a handle has no stable identifier to subscribe by, so it is not offered.
        return products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrEmpty(product.Handle))
            .Select(product => ToPlan(product, currency))
            .ToList();
    }

    public async Task<long?> FindCustomerIdAsync(string reference)
    {
        var response = await GetAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}");
        return response?.Customer?.Id;
    }

    public async Task<long> CreateCustomerAsync(string reference, string email)
    {
        // Maxio requires a name, but eShopOnWeb accounts only have an email address.
        var firstName = email.Split('@')[0];
        var request = new CreateCustomerRequest(new CreateCustomer(firstName, "Customer", email, reference));

        var response = await PostAsync<CreateCustomerRequest, CustomerResponse>("customers.json", request);
        var customer = response.Customer ?? throw MissingContent(nameof(response.Customer));

        _logger.LogInformation("Created Maxio customer {CustomerId} ({Reference})", customer.Id, reference);
        return customer.Id;
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(long customerId)
    {
        var response = await GetAsync<List<SubscriptionResponse>>($"customers/{customerId}/subscriptions.json");
        return response?.Select(item => item.Subscription).OfType<MaxioSubscription>().Select(ToSubscription).ToList()
            ?? new List<Subscription>();
    }

    public async Task<Subscription?> FindSubscriptionAsync(string reference)
    {
        var response = await GetAsync<SubscriptionResponse>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}");
        return response?.Subscription is { } subscription ? ToSubscription(subscription) : null;
    }

    public async Task<Subscription> CreateSubscriptionAsync(string reference, long customerId, SubscriptionPlan plan)
    {
        var request = new CreateSubscriptionRequest(new CreateSubscription(plan.Handle, customerId, reference,
            await GetCollectionMethodAsync(plan)));

        var response = await PostAsync<CreateSubscriptionRequest, SubscriptionResponse>("subscriptions.json", request);
        var subscription = response.Subscription ?? throw MissingContent(nameof(response.Subscription));

        _logger.LogInformation("Created Maxio subscription {SubscriptionId} ({Reference}) to plan {PlanHandle} for customer {CustomerId}",
            subscription.Id, reference, plan.Handle, customerId);
        return ToSubscription(subscription);
    }

    // No card is captured here, and Maxio refuses to collect a balance automatically without one. Plans that
    // do not need a payment method are therefore invoiced; the name of that method depends on the site's
    // invoicing architecture. Other plans keep the site default, which lets Maxio enforce its requirement.
    private async Task<string?> GetCollectionMethodAsync(SubscriptionPlan plan)
    {
        if (plan.RequiresPaymentMethod)
        {
            return null;
        }

        var site = await GetSiteAsync();
        return site?.RelationshipInvoicingEnabled == false ? "invoice" : "remittance";
    }

    /// <summary>Reads site-wide settings. They only refine requests, so failing to read them is not fatal.</summary>
    private async Task<MaxioSite?> GetSiteAsync()
    {
        var cacheKey = $"maxio-site:{_settings.GetBaseAddress()}";
        if (_cache.TryGetValue(cacheKey, out MaxioSite? site))
        {
            return site;
        }

        try
        {
            site = (await GetAsync<SiteResponse>("site.json"))?.Site;
        }
        catch (Exception ex) when (ex is BillingUnavailableException or BillingRejectedException)
        {
            _logger.LogWarning(ex, "Could not read the Maxio site; continuing without its currency and invoicing settings");
        }

        return site is null ? null : _cache.Set(cacheKey, site, _siteCacheDuration);
    }

    private static SubscriptionPlan ToPlan(MaxioProduct product, string? currency) => new()
    {
        Handle = product.Handle!,
        Name = product.Name ?? product.Handle!,
        Description = product.Description,
        Price = ToAmount(product.PriceInCents),
        Currency = currency,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        SetupFee = ToAmount(product.InitialChargeInCents),
        TrialPrice = ToAmount(product.TrialPriceInCents),
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit,
        RequiresPaymentMethod = product.RequireCreditCard
    };

    private static Subscription ToSubscription(MaxioSubscription subscription)
    {
        var state = subscription.State ?? "unknown";
        var hasEnded = _endedStates.Contains(state);

        return new Subscription
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            State = state,
            HasEnded = hasEnded,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            Price = ToAmount(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            // Maxio keeps reporting an assessment date after a subscription has ended.
            NextBillingDate = hasEnded ? null : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false,
            CreatedAt = subscription.CreatedAt
        };
    }

    private static decimal ToAmount(long cents) => cents / 100m;

    private static decimal? ToAmount(long? cents) => cents / 100m;

    /// <summary>Returns null when the resource does not exist.</summary>
    private async Task<T?> GetAsync<T>(string path) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUri(path));
        using var response = await SendAsync(request);

        return response.StatusCode == HttpStatusCode.NotFound ? null : await ReadAsync<T>(response);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body) where TResponse : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUri(path))
        {
            Content = JsonContent.Create(body, options: _jsonOptions)
        };
        using var response = await SendAsync(request);

        return await ReadAsync<TResponse>(response);
    }

    private Uri BuildUri(string path)
    {
        if (_settings.FindProblem() is { } problem)
        {
            _logger.LogError("Maxio billing is not configured: {Problem}", problem);
            throw new BillingUnavailableException();
        }

        return new Uri($"{_settings.GetBaseAddress()}/{path}");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
    {
        // The spec's BasicAuth scheme: the API key is the user name and the password is "x".
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            return await _httpClient.SendAsync(request);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ExecutionRejectedException)
        {
            _logger.LogError(ex, "Maxio request {Method} {Path} failed", request.Method, request.RequestUri!.AbsolutePath);
            throw new BillingUnavailableException(ex);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response) where T : class
    {
        var request = response.RequestMessage!;
        try
        {
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(_jsonOptions) ?? throw new JsonException("The response body is null.");
            }

            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var errors = ReadErrors(await response.Content.ReadAsStringAsync());
                _logger.LogWarning("Maxio rejected {Method} {Path}: {Errors}", request.Method,
                    request.RequestUri!.AbsolutePath, string.Join(" ", errors));
                throw new BillingRejectedException(errors);
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or HttpRequestException)
        {
            _logger.LogError(ex, "Maxio returned an unreadable {StatusCode} response to {Method} {Path}",
                (int)response.StatusCode, request.Method, request.RequestUri!.AbsolutePath);
            throw new BillingUnavailableException(ex);
        }

        _logger.LogError("Maxio returned {StatusCode} to {Method} {Path}{Hint}", (int)response.StatusCode, request.Method,
            request.RequestUri!.AbsolutePath,
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? ". Check Maxio:ApiKey." : "");
        throw new BillingUnavailableException();
    }

    // The spec allows "errors" to be a list of messages or an object of messages keyed by field.
    private static IReadOnlyList<string> ReadErrors(string body)
    {
        using var document = JsonDocument.Parse(body);
        var messages = new List<string>();

        if (document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("errors", out var errors))
        {
            if (errors.ValueKind == JsonValueKind.Array)
            {
                messages.AddRange(errors.EnumerateArray().Select(error => error.ToString()));
            }
            else if (errors.ValueKind == JsonValueKind.Object)
            {
                messages.AddRange(errors.EnumerateObject().Select(error => $"{error.Name}: {error.Value}"));
            }
        }

        return messages.Count > 0 ? messages : new[] { "The billing system rejected the request." };
    }

    private BillingUnavailableException MissingContent(string name)
    {
        _logger.LogError("Maxio reported success, but its response has no {Name}", name);
        return new BillingUnavailableException();
    }
}
