using System;
using System.Collections.Generic;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Talks to the Maxio Advanced Billing (formerly Chargify) REST API.
/// </summary>
public class MaxioBillingGateway : ISubscriptionBillingGateway
{
    private const int MAX_PAGE_SIZE = 200;

    // Invoices the customer instead of charging a stored payment method. Maxio refuses the default, "automatic",
    // when there is a balance to pay at signup and no payment method on file, and this app never collects one.
    private const string PAYMENT_COLLECTION_METHOD = "remittance";

    // Maxio also counts on_hold, paused, suspended and unpaid as "end of life", but those can resume billing.
    // Treating them as ended would let a user be enrolled in the same plan twice.
    private static readonly HashSet<string> _endedStates = new() { "canceled", "expired", "failed_to_create", "trial_ended" };
    private static readonly HashSet<string> _notBillingStates = new() { "on_hold", "paused", "suspended", "unpaid" };

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptionsSnapshot<MaxioOptions> options, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle ?? string.Empty);
        var products = await GetAllPagesAsync<ProductEnvelope>($"product_families/handle:{family}/products.json", cancellationToken);

        return products
            .Select(e => e.Product)
            .OfType<MaxioProduct>()
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle)) // a product without a handle cannot be subscribed to by handle
            .Select(p => new SubscriptionPlan(
                p.Handle!,
                p.Name ?? p.Handle!,
                p.Description,
                FromCents(p.PriceInCents),
                p.Interval ?? 1,
                p.IntervalUnit ?? "month",
                p.RequireCreditCard ?? false))
            .OrderBy(p => p.Price)
            .ToList();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<CustomerEnvelope>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response is null ? null : ToCustomer(response, reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var body = new CreateCustomerEnvelope(new CreateMaxioCustomer(customer.FirstName, customer.LastName, customer.Email, customer.Reference));
        return ToCustomer(await PostAsync<CustomerEnvelope>("customers.json", body, cancellationToken), customer.Reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var subscriptions = await GetAllPagesAsync<SubscriptionEnvelope>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return subscriptions.Select(ToSubscription).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<SubscriptionEnvelope>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response is null ? null : ToSubscription(response);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default)
    {
        var body = new CreateSubscriptionEnvelope(new CreateMaxioSubscription(customerId, planHandle, reference, PAYMENT_COLLECTION_METHOD));
        return ToSubscription(await PostAsync<SubscriptionEnvelope>("subscriptions.json", body, cancellationToken));
    }

    private BillingCustomer ToCustomer(CustomerEnvelope envelope, string reference)
    {
        var customer = envelope.Customer ?? throw Unavailable("the response contained no customer");
        return new BillingCustomer(customer.Id, customer.Reference ?? reference);
    }

    private CustomerSubscription ToSubscription(SubscriptionEnvelope envelope)
    {
        var subscription = envelope.Subscription ?? throw Unavailable("the response contained no subscription");
        var state = subscription.State ?? string.Empty;
        var hasEnded = _endedStates.Contains(state);
        var cancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false;

        // Maxio keeps reporting an assessment date for subscriptions that will not be billed again.
        var willBeBilled = !hasEnded && !cancelAtEndOfPeriod && !_notBillingStates.Contains(state);

        return new CustomerSubscription
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            Price = FromCents(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents),
            Currency = subscription.Currency,
            BillingInterval = subscription.Product?.Interval,
            BillingIntervalUnit = subscription.Product?.IntervalUnit,
            State = state,
            HasEnded = hasEnded,
            CancelAtEndOfPeriod = cancelAtEndOfPeriod,
            NextBillingDate = willBeBilled ? subscription.NextAssessmentAt : null,
            CreatedAt = subscription.CreatedAt
        };
    }

    private static decimal FromCents(long? cents) => (cents ?? 0) / 100m;

    private async Task<List<T>> GetAllPagesAsync<T>(string path, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        List<T> page;
        var pageNumber = 1;
        do
        {
            page = await GetAsync<List<T>>($"{path}?page={pageNumber++}&per_page={MAX_PAGE_SIZE}", cancellationToken)
                ?? throw Unavailable($"{path} does not exist");
            items.AddRange(page);
        } while (page.Count == MAX_PAGE_SIZE);

        return items;
    }

    /// <returns>The deserialized response, or null when Maxio responds with 404 Not Found.</returns>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return await ReadAsync<T>(response, cancellationToken);
    }

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(HttpMethod.Post, path, body, cancellationToken);
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var message = await ReadErrorsAsync(response, cancellationToken);
            _logger.LogWarning("Maxio rejected POST {Path}: {Errors}", path, message);
            throw new BillingRequestRejectedException(message);
        }

        return await ReadAsync<T>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        var configurationErrors = _options.GetErrors();
        if (configurationErrors.Count > 0)
        {
            throw Unavailable(string.Join(" ", configurationErrors));
        }

        using var request = new HttpRequestMessage(method, new Uri(_options.GetBaseAddress(), path));

        // The API key is the user name; the password is ignored.
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: _jsonOptions);
        }

        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            throw Unavailable($"{method} {path} failed", ex);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        var description = $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.AbsolutePath}";
        if (!response.IsSuccessStatusCode)
        {
            throw Unavailable($"{description} returned {(int)response.StatusCode}");
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken)
                ?? throw Unavailable($"{description} returned no content");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException || IsTransportFailure(ex, cancellationToken))
        {
            throw Unavailable($"{description} returned an unreadable response", ex);
        }
    }

    /// <summary>
    /// Maxio reports errors as { "errors": [ "..." ] } for most resources, but as an object keyed by field for some.
    /// </summary>
    private static async Task<string> ReadErrorsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        const string fallback = "The billing system rejected the request.";
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return fallback;
            }

            var messages = errors.ValueKind switch
            {
                JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()),
                JsonValueKind.Object => errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}"),
                _ => new[] { errors.ToString() }
            };
            var message = string.Join(" ", messages);
            return string.IsNullOrWhiteSpace(message) ? fallback : message;
        }
        catch (JsonException)
        {
            return fallback;
        }
    }

    private static bool IsTransportFailure(Exception exception, CancellationToken cancellationToken)
    {
        // ExecutionRejectedException covers the resilience handler's own timeouts and open circuit.
        return exception is HttpRequestException or ExecutionRejectedException or System.IO.IOException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);
    }

    /// <summary>Logs the reason for operators; callers only learn that billing is unavailable.</summary>
    private BillingUnavailableException Unavailable(string reason, Exception? exception = null)
    {
        _logger.LogError(exception, "Maxio billing is unavailable: {Reason}", reason);
        return new BillingUnavailableException("Subscription billing is temporarily unavailable. Please try again later.", exception);
    }
}
