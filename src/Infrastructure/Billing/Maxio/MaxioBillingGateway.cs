using System;
using System.Collections.Generic;
using System.Globalization;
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

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> over the Maxio Advanced Billing HTTP API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;
    private const int MaxReadAttempts = 3;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = false
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioOptions> options,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}";
            var products = await GetAsync<List<ProductEnvelope>>(path, cancellationToken)
                ?? throw new BillingConfigurationException(
                    $"Product family '{_options.ProductFamilyHandle}' was not found on the billing site.");

            // A plan without a handle cannot be referred to, so it is not offered.
            plans.AddRange(products
                .Select(p => p.Product)
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(p!.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents,
                    p.Interval, p.IntervalUnit ?? string.Empty, p.RequireCreditCard)));

            if (products.Count < PageSize)
            {
                return plans;
            }
        }
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await GetAsync<CustomerEnvelope>(path, cancellationToken);

        return envelope is null ? null : ToCustomer(envelope);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var body = new CreateCustomerEnvelope(new MaxioNewCustomer(customer.FirstName, customer.LastName,
            customer.Email, customer.Reference));

        return ToCustomer(await PostAsync<CustomerEnvelope>("customers.json", body, cancellationToken));
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var path = string.Create(CultureInfo.InvariantCulture, $"customers/{customerId}/subscriptions.json");
        var envelopes = await GetAsync<List<SubscriptionEnvelope>>(path, cancellationToken)
            ?? throw new BillingUnavailableException("The billing system no longer knows this customer.");

        return envelopes.Select(ToSubscription).ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string reference, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var body = new CreateSubscriptionEnvelope(new MaxioNewSubscription(customerId, planHandle, reference,
            _options.PaymentCollectionMethod));

        return ToSubscription(await PostAsync<SubscriptionEnvelope>("subscriptions.json", body, cancellationToken));
    }

    private static BillingCustomer ToCustomer(CustomerEnvelope envelope) =>
        envelope.Customer is { Id: > 0 } customer
            ? new BillingCustomer(customer.Id, customer.Reference)
            : throw UnexpectedResponse();

    private static CustomerSubscription ToSubscription(SubscriptionEnvelope envelope)
    {
        if (envelope.Subscription is not { Id: > 0, State: not null } s)
        {
            throw UnexpectedResponse();
        }

        var subscription = new CustomerSubscription(s.Id, s.Reference, s.Product?.Handle, s.Product?.Name,
            s.ProductPriceInCents, s.Currency, s.Product?.Interval, s.Product?.IntervalUnit, s.State,
            s.NextAssessmentAt, s.CreatedAt);

        // Nothing more will be billed, whatever date is still on the record.
        return subscription.HasEnded ? subscription with { NextBillingAt = null } : subscription;
    }

    private static BillingUnavailableException UnexpectedResponse(Exception? inner = null) =>
        new("The billing system returned an unexpected response.", inner);

    private void EnsureConfigured()
    {
        var missing = _options.MissingSettings();
        if (missing.Count > 0)
        {
            throw new BillingConfigurationException(
                $"Subscription billing is not configured. Missing: {string.Join(", ", missing)}.");
        }
    }

    /// <summary>Returns null for 404. Reads are safe to repeat, so transient failures are retried.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            var delay = TimeSpan.FromMilliseconds(250 * attempt * attempt);
            try
            {
                using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                if (response.IsSuccessStatusCode)
                {
                    return await ReadAsync<T>(response, cancellationToken);
                }

                var retryAfter = response.Headers.RetryAfter?.Delta;
                if (attempt >= MaxReadAttempts || !IsTransient(response.StatusCode) || retryAfter > MaxRetryDelay)
                {
                    throw await ToExceptionAsync(HttpMethod.Get, response, cancellationToken);
                }

                delay = retryAfter ?? delay;
            }
            catch (HttpRequestException ex)
            {
                if (attempt >= MaxReadAttempts)
                {
                    throw new BillingUnavailableException("The billing system could not be reached.", ex);
                }
            }

            await Task.Delay(delay, cancellationToken);
        }
    }

    /// <summary>Writes are sent once. The caller finds out what happened by reading.</summary>
    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            using var response = await SendAsync(HttpMethod.Post, path, body, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw await ToExceptionAsync(HttpMethod.Post, response, cancellationToken);
            }

            return await ReadAsync<T>(response, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new BillingUnavailableException("The billing system could not be reached.", ex);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken)
    {
        // Joined by hand so that a base URL with a path prefix keeps it.
        using var request = new HttpRequestMessage(method, $"{_options.ResolveBaseUrl().TrimEnd('/')}/{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        // Query strings carry customer references (email addresses), so only the path is logged.
        var resource = path.Split('?')[0];
        try
        {
            var response = await _httpClient.SendAsync(request, cancellationToken);
            _logger.LogInformation("Maxio {Method} {Resource} responded {StatusCode}",
                method, resource, (int)response.StatusCode);
            return response;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} {Resource} timed out", method, resource);
            throw new BillingUnavailableException("The billing system did not respond in time.", ex);
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw UnexpectedResponse();
        }
        catch (JsonException ex)
        {
            throw UnexpectedResponse(ex);
        }
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private async Task<BillingException> ToExceptionAsync(HttpMethod method, HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var status = response.StatusCode;
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new BillingConfigurationException(
                $"The billing system refused the credentials ({(int)status}). Check Maxio:ApiKey and Maxio:Subdomain.");
        }

        var errors = ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken));
        if (errors.Count > 0)
        {
            _logger.LogWarning("Maxio {Method} failed with {StatusCode}: {Errors}",
                method, (int)status, string.Join(" ", errors));
        }

        // Only a refused write is the caller's concern. 409 (duplicate submission) leaves the outcome open.
        if (method == HttpMethod.Post && status is HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest)
        {
            return new BillingRequestRejectedException(
                errors.Count > 0 ? errors : new[] { "The billing system refused the request." });
        }

        return new BillingUnavailableException($"The billing system responded with status {(int)status}.");
    }

    /// <summary>Maxio reports errors as a list, or as an object keyed by field name.</summary>
    private static IReadOnlyList<string> ReadErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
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
}
