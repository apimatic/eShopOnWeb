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

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio Advanced Billing implementation of <see cref="ISubscriptionBillingGateway"/>.
/// Reads are retried on transient failures; writes are sent once, and callers reconcile them by reference.
/// </summary>
public class MaxioBillingGateway : ISubscriptionBillingGateway
{
    // eShopOnWeb captures no card, so renewals are invoiced rather than charged automatically.
    private const string PaymentCollectionMethod = "remittance";
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private const int MaxReadAttempts = 3;

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);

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
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await GetAsync<List<ProductEnvelope>>(
                    $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", cancellationToken)
                ?? throw new BillingNotConfiguredException(
                    $"The product family set in {MaxioSettings.SectionName}:{nameof(MaxioSettings.ProductFamilyHandle)} does not exist");

            // Products without a handle cannot be referred to by clients.
            plans.AddRange(products
                .Select(e => e.Product)
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(
                    p!.Handle!,
                    p.Name ?? p.Handle!,
                    p.Description,
                    p.PriceInCents,
                    p.Interval,
                    p.IntervalUnit ?? string.Empty,
                    p.ProductFamily?.Handle ?? _settings.ProductFamilyHandle!,
                    p.RequireCreditCard ?? false)));

            if (products.Count < PageSize) break;
        }

        return plans;
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var envelope = await GetAsync<CustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return envelope is null ? null : ToCustomer(envelope);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var body = new CreateCustomerEnvelope(new CreateCustomerBody(
            subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.Reference));

        var envelope = await PostAsync<CreateCustomerEnvelope, CustomerEnvelope>(
            "customers.json", body, subscriber.Reference, cancellationToken);

        return ToCustomer(envelope);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var envelopes = await GetAsync<List<SubscriptionEnvelope>>($"customers/{customerId}/subscriptions.json", cancellationToken)
            ?? throw new BillingUnavailableException("The billing customer no longer exists");

        return envelopes.Select(ToSubscription).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var envelope = await GetAsync<SubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return envelope is null ? null : ToSubscription(envelope);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var body = new CreateSubscriptionEnvelope(new CreateSubscriptionBody(
            subscription.PlanHandle, subscription.CustomerId, PaymentCollectionMethod, subscription.Reference));

        var envelope = await PostAsync<CreateSubscriptionEnvelope, SubscriptionEnvelope>(
            "subscriptions.json", body, subscription.Reference, cancellationToken);

        return ToSubscription(envelope);
    }

    private static BillingCustomer ToCustomer(CustomerEnvelope envelope)
    {
        var customer = envelope.Customer ?? throw UnexpectedResponse();
        return new BillingCustomer(customer.Id, customer.Reference ?? string.Empty);
    }

    private static CustomerSubscription ToSubscription(SubscriptionEnvelope envelope)
    {
        var s = envelope.Subscription ?? throw UnexpectedResponse();

        return new CustomerSubscription(
            s.Id,
            s.Reference,
            s.State ?? throw UnexpectedResponse(),
            s.Product?.Handle ?? string.Empty,
            s.Product?.Name ?? string.Empty,
            s.Product?.ProductFamily?.Handle ?? string.Empty,
            // The price this subscription is billed, which can lag behind the catalog price.
            s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
            s.Currency,
            s.Product?.Interval ?? 0,
            s.Product?.IntervalUnit ?? string.Empty,
            s.NextAssessmentAt,
            s.CurrentPeriodEndsAt,
            s.CreatedAt,
            s.CancelAtEndOfPeriod ?? false);
    }

    private void EnsureConfigured()
    {
        var problems = _settings.Validate();
        if (problems.Count > 0)
        {
            throw new BillingNotConfiguredException(string.Join("; ", problems));
        }
    }

    /// <summary>Returns null when the resource does not exist.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = CreateRequest(HttpMethod.Get, path);
                return await SendAsync<T>(request, ReadTimeout, reference: null, allowNotFound: true, cancellationToken);
            }
            catch (TransientBillingException ex) when (attempt < MaxReadAttempts)
            {
                var delay = ex.RetryAfter ?? TimeSpan.FromMilliseconds(500 * attempt * attempt);
                await Task.Delay(delay < MaxRetryDelay ? delay : MaxRetryDelay, cancellationToken);
            }
        }
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body, string reference, CancellationToken cancellationToken)
        where TResponse : class
    {
        using var request = CreateRequest(HttpMethod.Post, path);
        request.Content = JsonContent.Create(body, options: MaxioJson.Options);

        var response = await SendAsync<TResponse>(request, WriteTimeout, reference, allowNotFound: false, cancellationToken);
        return response ?? throw UnexpectedResponse();
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        // Concatenated rather than resolved as a relative URI so that any path in BaseUrl is kept.
        var request = new HttpRequestMessage(method, $"{_settings.GetBaseAddress().TrimEnd('/')}/{path}");
        // Maxio uses basic authentication with the API key as user name and "x" as password.
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<T?> SendAsync<T>(HttpRequestMessage request, TimeSpan timeout, string? reference,
        bool allowNotFound, CancellationToken cancellationToken) where T : class
    {
        // Query strings carry user references (email addresses), so only the path is logged.
        var path = request.RequestUri!.AbsolutePath;
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        try
        {
            using var response = await _httpClient.SendAsync(request, timeoutSource.Token);
            _logger.LogInformation("Maxio {Method} {Path} responded {StatusCode}", request.Method, path, (int)response.StatusCode);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(MaxioJson.Options, timeoutSource.Token)
                    ?? throw UnexpectedResponse();
            }

            if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound)
            {
                return null;
            }

            throw await ToExceptionAsync(response, path, reference, timeoutSource.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} {Path} timed out", request.Method, path);
            throw new TransientBillingException("The billing provider did not respond in time", ex);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} could not be reached", request.Method, path);
            throw new TransientBillingException("The billing provider could not be reached", ex);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio {Method} {Path} returned an unreadable response", request.Method, path);
            throw new BillingUnavailableException("The billing provider returned an unreadable response", ex);
        }
    }

    private async Task<Exception> ToExceptionAsync(HttpResponseMessage response, string path, string? reference,
        CancellationToken cancellationToken)
    {
        var status = response.StatusCode;

        if (status == HttpStatusCode.UnprocessableEntity)
        {
            var errors = ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken));

            // e.g. "Reference: must be unique - that value has been taken."
            if (reference is not null && errors.Any(e =>
                    e.StartsWith("Reference", StringComparison.OrdinalIgnoreCase) &&
                    e.Contains("unique", StringComparison.OrdinalIgnoreCase)))
            {
                return new DuplicateBillingReferenceException(reference);
            }

            _logger.LogWarning("Maxio rejected {Path}: {Errors}", path, string.Join(" ", errors));
            return new BillingRejectedException(errors);
        }

        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _logger.LogError("Maxio refused the configured credentials ({StatusCode}). Check the {Section} settings.",
                (int)status, MaxioSettings.SectionName);
            return new BillingUnavailableException("The billing provider refused the request");
        }

        var message = $"The billing provider responded with status {(int)status}";
        var retryAfter = response.Headers.RetryAfter?.Delta;

        return status == HttpStatusCode.TooManyRequests || (int)status >= 500
            ? new TransientBillingException(message, retryAfter: retryAfter)
            : new BillingUnavailableException(message);
    }

    // "errors" is usually a list of messages, but some endpoints use a string or a field-to-message map.
    private static IReadOnlyList<string> ReadErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            return errors.ValueKind switch
            {
                JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                JsonValueKind.Object => errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}").ToList(),
                JsonValueKind.String => new[] { errors.GetString()! },
                _ => Array.Empty<string>()
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static BillingUnavailableException UnexpectedResponse() =>
        new("The billing provider returned an unexpected response");

    /// <summary>A failure worth retrying for requests that are safe to repeat.</summary>
    private sealed class TransientBillingException : BillingUnavailableException
    {
        public TransientBillingException(string message, Exception? innerException = null, TimeSpan? retryAfter = null)
            : base(message, innerException, retryAfter)
        {
        }
    }
}
