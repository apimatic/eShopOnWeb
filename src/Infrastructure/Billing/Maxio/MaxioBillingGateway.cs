using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio Advanced Billing over its HTTP API.
/// Reads are retried on transient failures. Writes are sent once: the caller settles an unknown outcome
/// by looking the record up by its reference.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    /// <summary>
    /// Plans are sold without collecting a card, so Maxio must invoice instead of charging automatically:
    /// with the site default ("automatic") a paid signup without a payment profile is rejected.
    /// "remittance" is the value for Relationship Invoicing sites.
    /// </summary>
    private const string CollectionMethod = "remittance";

    private const int PageSize = 200;
    private const int ReadAttempts = 3;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient http, IOptions<MaxioSettings> settings, ILogger<MaxioBillingGateway> logger)
    {
        _http = http;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_settings.ProductFamilyHandle!.Trim());
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var envelopes = await GetAsync<List<ProductEnvelope>>(
                    $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", cancellationToken)
                ?? throw new BillingConfigurationException(
                    $"Maxio has no product family with the handle in {MaxioSettings.SectionName}:ProductFamilyHandle.");

            plans.AddRange(envelopes
                .Select(e => e.Product)
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => ToPlan(p!)));

            if (envelopes.Count < PageSize) break;
        }

        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var envelope = await GetAsync<CustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return envelope is null ? null : ToCustomer(envelope);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
        CancellationToken cancellationToken = default)
    {
        var body = new CreateCustomerRequest(
            new CreateCustomer(customer.FirstName, customer.LastName, customer.Email, customer.Reference));

        return ToCustomer(await PostAsync<CustomerEnvelope>("customers.json", body, cancellationToken));
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        var envelopes = await GetAsync<List<SubscriptionEnvelope>>(
                $"customers/{customerId}/subscriptions.json", cancellationToken)
            ?? new List<SubscriptionEnvelope>();

        var family = _settings.ProductFamilyHandle!.Trim();
        return envelopes
            .Select(e => e.Subscription)
            .Where(s => string.Equals(s?.Product?.ProductFamily?.Handle, family, StringComparison.OrdinalIgnoreCase))
            .Select(s => ToSubscription(s!))
            .ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        var envelope = await GetAsync<SubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return envelope?.Subscription is null ? null : ToSubscription(envelope.Subscription);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription,
        CancellationToken cancellationToken = default)
    {
        var body = new CreateSubscriptionRequest(new CreateSubscription(
            subscription.PlanHandle, subscription.CustomerReference, subscription.Reference, CollectionMethod));

        var envelope = await PostAsync<SubscriptionEnvelope>("subscriptions.json", body, cancellationToken);
        return envelope.Subscription is null ? throw UnexpectedResponse() : ToSubscription(envelope.Subscription);
    }

    /// <returns>Null when Maxio answers 404.</returns>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound) return null;

                await EnsureSuccessAsync(response, cancellationToken);
                return await ReadAsync<T>(response, cancellationToken);
            }
            catch (BillingUnavailableException ex) when (attempt < ReadAttempts)
            {
                var delay = ex.RetryAfter ?? TimeSpan.FromMilliseconds(500 * attempt);
                // Waiting longer than this would just hold the shopper's request open.
                if (delay > MaxRetryDelay) throw;
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(HttpMethod.Post, path, body, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();

        using var request = new HttpRequestMessage(method, new Uri(_settings.ResolveBaseAddress(), path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey!.Trim()}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), Json),
                Encoding.UTF8, "application/json");
        }

        // Query strings carry user references (email addresses), so only the path is logged.
        var loggedPath = path.Split('?')[0];
        var timer = Stopwatch.StartNew();
        try
        {
            var response = await _http.SendAsync(request, cancellationToken);
            _logger.LogInformation("Maxio {Method} {Path} returned {StatusCode} in {ElapsedMilliseconds} ms",
                method, loggedPath, (int)response.StatusCode, timer.ElapsedMilliseconds);
            return response;
        }
        catch (Exception ex) when (ex is HttpRequestException
            || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} failed after {ElapsedMilliseconds} ms",
                method, loggedPath, timer.ElapsedMilliseconds);
            throw new BillingUnavailableException("The billing system could not be reached.", ex);
        }
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;

        var status = response.StatusCode;
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new BillingConfigurationException(
                $"Maxio refused the credentials (HTTP {(int)status}). Check {MaxioSettings.SectionName}:ApiKey and the site.");
        }

        if (status == HttpStatusCode.TooManyRequests || (int)status >= 500)
        {
            var retryAfter = response.Headers.RetryAfter?.Delta;
            throw new BillingUnavailableException($"The billing system returned HTTP {(int)status}.",
                retryAfter: retryAfter);
        }

        var errors = ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken), status);
        _logger.LogWarning("Maxio rejected a request with HTTP {StatusCode}: {Errors}",
            (int)status, string.Join("; ", errors));

        // Maxio reports a taken reference only as text: "Reference: must be unique - that value has been taken."
        if (status == HttpStatusCode.UnprocessableEntity && errors.Any(e =>
                e.StartsWith("Reference:", StringComparison.OrdinalIgnoreCase)
                && e.Contains("taken", StringComparison.OrdinalIgnoreCase)))
        {
            throw new DuplicateBillingReferenceException(errors);
        }

        throw new BillingRejectedException(errors);
    }

    /// <summary>Maxio returns "errors" as a list of strings, or for some requests an object.</summary>
    private static IReadOnlyList<string> ReadErrors(string body, HttpStatusCode status)
    {
        var errors = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var element))
            {
                if (element.ValueKind == JsonValueKind.Array)
                {
                    errors.AddRange(element.EnumerateArray().Select(e => e.ToString()));
                }
                else if (element.ValueKind == JsonValueKind.Object)
                {
                    errors.AddRange(element.EnumerateObject().Select(p => $"{p.Name}: {p.Value}"));
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON (for example an HTML error page); fall through to the status code.
        }

        if (errors.Count == 0) errors.Add($"HTTP {(int)status}");
        return errors;
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonSerializer.Deserialize<T>(json, Json) ?? throw UnexpectedResponse();
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException)
        {
            throw UnexpectedResponse(ex);
        }
    }

    private void EnsureConfigured()
    {
        var missing = _settings.MissingKeys();
        if (missing.Count > 0)
        {
            throw new BillingConfigurationException($"Subscription billing is not configured: set {string.Join(", ", missing)}.");
        }
    }

    private static BillingUnavailableException UnexpectedResponse(Exception? inner = null) =>
        new("The billing system returned a response that could not be read.", inner);

    private static BillingCustomer ToCustomer(CustomerEnvelope envelope) =>
        envelope.Customer is { } customer
            ? new BillingCustomer(customer.Id, customer.Reference ?? string.Empty)
            : throw UnexpectedResponse();

    private static SubscriptionPlan ToPlan(Product product) => new(
        product.Handle!,
        product.Name ?? product.Handle!,
        product.Description,
        product.PriceInCents,
        product.Interval,
        product.IntervalUnit ?? string.Empty,
        product.InitialChargeInCents,
        product.TrialInterval,
        product.TrialInterval is null ? null : product.TrialIntervalUnit,
        product.RequireCreditCard);

    private static CustomerSubscription ToSubscription(Subscription subscription) => new(
        subscription.Id,
        subscription.Reference,
        subscription.State ?? string.Empty,
        subscription.Product?.Handle ?? string.Empty,
        subscription.Product?.Name ?? string.Empty,
        subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
        subscription.Currency,
        subscription.Product?.Interval ?? 0,
        subscription.Product?.IntervalUnit ?? string.Empty,
        subscription.NextAssessmentAt,
        subscription.CurrentPeriodEndsAt,
        subscription.CreatedAt,
        subscription.CancelAtEndOfPeriod ?? false,
        subscription.PaymentCollectionMethod);
}
