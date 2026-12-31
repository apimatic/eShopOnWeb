using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Talks to the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    // The largest page the product listing returns.
    private const int ProductsPageSize = 200;

    // Maxio's default page size, which the listing of a customer's subscriptions uses.
    private const int SubscriptionsPageSize = 20;

    // Invoice the shopper rather than charge a card. We do not collect cards, and Maxio refuses to start an
    // "automatic" subscription that has something to charge but no payment method on file.
    private const string PaymentCollectionMethod = "remittance";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        var products = await ReadPagesAsync<MaxioProductEnvelope, string>(
            page => $"product_families/handle:{family}/products.json?page={page}&per_page={ProductsPageSize}",
            ProductsPageSize,
            envelope => envelope.Product?.Handle,
            cancellationToken);

        var currency = await TryGetSiteCurrencyAsync(cancellationToken);

        return products
            .Select(envelope => envelope.Product!)
            .Where(product => product.ArchivedAt is null)
            .Select(product => new SubscriptionPlan
            {
                Handle = product.Handle!,
                Name = product.Name ?? product.Handle!,
                Description = product.Description,
                Price = FromCents(product.PriceInCents) ?? 0m,
                Currency = currency,
                Interval = product.Interval ?? 1,
                IntervalUnit = product.IntervalUnit,
                SetupFee = FromCents(product.InitialChargeInCents),
                TrialInterval = product.TrialInterval,
                TrialIntervalUnit = product.TrialInterval is null ? null : product.TrialIntervalUnit,
                RequiresPaymentMethod = product.RequireCreditCard ?? false
            })
            .OrderBy(plan => plan.Price)
            .ThenBy(plan => plan.Handle, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<long?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var envelope = await GetOrDefaultAsync<MaxioCustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return envelope is null ? null : Required(envelope.Customer).Id;
    }

    public async Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        // Maxio insists on a first and last name, but eShopOnWeb accounts do not have either.
        var request = new MaxioCreateCustomerRequest(new MaxioCreateCustomer(
            FirstName: subscriber.UserName.Split('@')[0] is { Length: > 0 } name ? name : subscriber.UserName,
            LastName: "(eShopOnWeb)",
            Email: subscriber.Email,
            Reference: subscriber.BillingReference));

        var envelope = await PostAsync<MaxioCreateCustomerRequest, MaxioCustomerEnvelope>("customers.json", request, cancellationToken);
        return Required(envelope.Customer).Id;
    }

    public async Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var subscriptions = await ReadPagesAsync<MaxioSubscriptionEnvelope, long?>(
            page => $"customers/{customerId}/subscriptions.json?page={page}",
            SubscriptionsPageSize,
            envelope => envelope.Subscription?.Id,
            cancellationToken);

        return subscriptions.Select(envelope => ToPlanSubscription(envelope.Subscription!)).ToList();
    }

    public async Task<PlanSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var envelope = await GetOrDefaultAsync<MaxioSubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return envelope is null ? null : ToPlanSubscription(Required(envelope.Subscription));
    }

    public async Task<PlanSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateSubscriptionRequest(
            new MaxioCreateSubscription(customerId, planHandle, reference, PaymentCollectionMethod));

        var envelope = await PostAsync<MaxioCreateSubscriptionRequest, MaxioSubscriptionEnvelope>("subscriptions.json", request, cancellationToken);
        return ToPlanSubscription(Required(envelope.Subscription));
    }

    /// <summary>
    /// Products carry no currency of their own; it is a setting of the site. The price list is still useful
    /// without it, so failing to read it is not fatal.
    /// </summary>
    private async Task<string?> TryGetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        try
        {
            var envelope = await GetOrDefaultAsync<MaxioSiteEnvelope>("site.json", cancellationToken);
            return envelope?.Site?.Currency;
        }
        catch (Exception ex) when (ex is BillingUnavailableException or BillingRejectedException)
        {
            _logger.LogWarning("Could not read the currency of the Maxio site; listing plans without it.");
            return null;
        }
    }

    /// <summary>
    /// Reads pages until one is not full. Stops as well when a page has nothing new, so that a server that ignores
    /// the page parameter cannot keep us here. Items without a key are skipped.
    /// </summary>
    private async Task<IReadOnlyList<TItem>> ReadPagesAsync<TItem, TKey>(
        Func<int, string> getPath, int pageSize, Func<TItem, TKey?> getKey, CancellationToken cancellationToken)
    {
        var items = new List<TItem>();
        var seen = new HashSet<TKey>();

        for (var page = 1; ; page++)
        {
            var batch = await GetOrDefaultAsync<List<TItem>>(getPath(page), cancellationToken)
                ?? throw new BillingUnavailableException("The billing system does not know the requested resource.");

            var fresh = batch.Where(item => getKey(item) is { } key && seen.Add(key)).ToList();
            items.AddRange(fresh);

            if (batch.Count < pageSize || fresh.Count == 0)
            {
                return items;
            }
        }
    }

    /// <returns>Null if the resource does not exist.</returns>
    private Task<T?> GetOrDefaultAsync<T>(string path, CancellationToken cancellationToken) where T : class
        => SendAsync<T>(new HttpRequestMessage(HttpMethod.Get, path), cancellationToken);

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken cancellationToken) where TResponse : class
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, options: JsonOptions) };
        return Required(await SendAsync<TResponse>(request, cancellationToken));
    }

    private async Task<T?> SendAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken) where T : class
    {
        // For logging: leaves out the query string, which identifies shoppers.
        var operation = $"{request.Method} {request.RequestUri!.OriginalString.Split('?')[0]}";

        try
        {
            using (request)
            using (var response = await _httpClient.SendAsync(request, cancellationToken))
            {
                if (response.IsSuccessStatusCode)
                {
                    return Required(await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken));
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    _logger.LogDebug("Maxio {Operation} found nothing.", operation);
                    return null;
                }

                if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    var errors = ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken));
                    _logger.LogWarning("Maxio refused {Operation}: {Errors}", operation, errors);
                    throw new BillingRejectedException(errors);
                }

                _logger.LogError("Maxio {Operation} failed with status {StatusCode}.", operation, (int)response.StatusCode);
                throw new BillingUnavailableException($"The billing system answered with status {(int)response.StatusCode}.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or NotSupportedException)
        {
            _logger.LogError(ex, "Maxio {Operation} failed.", operation);
            throw new BillingUnavailableException("The billing system could not be reached or gave an unreadable answer.", ex);
        }
    }

    /// <summary>
    /// Maxio reports errors as <c>{"errors":["..."]}</c> or, for some resources, <c>{"errors":{"field":"..."}}</c>.
    /// </summary>
    private static string ReadErrors(string body)
    {
        const string unknown = "The billing system refused the request.";
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return unknown;
            }

            var messages = Flatten(errors).Where(message => !string.IsNullOrWhiteSpace(message)).ToList();
            return messages.Count == 0 ? unknown : string.Join(" ", messages);
        }
        catch (JsonException)
        {
            return unknown;
        }

        static IEnumerable<string?> Flatten(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => new[] { element.GetString() },
            JsonValueKind.Array => element.EnumerateArray().SelectMany(Flatten),
            JsonValueKind.Object => element.EnumerateObject().SelectMany(property => Flatten(property.Value)),
            _ => Enumerable.Empty<string?>()
        };
    }

    private static T Required<T>(T? value) where T : class
        => value ?? throw new BillingUnavailableException("The billing system gave an incomplete answer.");

    private static PlanSubscription ToPlanSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        // What this subscriber pays, which can differ from what the plan costs today.
        Price = FromCents(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents),
        Currency = subscription.Currency,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        State = Required(subscription.State),
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt?.ToUniversalTime(),
        NextAssessmentAt = subscription.NextAssessmentAt?.ToUniversalTime()
    };

    private static decimal? FromCents(long? cents) => cents / 100m;
}
