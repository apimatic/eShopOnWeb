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
/// Maxio Advanced Billing implementation of <see cref="IBillingGateway"/>, built to the OpenAPI
/// specification in maxio-spec/.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    // No card is captured, so new subscriptions are invoice billed. With "automatic" collection
    // Maxio refuses a paid sign-up that has no payment method on file.
    private const string CollectionMethod = "remittance";

    private const int PageSize = 200;
    private const int MaxPages = 50;
    private const int MaxReadAttempts = 3;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>GET /product_families/{product_family_id}/products.json</summary>
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new BillingConfigurationException(
                $"Billing is not configured: set {MaxioOptions.SectionName}:{nameof(MaxioOptions.ProductFamilyHandle)}.");
        }

        var family = "handle:" + Uri.EscapeDataString(_options.ProductFamilyHandle);
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await GetAsync<List<ProductResponse>>(
                $"product_families/{family}/products.json?page={page}&per_page={PageSize}&include_archived=false",
                cancellationToken)
                ?? throw new BillingConfigurationException(
                    $"Product family '{_options.ProductFamilyHandle}' was not found in the billing system.");

            plans.AddRange(products
                .Select(p => p.Product)
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(
                    p!.Handle!,
                    p.Name ?? p.Handle!,
                    p.Description,
                    p.PriceInCents ?? 0,
                    p.Interval ?? 1,
                    p.IntervalUnit,
                    p.RequireCreditCard ?? false)));

            if (products.Count < PageSize) break;
        }

        return plans;
    }

    /// <summary>GET /customers/lookup.json</summary>
    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return response?.Customer is { } customer ? new BillingCustomer(customer.Id, customer.Reference) : null;
    }

    /// <summary>POST /customers.json</summary>
    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var response = await PostAsync<CreateCustomerRequest, CustomerResponse>(
            "customers.json",
            new CreateCustomerRequest(new CreateCustomer(
                subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.CustomerReference)),
            cancellationToken);

        var customer = response.Customer
            ?? throw new BillingException("The billing system returned no customer.");
        return new BillingCustomer(customer.Id, customer.Reference ?? subscriber.CustomerReference);
    }

    /// <summary>GET /customers/{customer_id}/subscriptions.json</summary>
    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<List<SubscriptionResponse>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken)
            ?? throw new BillingException("The billing customer no longer exists.");

        return response
            .Where(r => r.Subscription != null)
            .Select(r => Map(r.Subscription!, customerId))
            .ToList();
    }

    /// <summary>GET /subscriptions/lookup.json</summary>
    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<SubscriptionResponse>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return response?.Subscription is { } subscription ? Map(subscription, null) : null;
    }

    /// <summary>POST /subscriptions.json</summary>
    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription,
        CancellationToken cancellationToken = default)
    {
        var response = await PostAsync<CreateSubscriptionRequest, SubscriptionResponse>(
            "subscriptions.json",
            new CreateSubscriptionRequest(new CreateSubscription(
                subscription.CustomerId, subscription.PlanHandle, subscription.Reference, CollectionMethod)),
            cancellationToken);

        return Map(response.Subscription
            ?? throw new BillingException("The billing system returned no subscription."), subscription.CustomerId);
    }

    private static CustomerSubscription Map(MaxioSubscription s, long? customerId) => new(
        s.Id,
        s.Reference,
        s.Customer?.Id ?? customerId,
        s.Product?.Handle,
        s.Product?.Name,
        s.State ?? "unknown",
        s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        s.Currency,
        s.Product?.Interval,
        s.Product?.IntervalUnit,
        s.NextAssessmentAt,
        s.CurrentPeriodEndsAt,
        s.CreatedAt,
        s.CancelAtEndOfPeriod ?? false);

    /// <summary>Returns null on 404. Reads are safe to repeat, so transient failures are retried.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound) return null;

                await EnsureSuccessAsync(response, path, cancellationToken);
                return await ReadAsync<T>(response, cancellationToken);
            }
            catch (BillingUnavailableException ex) when (attempt < MaxReadAttempts)
            {
                var delay = ex.RetryAfter ?? TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt - 1));
                await Task.Delay(delay < MaxRetryDelay ? delay : MaxRetryDelay, cancellationToken);
            }
        }
    }

    /// <summary>Writes are never retried here; callers reconcile by reference instead.</summary>
    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body,
        CancellationToken cancellationToken) where TResponse : class
    {
        using var content = JsonContent.Create(body, options: MaxioJson.Options);
        using var response = await SendAsync(HttpMethod.Post, path, content, cancellationToken);

        await EnsureSuccessAsync(response, path, cancellationToken);
        return await ReadAsync<TResponse>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new BillingConfigurationException(
                $"Billing is not configured: set {MaxioOptions.SectionName}:{nameof(MaxioOptions.ApiKey)}.");
        }

        using var request = new HttpRequestMessage(method, new Uri(_options.ResolveBaseAddress(), path))
        {
            Content = content
        };
        // HTTP Basic with the API key as user name and "x" as password, per the specification.
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            var response = await _httpClient.SendAsync(request, cancellationToken);
            _logger.LogInformation("Maxio {Method} {Path} responded {StatusCode}.",
                method, WithoutQuery(path), (int)response.StatusCode);
            return response;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} failed.", method, WithoutQuery(path));
            throw new BillingUnavailableException("The billing system could not be reached.", innerException: ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} {Path} timed out.", method, WithoutQuery(path));
            throw new BillingUnavailableException("The billing system timed out.", innerException: ex);
        }
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string path, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;

        var status = response.StatusCode;
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _logger.LogError("Maxio rejected the configured API key ({StatusCode}).", (int)status);
            throw new BillingConfigurationException("The billing system rejected the configured credentials.");
        }

        if (status == HttpStatusCode.TooManyRequests || (int)status >= 500)
        {
            throw new BillingUnavailableException("The billing system is temporarily unavailable.",
                response.Headers.RetryAfter?.Delta);
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (status == HttpStatusCode.UnprocessableEntity)
        {
            var errors = ParseErrors(body);
            _logger.LogWarning("Maxio refused {Path}: {Errors}", WithoutQuery(path), string.Join(" ", errors));
            throw new BillingValidationException(errors);
        }

        _logger.LogError("Maxio {Path} returned unexpected status {StatusCode}.", WithoutQuery(path), (int)status);
        throw new BillingException($"The billing system returned an unexpected status ({(int)status}).");
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(MaxioJson.Options, cancellationToken)
                ?? throw new BillingException("The billing system returned an empty response.");
        }
        catch (JsonException ex)
        {
            throw new BillingException("The billing system returned a response that could not be read.", ex);
        }
    }

    /// <summary>
    /// The specification's error models put either a list of strings or an object of
    /// field messages under "errors".
    /// </summary>
    private static IReadOnlyList<string> ParseErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errors))
            {
                return errors.ValueKind switch
                {
                    JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                    JsonValueKind.Object => errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}").ToList(),
                    _ => new List<string> { errors.ToString() }
                };
            }
        }
        catch (JsonException)
        {
            // Fall through: a non-JSON body carries nothing safe to show a caller.
        }

        return Array.Empty<string>();
    }

    private static string WithoutQuery(string path) => path.Split('?')[0];
}
