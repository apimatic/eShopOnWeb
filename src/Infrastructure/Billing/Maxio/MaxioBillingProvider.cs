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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Talks to the Maxio Advanced Billing API.
/// </summary>
public class MaxioBillingProvider : IBillingProvider
{
    private const int PAGE_SIZE = 200; // The maximum Maxio allows.
    private const int MAX_ATTEMPTS = 3;

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingProvider> _logger;
    private MaxioSite? _site;

    public MaxioBillingProvider(HttpClient httpClient, IOptionsSnapshot<MaxioOptions> options, ILogger<MaxioBillingProvider> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<BillingPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var site = await GetSiteAsync(cancellationToken);
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        var products = await GetAllPagesAsync<ProductResponse>($"/product_families/handle:{family}/products.json", cancellationToken);

        return products
            .Select(p => p.Product)
            // Subscribing goes by handle, so a product without one cannot be offered.
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => ToPlan(p, site.Currency))
            .ToList();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string customerReference, CancellationToken cancellationToken = default)
    {
        var response = await FindAsync<CustomerResponse>($"/customers/lookup.json?reference={Uri.EscapeDataString(customerReference)}", cancellationToken);
        return response is null ? null : ToCustomer(response.Customer, customerReference);
    }

    public async Task<BillingCustomer?> TryCreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        // Maxio requires a first and last name, which eShopOnWeb does not ask for.
        var body = new CreateCustomerRequest(new CreateCustomer(
            FirstName: subscriber.Email.Split('@')[0],
            LastName: "(eShopOnWeb)",
            Email: subscriber.Email,
            Reference: subscriber.Reference));

        using var response = await SendAsync(HttpMethod.Post, "/customers.json", body, cancellationToken);
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity
            && await FindCustomerAsync(subscriber.Reference, cancellationToken) is not null)
        {
            return null;
        }

        return ToCustomer((await ReadAsync<CustomerResponse>(response, cancellationToken)).Customer, subscriber.Reference);
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var subscriptions = await GetAllPagesAsync<SubscriptionResponse>($"/customers/{customer.Id}/subscriptions.json", cancellationToken);
        return subscriptions.Select(s => ToSubscription(s.Subscription)).ToList();
    }

    public async Task<BillingSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken = default)
    {
        var response = await FindAsync<SubscriptionResponse>($"/subscriptions/lookup.json?reference={Uri.EscapeDataString(subscriptionReference)}", cancellationToken);
        return response is null ? null : ToSubscription(response.Subscription);
    }

    public async Task<BillingSubscription?> TryCreateSubscriptionAsync(BillingCustomer customer, BillingPlan plan, string subscriptionReference, CancellationToken cancellationToken = default)
    {
        // Without a stored payment method the default "automatic" collection makes signup fail, so the shopper is
        // invoiced instead. The name of that collection method depends on the invoicing architecture of the site.
        var site = await GetSiteAsync(cancellationToken);
        var body = new CreateSubscriptionRequest(new CreateSubscription(
            ProductHandle: plan.Handle,
            CustomerId: customer.Id,
            Reference: subscriptionReference,
            PaymentCollectionMethod: site.RelationshipInvoicingEnabled ? "remittance" : "invoice"));

        using var response = await SendAsync(HttpMethod.Post, "/subscriptions.json", body, cancellationToken);
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity
            && await FindSubscriptionAsync(subscriptionReference, cancellationToken) is not null)
        {
            return null;
        }

        return ToSubscription((await ReadAsync<SubscriptionResponse>(response, cancellationToken)).Subscription);
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_site is null)
        {
            using var response = await SendAsync(HttpMethod.Get, "/site.json", null, cancellationToken);
            _site = (await ReadAsync<SiteResponse>(response, cancellationToken)).Site;
        }
        return _site;
    }

    private async Task<List<T>> GetAllPagesAsync<T>(string path, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        for (var page = 1; ; page++)
        {
            using var response = await SendAsync(HttpMethod.Get, $"{path}?page={page}&per_page={PAGE_SIZE}", null, cancellationToken);
            var batch = await ReadAsync<List<T>>(response, cancellationToken);
            items.AddRange(batch);
            if (batch.Count < PAGE_SIZE)
            {
                return items;
            }
        }
    }

    private async Task<T?> FindAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        return response.StatusCode == HttpStatusCode.NotFound ? null : await ReadAsync<T>(response, cancellationToken);
    }

    /// <summary>
    /// Sends a request, repeating it after transient failures. That is safe for the POSTs too, even if the lost
    /// attempt was processed: both carry a reference that Maxio accepts only once.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        if (_options.GetConfigurationError() is { } error)
        {
            throw new BillingProviderException($"Maxio billing is not configured: {error}", isUnavailable: true);
        }

        for (var attempt = 1; ; attempt++)
        {
            string failure;
            Exception? exception = null;
            try
            {
                using var request = CreateRequest(method, path, body);
                var response = await _httpClient.SendAsync(request, cancellationToken);
                if ((int)response.StatusCode < 500 && response.StatusCode is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests))
                {
                    return response;
                }

                failure = $"status {(int)response.StatusCode}";
                var isThrottled = response.StatusCode == HttpStatusCode.TooManyRequests;
                response.Dispose();
                if (isThrottled)
                {
                    // Maxio asks to pause for minutes in this case, so repeating the request now would only make it worse.
                    throw new BillingProviderException($"Maxio throttled {method} {GetEndpoint(path)}", isUnavailable: true);
                }
            }
            catch (HttpRequestException ex)
            {
                failure = ex.Message;
                exception = ex;
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                failure = "timeout";
                exception = ex;
            }

            if (attempt == MAX_ATTEMPTS)
            {
                throw new BillingProviderException($"Maxio is unavailable: {method} {GetEndpoint(path)} failed with {failure}", isUnavailable: true, exception);
            }

            _logger.LogWarning("Maxio request {Method} {Endpoint} failed with {Failure}; attempt {Attempt} of {MaxAttempts}",
                method, GetEndpoint(path), failure, attempt, MAX_ATTEMPTS);
            await Task.Delay(TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt - 1) + Random.Shared.Next(100)), cancellationToken);
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path, object? body)
    {
        var request = new HttpRequestMessage(method, _options.GetApiBaseAddress() + path);
        // Basic authentication with the API key as user name and a fixed "x" as password.
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: _jsonOptions);
        }
        return request;
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var endpoint = $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.AbsolutePath}";
        if (!response.IsSuccessStatusCode)
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new BillingProviderException(
                $"Maxio rejected {endpoint} with status {(int)response.StatusCode}: {content[..Math.Min(content.Length, 500)]}", isUnavailable: false);
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken)
                ?? throw new JsonException("The response is empty");
        }
        catch (JsonException ex)
        {
            throw new BillingProviderException($"Maxio answered {endpoint} with unexpected content", isUnavailable: false, ex);
        }
    }

    private static string GetEndpoint(string path) => path.Split('?')[0];

    private static BillingCustomer ToCustomer(MaxioCustomer customer, string reference) => new(customer.Id, customer.Reference ?? reference);

    private static BillingPlan ToPlan(MaxioProduct product, string currency)
    {
        var hasTrial = product.TrialInterval > 0;
        return new BillingPlan(
            product.Handle!,
            product.Name ?? product.Handle!,
            product.Description,
            FromCents(product.PriceInCents),
            currency,
            product.Interval ?? 1,
            product.IntervalUnit ?? "month")
        {
            SetupFee = product.InitialChargeInCents > 0 ? FromCents(product.InitialChargeInCents.Value) : null,
            TrialPrice = hasTrial ? FromCents(product.TrialPriceInCents ?? 0) : null,
            TrialInterval = hasTrial ? product.TrialInterval : null,
            TrialIntervalUnit = hasTrial ? product.TrialIntervalUnit : null,
            RequiresPaymentMethod = product.RequireCreditCard == true
        };
    }

    private static BillingSubscription ToSubscription(MaxioSubscription subscription) => new(subscription.Id, subscription.State)
    {
        Reference = subscription.Reference,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        Price = FromCents(subscription.ProductPriceInCents ?? 0),
        Currency = subscription.Currency,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        CreatedAt = subscription.CreatedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CanceledAt = subscription.CanceledAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod == true
    };

    private static decimal FromCents(long cents) => cents / 100m;
}
