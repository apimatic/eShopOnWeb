using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> backed by the Maxio Advanced Billing HTTP API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PAGE_SIZE = 200; // the API maximum
    private const int MAX_READ_ATTEMPTS = 3;

    // Plans are subscribed without capturing a card, so Maxio must invoice rather than charge.
    // "remittance" is the invoice collection method on Relationship Invoicing sites.
    private const string COLLECTION_METHOD = "remittance";

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioSettings> settings, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_settings.ProductFamilyHandle!);

        var products = await ListAsync<MaxioProductEnvelope>(
            $"product_families/handle:{family}/products.json",
            "The configured product family does not exist in the billing system.",
            cancellationToken);

        return products
            .Select(envelope => envelope.Product)
            .Where(product => product is { Handle.Length: > 0, ArchivedAt: null })
            .Select(product => new SubscriptionPlan(
                product!.Handle!,
                product.Name ?? product.Handle!,
                product.Description,
                product.PriceInCents,
                product.Interval,
                product.IntervalUnit ?? "month",
                product.RequireCreditCard ?? false))
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Handle, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default)
    {
        var envelope = await GetAsync<MaxioCustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return envelope is null ? null : Require(envelope.Customer).Id;
    }

    public async Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateCustomerRequest(new MaxioNewCustomer(
            subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.Reference));

        var envelope = await PostAsync<MaxioCustomerEnvelope>("customers.json", request, cancellationToken);
        var customerId = Require(envelope.Customer).Id;

        _logger.LogInformation("Created Maxio customer {CustomerId}", customerId);
        return customerId;
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var subscriptions = await ListAsync<MaxioSubscriptionEnvelope>(
            $"customers/{customerId}/subscriptions.json",
            "The billing customer no longer exists.",
            cancellationToken);

        return subscriptions.Select(envelope => Map(Require(envelope.Subscription))).ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateSubscriptionRequest(new MaxioNewSubscription(
            planHandle, customerId, COLLECTION_METHOD, reference));

        var envelope = await PostAsync<MaxioSubscriptionEnvelope>("subscriptions.json", request, cancellationToken);
        var subscription = Map(Require(envelope.Subscription));

        _logger.LogInformation("Created Maxio subscription {SubscriptionId} to {PlanHandle} for customer {CustomerId}",
            subscription.Id, planHandle, customerId);
        return subscription;
    }

    private static CustomerSubscription Map(MaxioSubscription subscription) => new(
        subscription.Id,
        subscription.Reference,
        subscription.State ?? "unknown",
        subscription.Product?.Handle ?? string.Empty,
        subscription.Product?.Name ?? string.Empty,
        subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
        subscription.Currency,
        subscription.Product?.Interval ?? 0,
        subscription.Product?.IntervalUnit ?? string.Empty,
        subscription.NextAssessmentAt,
        subscription.CurrentPeriodEndsAt,
        subscription.CancelAtEndOfPeriod ?? false,
        subscription.PaymentCollectionMethod,
        subscription.BalanceInCents ?? 0,
        subscription.CreatedAt);

    private async Task<List<T>> ListAsync<T>(string path, string notFoundMessage, CancellationToken cancellationToken)
    {
        var results = new List<T>();
        for (var page = 1; ; page++)
        {
            var items = await GetAsync<List<T>>($"{path}?page={page}&per_page={PAGE_SIZE}", cancellationToken)
                ?? throw new BillingException(BillingError.Misconfigured, notFoundMessage);

            results.AddRange(items);
            if (items.Count < PAGE_SIZE)
            {
                return results;
            }
        }
    }

    /// <summary>Reads a resource, retrying transient failures. Returns null when it does not exist.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SendAsync<T>(HttpMethod.Get, path, body: null, cancellationToken);
            }
            catch (BillingException ex) when (ex.Error == BillingError.Unavailable && attempt < MAX_READ_ATTEMPTS)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt * attempt), cancellationToken);
            }
        }
    }

    /// <summary>Writes are sent once: repeating one whose outcome is unknown could duplicate it.</summary>
    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class
        => await SendAsync<T>(HttpMethod.Post, path, body, cancellationToken)
            ?? throw new BillingException(BillingError.Misconfigured, "The billing system endpoint was not found.");

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken) where T : class
    {
        EnsureConfigured();

        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: _jsonOptions);
        }

        // Query strings carry user identifiers, so only the path is logged.
        var loggedPath = path.Split('?')[0];
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            _logger.LogInformation("Maxio {Method} {Path} returned {StatusCode} in {Elapsed} ms",
                method, loggedPath, (int)response.StatusCode, stopwatch.ElapsedMilliseconds);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken)
                    ?? throw new JsonException("The response body was empty.");
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            throw await ToExceptionAsync(response, method, loggedPath, cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw Unavailable(ex, method, loggedPath, stopwatch.Elapsed);
        }
        catch (HttpRequestException ex)
        {
            throw Unavailable(ex, method, loggedPath, stopwatch.Elapsed);
        }
        catch (JsonException ex)
        {
            throw Unavailable(ex, method, loggedPath, stopwatch.Elapsed);
        }
    }

    private async Task<BillingException> ToExceptionAsync(HttpResponseMessage response, HttpMethod method, string path, CancellationToken cancellationToken)
    {
        var status = response.StatusCode;
        var errors = await ReadErrorsAsync(response, cancellationToken);
        _logger.LogWarning("Maxio {Method} {Path} failed with {StatusCode}: {Errors}", method, path, (int)status, errors);

        return status switch
        {
            HttpStatusCode.UnprocessableEntity => new BillingException(BillingError.Rejected,
                errors.Length > 0 ? errors : "The billing system rejected the request."),
            HttpStatusCode.Conflict => new BillingException(BillingError.Conflict,
                "This request is already being processed."),
            HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError =>
                new BillingException(BillingError.Unavailable, "The billing system is temporarily unavailable. Please try again."),
            _ => new BillingException(BillingError.Misconfigured, "Billing is unavailable due to a configuration problem.")
        };
    }

    private BillingException Unavailable(Exception exception, HttpMethod method, string path, TimeSpan elapsed)
    {
        _logger.LogWarning(exception, "Maxio {Method} {Path} did not return a usable response after {Elapsed} ms",
            method, path, (long)elapsed.TotalMilliseconds);
        return new BillingException(BillingError.Unavailable,
            "The billing system is temporarily unavailable. Please try again.", exception);
    }

    /// <summary>Flattens the error body, which may be a list, a map or a single string.</summary>
    private static async Task<string> ReadErrorsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(content);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("errors", out var errors)
                ? string.Join(" ", Strings(errors))
                : string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }

        static IEnumerable<string> Strings(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => new[] { element.GetString()! },
            JsonValueKind.Array => element.EnumerateArray().SelectMany(Strings),
            JsonValueKind.Object => element.EnumerateObject().SelectMany(property => Strings(property.Value)),
            _ => Enumerable.Empty<string>()
        };
    }

    private static T Require<T>(T? value) where T : class
        => value ?? throw new BillingException(BillingError.Unavailable, "The billing system returned an unexpected response.");

    private void EnsureConfigured()
    {
        var missing = _settings.GetMissingKeys();
        if (missing.Count > 0)
        {
            _logger.LogError("Maxio billing is not configured. Missing: {MissingKeys}", string.Join(", ", missing));
            throw new BillingException(BillingError.NotConfigured, "Subscription billing is not configured.");
        }
    }
}
