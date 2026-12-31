using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> over the Maxio Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;
    private const int MaxReadAttempts = 3;
    private const string DuplicateReferenceError = "Reference: must be unique";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;
    private readonly IOptions<MaxioOptions> _options;
    private readonly MaxioSiteCache _siteCache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient http,
        IOptions<MaxioOptions> options,
        MaxioSiteCache siteCache,
        ILogger<MaxioBillingGateway> logger)
    {
        _http = http;
        _options = options;
        _siteCache = siteCache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var options = GetOptions();
        var site = await GetSiteAsync(cancellationToken);
        var family = Uri.EscapeDataString(options.ProductFamilyHandle!);

        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await GetAsync<List<ProductEnvelope>>(
                    $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}",
                    cancellationToken)
                ?? throw new BillingConfigurationException(
                    $"The product family named by {MaxioOptions.SectionName}:{nameof(MaxioOptions.ProductFamilyHandle)} was not found.");

            // A plan without a handle cannot be subscribed to, since handles are how plans are addressed.
            plans.AddRange(products
                .Select(p => p.Product)
                .Where(p => p is not null && p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
                .Select(p => ToPlan(p!, site)));

            if (products.Count < PageSize)
            {
                return plans;
            }
        }
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference,
        CancellationToken cancellationToken)
    {
        var envelope = await GetAsync<CustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return envelope?.Customer is { } customer ? new BillingCustomer(customer.Id, reference) : null;
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var body = new CreateCustomerBody(
            new CreateCustomer(subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.Reference),
            NewUniquenessToken());

        var envelope = await PostAsync<CustomerEnvelope>("customers.json", body, cancellationToken);
        var customer = envelope.Customer ?? throw Unreadable();

        return new BillingCustomer(customer.Id, subscriber.Reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        var envelopes = await GetAsync<List<SubscriptionEnvelope>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken) ?? throw Unreadable();

        return envelopes
            .Where(e => e.Subscription is not null)
            .Select(e => ToSubscription(e.Subscription!))
            .ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference,
        CancellationToken cancellationToken)
    {
        var envelope = await GetAsync<SubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return envelope?.Subscription is { } subscription ? ToSubscription(subscription) : null;
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string reference, CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);

        // No card is captured, so automatic collection would be refused. Bill by invoice instead; the
        // name of that collection method depends on the site's invoicing architecture.
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";

        var body = new CreateSubscriptionBody(
            new CreateSubscription(planHandle, customerId, reference, collectionMethod),
            NewUniquenessToken());

        var envelope = await PostAsync<SubscriptionEnvelope>("subscriptions.json", body, cancellationToken);

        return ToSubscription(envelope.Subscription ?? throw Unreadable());
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var baseAddress = GetOptions().GetBaseAddress();
        if (_siteCache.Get(baseAddress) is { } cached)
        {
            return cached;
        }

        var envelope = await GetAsync<SiteEnvelope>("site.json", cancellationToken);
        var site = envelope?.Site
            ?? throw new BillingConfigurationException("The billing site could not be read. Check the Maxio settings.");

        _siteCache.Set(baseAddress, site);
        return site;
    }

    private MaxioOptions GetOptions()
    {
        var options = _options.Value;
        var missing = options.GetMissingSettings();
        if (missing.Count > 0)
        {
            throw new BillingConfigurationException($"Missing configuration: {string.Join(", ", missing)}.");
        }
        return options;
    }

    /// <summary>
    /// Reads are safe to repeat, so brief outages are retried. Returns null on 404.
    /// </summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }
                return await ReadAsync<T>(response, cancellationToken);
            }
            // Rate limiting carries RetryAfter and asks for minutes, not an immediate retry.
            catch (BillingUnavailableException ex) when (ex.RetryAfter is null && attempt < MaxReadAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken);
            }
        }
    }

    /// <summary>
    /// Writes are sent exactly once. After an ambiguous failure the caller looks the record up.
    /// </summary>
    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(HttpMethod.Post, path, body, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken)
    {
        var options = GetOptions();

        using var request = new HttpRequestMessage(method, new Uri(options.GetBaseAddress(), path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), Json),
                Encoding.UTF8, "application/json");
        }

        try
        {
            return await _http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} failed to connect.", method, PathOnly(path));
            throw new BillingUnavailableException("The billing system could not be reached.", innerException: ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} {Path} timed out.", method, PathOnly(path));
            throw new BillingUnavailableException("The billing system did not respond in time.", innerException: ex);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            try
            {
                return JsonSerializer.Deserialize<T>(content, Json) ?? throw Unreadable();
            }
            catch (JsonException ex)
            {
                throw new BillingUnavailableException("The billing system sent an unreadable response.",
                    innerException: ex);
            }
        }

        var status = (int)response.StatusCode;
        var errors = ReadErrors(content);
        _logger.LogWarning("Maxio returned {StatusCode} for {Method} {Path}: {Errors}", status,
            response.RequestMessage?.Method, response.RequestMessage?.RequestUri?.AbsolutePath,
            string.Join("; ", errors));

        if (status is 401 or 403)
        {
            throw new BillingConfigurationException("The billing system rejected the configured credentials.");
        }

        if (status == 429)
        {
            var retryAfter = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1);
            throw new BillingUnavailableException("The billing system is limiting requests.", retryAfter);
        }

        // 409 means an earlier copy of this request was received, with an outcome we don't know.
        if (status is 408 or 409 || status >= 500)
        {
            throw new BillingUnavailableException($"The billing system returned an error ({status}).");
        }

        var message = errors.Count > 0
            ? string.Join("; ", errors)
            : $"The billing system refused the request ({status}).";

        throw new BillingRejectedException(message,
            errors.Any(e => e.StartsWith(DuplicateReferenceError, StringComparison.OrdinalIgnoreCase)));
    }

    // Errors arrive either as an array of strings or as an object keyed by field.
    private static IReadOnlyList<string> ReadErrors(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("errors", out var errors))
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

    private static SubscriptionPlan ToPlan(MaxioProduct product, MaxioSite site) => new()
    {
        Handle = product.Handle!,
        Name = product.Name ?? product.Handle!,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Currency = site.Currency ?? throw Unreadable(),
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit ?? throw Unreadable(),
        RequiresPaymentMethod = product.RequireCreditCard,
        SetupFeeInCents = product.InitialChargeInCents,
        TrialPriceInCents = product.TrialPriceInCents,
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit
    };

    private static CustomerSubscription ToSubscription(MaxioSubscription subscription)
    {
        var state = subscription.State ?? throw Unreadable();

        return new CustomerSubscription
        {
            Id = subscription.Id,
            CustomerId = subscription.Customer?.Id ?? throw Unreadable(),
            State = state,
            Reference = subscription.Reference,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            PriceInCents = subscription.ProductPriceInCents,
            Currency = subscription.Currency ?? throw Unreadable(),
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            // Maxio keeps the old date on ended subscriptions, but nothing further will be billed.
            NextBillingAt = CustomerSubscription.IsEndedState(state)
                ? null
                : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false
        };
    }

    private static string NewUniquenessToken() => Guid.NewGuid().ToString();

    // Query strings carry customer references, which are email addresses: keep them out of logs.
    private static string PathOnly(string path) => path.Split('?')[0];

    private static BillingUnavailableException Unreadable() =>
        new("The billing system sent an incomplete response.");
}
