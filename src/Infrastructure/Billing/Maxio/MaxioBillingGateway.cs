using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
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
/// <see cref="ISubscriptionBillingGateway"/> backed by the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : ISubscriptionBillingGateway
{
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _client;
    private readonly MaxioOptions _options;
    private readonly MaxioSiteCache _siteCache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient client,
        IOptions<MaxioOptions> options,
        MaxioSiteCache siteCache,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _options = options.Value;
        _siteCache = siteCache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var site = await GetSiteAsync(cancellationToken);
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);

        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await GetOptionalAsync<List<ProductEnvelope>>(
                    $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", cancellationToken)
                ?? throw new BillingUnavailableException(BillingFailure.Configuration,
                    "The configured product family does not exist in the billing system.");

            products.AddRange(batch.Select(e => e.Product).OfType<MaxioProduct>());
            if (batch.Count < PageSize) break;
        }

        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => ToPlan(p, site))
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscriptionPlan?> FindPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var envelope = await GetOptionalAsync<ProductEnvelope>(
            $"products/handle/{Uri.EscapeDataString(planHandle)}.json", cancellationToken);
        var product = envelope?.Product;

        // Only plans of the configured catalog are offered, even though the handle lookup is site wide.
        if (product is null
            || product.ArchivedAt is not null
            || string.IsNullOrEmpty(product.Handle)
            || !string.Equals(product.ProductFamily?.Handle, _options.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return ToPlan(product, await GetSiteAsync(cancellationToken));
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var envelope = await GetOptionalAsync<CustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return envelope?.Customer is { } customer ? new BillingCustomer(customer.Id, reference) : null;
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var body = new CreateCustomerBody(
            new NewCustomer(subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.Reference),
            NewUniquenessToken());

        var envelope = await PostAsync<CustomerEnvelope>("customers.json", body, cancellationToken);
        var customer = envelope.Customer ?? throw Unreadable();

        _logger.LogInformation("Created Maxio customer {CustomerId}.", customer.Id);
        return new BillingCustomer(customer.Id, subscriber.Reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var envelopes = await GetOptionalAsync<List<SubscriptionEnvelope>>(
                $"customers/{customerId}/subscriptions.json", cancellationToken)
            ?? throw new BillingUnavailableException(BillingFailure.Upstream,
                "The billing customer could not be read.");

        return envelopes.Select(e => e.Subscription).OfType<MaxioSubscription>().Select(ToSubscription).ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId,
        string planHandle,
        string subscriptionReference,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var site = await GetSiteAsync(cancellationToken);

        // No payment method is captured here, so the customer is billed by invoice. With "automatic"
        // collection Maxio refuses the signup because there is nothing to charge. Sites on the legacy
        // Statements architecture call invoice billing "invoice" rather than "remittance".
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        var body = new CreateSubscriptionBody(
            new NewSubscription(customerId, planHandle, subscriptionReference, collectionMethod),
            NewUniquenessToken());

        var envelope = await PostAsync<SubscriptionEnvelope>("subscriptions.json", body, cancellationToken);
        return ToSubscription(envelope.Subscription ?? throw Unreadable());
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_siteCache.Get() is { } cached) return cached;

        var envelope = await GetOptionalAsync<SiteEnvelope>("site.json", cancellationToken);
        var site = envelope?.Site ?? throw Unreadable();
        _siteCache.Set(site);
        return site;
    }

    private static SubscriptionPlan ToPlan(MaxioProduct product, MaxioSite site) => new(
        product.Handle!,
        product.Name ?? product.Handle!,
        string.IsNullOrWhiteSpace(product.Description) ? null : product.Description,
        product.PriceInCents,
        site.Currency ?? string.Empty,
        product.Interval,
        product.IntervalUnit ?? string.Empty,
        product.RequireCreditCard);

    private static CustomerSubscription ToSubscription(MaxioSubscription subscription) => new(
        subscription.Id,
        subscription.State ?? "unknown",
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents,
        subscription.Currency ?? string.Empty,
        subscription.Product?.Interval ?? 0,
        subscription.Product?.IntervalUnit,
        subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        subscription.CurrentPeriodEndsAt,
        subscription.CreatedAt,
        subscription.CancelAtEndOfPeriod ?? false,
        subscription.Reference);

    private void EnsureConfigured()
    {
        var errors = _options.GetConfigurationErrors();
        if (errors.Count == 0) return;

        _logger.LogError("Maxio billing is not configured: {Errors}", string.Join("; ", errors));
        throw new BillingUnavailableException(BillingFailure.Configuration, "Subscription billing is not configured.");
    }

    /// <returns>The response body, or null for 404 Not Found.</returns>
    private Task<T?> GetOptionalAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        SendAsync<T>(HttpMethod.Get, path, body: null, cancellationToken);

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class =>
        await SendAsync<T>(HttpMethod.Post, path, body, cancellationToken)
        ?? throw new BillingUnavailableException(BillingFailure.Upstream, "The billing system could not be reached.");

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken) where T : class
    {
        // The query string is left out of logs: it can contain the customer's email address.
        var logPath = path.Split('?')[0];
        var timer = Stopwatch.StartNew();

        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        try
        {
            using var response = await _client.SendAsync(request, cancellationToken);
            var status = (int)response.StatusCode;
            _logger.LogInformation("Maxio {Method} {Path} returned {Status} in {Elapsed} ms.",
                method, logPath, status, timer.ElapsedMilliseconds);

            if (response.StatusCode == HttpStatusCode.NotFound && method == HttpMethod.Get)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw await ToExceptionAsync(response, method, logPath, cancellationToken);
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken) ?? throw Unreadable();
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} {Path} timed out after {Elapsed} ms.", method, logPath, timer.ElapsedMilliseconds);
            throw new BillingUnavailableException(BillingFailure.Timeout, "The billing system did not respond in time.", ex);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} could not be sent.", method, logPath);
            throw new BillingUnavailableException(BillingFailure.Upstream, "The billing system could not be reached.", ex);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} returned an unreadable body.", method, logPath);
            throw Unreadable(ex);
        }
    }

    private async Task<BillingException> ToExceptionAsync(HttpResponseMessage response, HttpMethod method,
        string logPath, CancellationToken cancellationToken)
    {
        var errors = ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken));
        _logger.LogWarning("Maxio {Method} {Path} failed with {Status}: {Errors}",
            method, logPath, (int)response.StatusCode, string.Join(" ", errors));

        return response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new BillingUnavailableException(
                BillingFailure.Configuration, "The billing system did not accept the application's credentials."),
            HttpStatusCode.TooManyRequests => new BillingUnavailableException(
                BillingFailure.RateLimited, "The billing system is busy. Try again shortly."),
            HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity =>
                new BillingRejectedException(errors),
            _ => new BillingUnavailableException(BillingFailure.Upstream, "The billing system returned an error.")
        };
    }

    /// <summary>Maxio reports "errors" as a list, a single string or an object keyed by field.</summary>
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
                JsonValueKind.Object => errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value}").ToList(),
                _ => new[] { errors.ToString() }
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static BillingUnavailableException Unreadable(Exception? inner = null) =>
        new(BillingFailure.Upstream, "The billing system returned an unexpected response.", inner);

    private static string NewUniquenessToken() => Guid.NewGuid().ToString("N");
}
