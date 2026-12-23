using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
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

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary><see cref="IBillingGateway"/> backed by the Maxio Advanced Billing API.</summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;
    private const int MaxReadAttempts = 3;

    private static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioBillingGateway> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        var products = new List<ProductEnvelope>();

        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<ProductEnvelope>>(
                            $"product_families/handle:{family}/products.json?page={page.ToString(CultureInfo.InvariantCulture)}&per_page={PageSize}",
                            cancellationToken)
                        ?? throw new BillingConfigurationException(
                            $"Product family '{_options.ProductFamilyHandle}' was not found on the billing site.");
            products.AddRange(batch);
            if (batch.Count < PageSize) break;
        }

        return products
            .Select(p => p.Product)
            // A plan without a handle cannot be subscribed to by handle.
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan(p.Handle!, p.Name, p.Description, p.PriceInCents, p.Interval,
                p.IntervalUnit, p.RequireCreditCard))
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Handle, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var found = await GetAsync<CustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return found is null ? null : new BillingCustomer(found.Customer.Id, found.Customer.Reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var request = new CreateCustomerRequest(
            new NewCustomerBody(customer.FirstName, customer.LastName, customer.Email, customer.Reference),
            NewUniquenessToken());
        var created = await PostAsync<CreateCustomerRequest, CustomerEnvelope>("customers.json", request, cancellationToken);

        return new BillingCustomer(created.Customer.Id, created.Customer.Reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var subscriptions = await GetAsync<List<SubscriptionEnvelope>>(
                                $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json",
                                cancellationToken)
                            ?? new List<SubscriptionEnvelope>();

        return subscriptions.Select(s => Map(s.Subscription)).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var found = await GetAsync<SubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return found is null ? null : Map(found.Subscription);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var request = new CreateSubscriptionRequest(
            new NewSubscriptionBody(subscription.PlanHandle, subscription.CustomerId, subscription.Reference,
                _options.PaymentCollectionMethod),
            NewUniquenessToken());
        var created = await PostAsync<CreateSubscriptionRequest, SubscriptionEnvelope>("subscriptions.json", request,
            cancellationToken);

        return Map(created.Subscription);
    }

    private CustomerSubscription Map(SubscriptionBody s) => new(
        s.Id,
        s.Customer?.Id ?? 0,
        s.Reference,
        s.State,
        s.Product?.Handle,
        s.Product?.Name,
        string.Equals(s.Product?.ProductFamily?.Handle, _options.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase),
        // The subscription's own price can differ from the plan's current list price.
        s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        s.Currency,
        s.Product?.Interval,
        s.Product?.IntervalUnit,
        s.State is "canceled" or "expired" ? null : s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        s.CreatedAt);

    // The token makes the billing system drop a replay of this exact request. It is not reused for a new
    // attempt, because a rejected request consumes its token too.
    private static string NewUniquenessToken() => Guid.NewGuid().ToString("N");

    private void EnsureConfigured()
    {
        var missing = _options.MissingSettings();
        if (missing.Count > 0)
        {
            throw new BillingConfigurationException($"Billing is not configured. Missing: {string.Join(", ", missing)}.");
        }
    }

    /// <summary>Reads a resource, retrying brief outages. Returns null when it does not exist.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, path), cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound) return null;

                await EnsureSuccessAsync(response, cancellationToken);
                return await ReadAsync<T>(response, cancellationToken);
            }
            // A rate limit carries RetryAfter: it is passed to the caller rather than retried at once.
            catch (BillingUnavailableException ex) when (ex.RetryAfter is null && attempt < MaxReadAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt * attempt), cancellationToken);
            }
        }
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body,
        CancellationToken cancellationToken)
    {
        // Writes are never retried here: the caller reads the resource back to learn what happened.
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, options: Json) };
        using var response = await SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);

        return await ReadAsync<TResponse>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // The query string is left out of the logs: references contain user names.
        var path = request.RequestUri!.OriginalString.Split('?')[0];
        var timer = Stopwatch.StartNew();

        try
        {
            var response = await _http.SendAsync(request, cancellationToken);
            _logger.LogInformation("Billing API {Method} {Path} returned {StatusCode} in {ElapsedMs} ms",
                request.Method, path, (int)response.StatusCode, timer.ElapsedMilliseconds);
            return response;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                   && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Billing API {Method} {Path} failed after {ElapsedMs} ms",
                request.Method, path, timer.ElapsedMilliseconds);
            throw new BillingUnavailableException("The billing system could not be reached.", outcomeUnknown: true,
                innerException: ex);
        }
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;

        var status = (int)response.StatusCode;
        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
            case HttpStatusCode.Forbidden:
                _logger.LogError("The billing system refused the configured credentials ({StatusCode})", status);
                throw new BillingConfigurationException("The billing system refused the configured credentials.");

            case HttpStatusCode.UnprocessableEntity:
                var errors = await ReadErrorsAsync(response, cancellationToken);
                _logger.LogWarning("The billing system rejected a request: {Errors}", string.Join(" ", errors));
                throw new BillingRejectedException(errors);

            case HttpStatusCode.Conflict:
                throw new BillingUnavailableException("The billing system reported a duplicate submission.",
                    outcomeUnknown: true);

            case HttpStatusCode.TooManyRequests:
                var delta = response.Headers.RetryAfter?.Delta;
                throw new BillingUnavailableException("The billing system is limiting requests.",
                    retryAfter: delta ?? DefaultRetryAfter);

            default:
                if (status >= 500)
                {
                    throw new BillingUnavailableException($"The billing system failed with status {status}.",
                        outcomeUnknown: true);
                }

                throw new BillingException($"The billing system returned an unexpected status {status}.");
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                   ?? throw new BillingUnavailableException("The billing system returned an empty response.",
                       outcomeUnknown: true);
        }
        catch (JsonException ex)
        {
            throw new BillingUnavailableException("The billing system returned an unreadable response.",
                outcomeUnknown: true, innerException: ex);
        }
    }

    /// <summary>Errors arrive either as a list of messages or as an object of field to message.</summary>
    private static async Task<IReadOnlyList<string>> ReadErrorsAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    return errors.EnumerateArray().Select(e => e.ToString()).ToList();
                }

                if (errors.ValueKind == JsonValueKind.Object)
                {
                    return errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value}").ToList();
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Fall through: the status alone says the request was refused.
        }

        return new[] { "No reason was given." };
    }
}
