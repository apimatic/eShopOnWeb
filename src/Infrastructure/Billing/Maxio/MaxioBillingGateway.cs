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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> over the Maxio Advanced Billing REST API. The HTTP client's base
/// address and credentials are set up in <see cref="MaxioServiceCollectionExtensions"/>.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    /// <summary>
    /// eShopOnWeb captures no payment details, so subscriptions are billed by invoice. With the
    /// default (automatic) collection Maxio refuses a paid signup that has no payment method.
    /// </summary>
    private const string PaymentCollectionMethod = "remittance";

    private const int PageSize = 200;
    private const int MaxPages = 25;
    private const int MaxReadAttempts = 3;

    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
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
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await GetAsync<List<ProductEnvelope>>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", cancellationToken)
                ?? throw new BillingConfigurationException(
                    $"Maxio has no product family with the handle set in {MaxioOptions.SectionName}:{nameof(MaxioOptions.ProductFamilyHandle)}, or the site address is wrong.");

            plans.AddRange(items
                .Select(i => i.Product)
                // A plan without a handle cannot be subscribed to through this API.
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(
                    p!.Handle!,
                    p.Name ?? p.Handle!,
                    string.IsNullOrWhiteSpace(p.Description) ? null : p.Description,
                    p.PriceInCents,
                    p.Interval,
                    p.IntervalUnit ?? "month",
                    p.RequireCreditCard ?? false)));

            if (items.Count < PageSize) break;
        }

        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var response = await GetAsync<CustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return response?.Customer is { } customer ? new BillingCustomer(customer.Id, customer.Reference) : null;
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var request = new CreateCustomerRequest(
            new CreateCustomerBody(subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.Reference),
            NewUniquenessToken());

        var response = await PostAsync<CreateCustomerRequest, CustomerEnvelope>("customers.json", request, cancellationToken);
        var customer = response.Customer ?? throw UnreadableResponse();

        return new BillingCustomer(customer.Id, customer.Reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListCustomerSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var items = await GetAsync<List<SubscriptionEnvelope>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken)
            ?? new List<SubscriptionEnvelope>();

        return items
            .Where(i => i.Subscription is not null)
            .Select(i => Map(i.Subscription!))
            .OrderByDescending(s => s.CreatedAt)
            .ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var request = new CreateSubscriptionRequest(
            new CreateSubscriptionBody(planHandle, customerId, reference, PaymentCollectionMethod),
            NewUniquenessToken());

        var response = await PostAsync<CreateSubscriptionRequest, SubscriptionEnvelope>(
            "subscriptions.json", request, cancellationToken);

        return Map(response.Subscription ?? throw UnreadableResponse());
    }

    private static CustomerSubscription Map(MaxioSubscription s)
    {
        var state = s.State ?? "unknown";
        var willBillAgain = state is not ("canceled" or "expired" or "failed_to_create" or "trial_ended");

        return new CustomerSubscription(
            s.Id,
            s.Reference,
            state,
            s.Product?.Handle,
            s.Product?.Name,
            s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
            s.Currency,
            s.Product?.Interval,
            s.Product?.IntervalUnit,
            // next_assessment_at follows payment retries; current_period_ends_at does not.
            willBillAgain ? s.NextAssessmentAt ?? s.CurrentPeriodEndsAt : null,
            s.CreatedAt,
            s.ActivatedAt,
            s.CanceledAt,
            s.CancelAtEndOfPeriod ?? false,
            s.PaymentCollectionMethod);
    }

    /// <summary>
    /// Sent with every write so that a request replayed on the way to Maxio is rejected (409) instead
    /// of applied twice. It is new for each attempt: Maxio remembers a token for an hour even when the
    /// request it came with failed.
    /// </summary>
    private static string NewUniquenessToken() => Guid.NewGuid().ToString();

    private void EnsureConfigured()
    {
        if (!_options.IsConfigured)
        {
            throw new BillingConfigurationException(
                $"Billing is not configured. Set {MaxioOptions.SectionName}:{nameof(MaxioOptions.ApiKey)}, " +
                $"{MaxioOptions.SectionName}:{nameof(MaxioOptions.ProductFamilyHandle)} and " +
                $"{MaxioOptions.SectionName}:{nameof(MaxioOptions.Subdomain)} (or {MaxioOptions.SectionName}:{nameof(MaxioOptions.BaseUrl)}).");
        }
    }

    /// <summary>Reads are safe to repeat, so transient failures are retried. Returns null for 404.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                using var response = await SendAsync(request, cancellationToken);

                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                await ThrowIfFailedAsync(response, cancellationToken);

                return await ReadAsync<T>(response, cancellationToken);
            }
            // Not retried when rate limited: Maxio asks for minutes of back off.
            catch (BillingUnavailableException ex) when (!ex.RateLimited && attempt < MaxReadAttempts)
            {
                _logger.LogWarning("Maxio read attempt {Attempt} failed, retrying: {Reason}", attempt, ex.Message);
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt * attempt), cancellationToken);
            }
        }
    }

    /// <summary>Writes are never retried here. The caller reads back to learn what happened.</summary>
    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body,
        CancellationToken cancellationToken) where TResponse : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, options: _json)
        };
        // A buffered body carries a Content-Length, which not every server or proxy can do without.
        await request.Content.LoadIntoBufferAsync();

        using var response = await SendAsync(request, cancellationToken);
        await ThrowIfFailedAsync(response, cancellationToken);

        return await ReadAsync<TResponse>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await _http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new BillingUnavailableException("The billing system could not be reached.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingUnavailableException("The billing system did not respond in time.", ex);
        }
    }

    private async Task ThrowIfFailedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;

        var status = (int)response.StatusCode;
        var errors = await ReadErrorsAsync(response, cancellationToken);

        // The path only: the query string can carry the user name.
        _logger.LogWarning("Maxio returned {StatusCode} for {Method} {Path}: {Errors}",
            status, response.RequestMessage?.Method, response.RequestMessage?.RequestUri?.AbsolutePath,
            string.Join(" ", errors));

        switch (response.StatusCode)
        {
            case HttpStatusCode.UnprocessableEntity:
                throw new BillingRejectedException(errors);
            case HttpStatusCode.Conflict:
                throw new SubscriptionInProgressException();
            case HttpStatusCode.Unauthorized:
            case HttpStatusCode.Forbidden:
                throw new BillingConfigurationException(
                    $"Maxio rejected the credentials in {MaxioOptions.SectionName}:{nameof(MaxioOptions.ApiKey)} ({status}).");
            case HttpStatusCode.TooManyRequests:
                throw new BillingUnavailableException("The billing system is limiting requests.", rateLimited: true,
                    retryAfter: response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(2));
            default:
                throw new BillingUnavailableException($"The billing system returned status {status}.");
        }
    }

    /// <summary>Maxio sends <c>errors</c> either as a list of strings or as an object of field messages.</summary>
    private static async Task<IReadOnlyList<string>> ReadErrorsAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var messages = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                Collect(errors, field: null, messages);
            }
        }
        catch (JsonException)
        {
            // Not every error response has a JSON body.
        }

        return messages;

        static void Collect(JsonElement element, string? field, List<string> into)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    into.Add(field is null ? element.GetString()! : $"{field}: {element.GetString()}");
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray()) Collect(item, field, into);
                    break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject()) Collect(property.Value, property.Name, into);
                    break;
            }
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(_json, cancellationToken) ?? throw UnreadableResponse();
        }
        catch (JsonException ex)
        {
            throw UnreadableResponse(ex);
        }
    }

    private static BillingUnavailableException UnreadableResponse(Exception? inner = null)
        => new("The billing system sent a response that could not be read.", inner);
}
