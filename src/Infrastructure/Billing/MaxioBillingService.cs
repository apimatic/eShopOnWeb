using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBillingService : IMaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 100;
    private const string PaymentCollectionMethod = "remittance";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions RequestJsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new(StringComparer.OrdinalIgnoreCase);

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        HttpClient httpClient,
        IOptions<MaxioOptions> options,
        ILogger<MaxioBillingService> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = RequireProductFamilyHandle();
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?per_page={PageSize}&page={page}";
            var (statusCode, body) = await SendAsync(HttpMethod.Get, path, null, cancellationToken);

            if (statusCode != HttpStatusCode.OK)
            {
                throw CreateApiException("list subscription plans", statusCode, body);
            }

            var products = Deserialize<List<MaxioProductEnvelope>>(body, "list subscription plans") ?? new List<MaxioProductEnvelope>();
            foreach (var envelope in products)
            {
                var product = envelope.Product;
                if (product is null || product.ArchivedAt.HasValue || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan(
                    product.Id,
                    product.Handle!,
                    product.Name ?? product.Handle!,
                    product.Description,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit ?? string.Empty,
                    product.RequireCreditCard,
                    product.ProductFamily?.Handle ?? familyHandle));
            }

            if (products.Count < PageSize)
            {
                break;
            }
        }

        return plans;
    }

    public async Task<SubscribeResult> SubscribeAsync(
        SubscriberInfo subscriber,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A subscription plan handle is required.", nameof(planHandle));
        }

        var normalizedPlanHandle = planHandle.Trim();
        var gate = UserLocks.GetOrAdd(subscriber.CustomerReference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);

        try
        {
            var plans = await ListPlansAsync(cancellationToken);
            var plan = plans.FirstOrDefault(p =>
                string.Equals(p.Handle, normalizedPlanHandle, StringComparison.OrdinalIgnoreCase));

            if (plan is null)
            {
                throw new SubscriptionPlanNotFoundException(normalizedPlanHandle, RequireProductFamilyHandle());
            }

            var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
            var customerSubscriptions = await GetSubscriptionsForCustomerIdAsync(customer.Id, cancellationToken);

            var existingSubscription = customerSubscriptions.FirstOrDefault(s =>
                string.Equals(s.ProductHandle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
                IsLiveState(s.State));

            if (existingSubscription is not null)
            {
                _logger.LogInformation(
                    "Returning existing {State} subscription {SubscriptionId} for customer {CustomerReference} and plan {PlanHandle}.",
                    existingSubscription.State,
                    existingSubscription.Id,
                    subscriber.CustomerReference,
                    plan.Handle);
                return new SubscribeResult(existingSubscription, Created: false);
            }

            var baseReference = $"eshop:{subscriber.UserName}:{plan.Handle}";
            var reference = baseReference;
            var existingByReference = await FindSubscriptionByReferenceAsync(baseReference, cancellationToken);
            if (existingByReference is not null)
            {
                reference = $"{baseReference}:{Guid.NewGuid():N}";
            }

            var request = new CreateMaxioSubscriptionRequest
            {
                Subscription = new CreateMaxioSubscriptionData
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customer.Id,
                    Reference = reference,
                    PaymentCollectionMethod = PaymentCollectionMethod
                }
            };

            var payload = JsonSerializer.Serialize(request, RequestJsonOptions);
            var (statusCode, body) = await SendAsync(HttpMethod.Post, "subscriptions.json", payload, cancellationToken);

            if (statusCode == HttpStatusCode.Created || statusCode == HttpStatusCode.OK)
            {
                var subscription = ParseSubscription(body, "create subscription");
                _logger.LogInformation(
                    "Created subscription {SubscriptionId} for customer {CustomerReference} and plan {PlanHandle}.",
                    subscription.Id,
                    subscriber.CustomerReference,
                    plan.Handle);
                return new SubscribeResult(subscription, Created: true);
            }

            if (statusCode == HttpStatusCode.UnprocessableEntity)
            {
                var raceWinner = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
                if (raceWinner is not null)
                {
                    return new SubscribeResult(raceWinner, Created: false);
                }

                var currentSubscriptions = await GetSubscriptionsForCustomerIdAsync(customer.Id, cancellationToken);
                var activeNow = currentSubscriptions.FirstOrDefault(s =>
                    string.Equals(s.ProductHandle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
                    IsLiveState(s.State));

                if (activeNow is not null)
                {
                    return new SubscribeResult(activeNow, Created: false);
                }
            }

            throw CreateApiException("create subscription", statusCode, body);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(
        string customerReference,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(customerReference))
        {
            return Array.Empty<BillingSubscription>();
        }

        var customer = await FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        return await GetSubscriptionsForCustomerIdAsync(customer.Id, cancellationToken);
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscriberInfo subscriber, CancellationToken cancellationToken)
    {
        var reference = subscriber.CustomerReference;
        var existing = await FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var request = new CreateMaxioCustomerRequest
        {
            Customer = new CreateMaxioCustomerData
            {
                FirstName = subscriber.FirstName,
                LastName = subscriber.LastName,
                Email = subscriber.Email,
                Reference = reference,
                Organization = "eShopOnWeb"
            }
        };

        var payload = JsonSerializer.Serialize(request, RequestJsonOptions);
        var (statusCode, body) = await SendAsync(HttpMethod.Post, "customers.json", payload, cancellationToken);

        if (statusCode == HttpStatusCode.Created || statusCode == HttpStatusCode.OK)
        {
            return ParseCustomer(body, "create customer");
        }

        if (statusCode == HttpStatusCode.UnprocessableEntity)
        {
            var concurrentCustomer = await FindCustomerByReferenceAsync(reference, cancellationToken);
            if (concurrentCustomer is not null)
            {
                return concurrentCustomer;
            }
        }

        throw CreateApiException("create customer", statusCode, body);
    }

    private async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var (statusCode, body) = await SendAsync(HttpMethod.Get, path, null, cancellationToken);

        if (statusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (statusCode != HttpStatusCode.OK)
        {
            throw CreateApiException("look up customer", statusCode, body);
        }

        return ParseCustomer(body, "look up customer");
    }

    private async Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var (statusCode, body) = await SendAsync(HttpMethod.Get, path, null, cancellationToken);

        if (statusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (statusCode != HttpStatusCode.OK)
        {
            throw CreateApiException("look up subscription", statusCode, body);
        }

        return ParseSubscription(body, "look up subscription");
    }

    private async Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsForCustomerIdAsync(int customerId, CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var (statusCode, body) = await SendAsync(HttpMethod.Get, path, null, cancellationToken);

        if (statusCode == HttpStatusCode.NotFound)
        {
            return Array.Empty<BillingSubscription>();
        }

        if (statusCode != HttpStatusCode.OK)
        {
            throw CreateApiException("list customer subscriptions", statusCode, body);
        }

        var subscriptions = Deserialize<List<MaxioSubscriptionEnvelope>>(body, "list customer subscriptions")
            ?? new List<MaxioSubscriptionEnvelope>();

        return subscriptions
            .Where(envelope => envelope.Subscription is not null)
            .Select(envelope => MapSubscription(envelope.Subscription!))
            .ToList();
    }

    private async Task<(HttpStatusCode StatusCode, string Body)> SendAsync(
        HttpMethod method,
        string relativePath,
        string? jsonBody,
        CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(method, BuildUri(relativePath));
        var apiKey = RequireApiKey();
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{apiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return (response.StatusCode, body);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioApiException(0, "The Maxio API request timed out.");
        }
        catch (HttpRequestException ex)
        {
            throw new MaxioApiException(0, $"Unable to reach the Maxio API: {ex.Message}", ex);
        }
        finally
        {
            request.Dispose();
        }
    }

    private Uri BuildUri(string relativePath)
    {
        var baseUrl = ResolveBaseUrl();
        var combined = $"{baseUrl.TrimEnd('/')}/{relativePath.TrimStart('/')}";
        return new Uri(combined, UriKind.Absolute);
    }

    private string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            return _options.BaseUrl!.Trim();
        }

        if (string.IsNullOrWhiteSpace(_options.Subdomain))
        {
            throw new MaxioConfigurationException(
                "Maxio is not configured. Set Maxio:BaseUrl or Maxio:Subdomain (and Maxio:ApiKey, Maxio:ProductFamilyHandle).");
        }

        return $"https://{_options.Subdomain.Trim()}.chargify.com";
    }

    private string RequireApiKey()
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new MaxioConfigurationException("Maxio:ApiKey is not configured.");
        }

        return _options.ApiKey.Trim();
    }

    private string RequireProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }

        return _options.ProductFamilyHandle.Trim();
    }

    private static MaxioCustomer ParseCustomer(string body, string operation)
    {
        var envelope = Deserialize<MaxioCustomerEnvelope>(body, operation);
        if (envelope?.Customer is null)
        {
            throw new MaxioApiException(502, $"Maxio returned an unexpected response while trying to {operation}.");
        }

        return envelope.Customer;
    }

    private static BillingSubscription ParseSubscription(string body, string operation)
    {
        var envelope = Deserialize<MaxioSubscriptionEnvelope>(body, operation);
        if (envelope?.Subscription is null)
        {
            throw new MaxioApiException(502, $"Maxio returned an unexpected response while trying to {operation}.");
        }

        return MapSubscription(envelope.Subscription);
    }

    private static BillingSubscription MapSubscription(MaxioSubscription subscription)
    {
        return new BillingSubscription(
            subscription.Id,
            subscription.Reference,
            subscription.State ?? string.Empty,
            subscription.Product?.Handle ?? string.Empty,
            subscription.Product?.Name ?? string.Empty,
            subscription.ProductPriceInCents,
            subscription.Currency,
            subscription.Product?.Interval ?? 0,
            subscription.Product?.IntervalUnit ?? string.Empty,
            subscription.CurrentPeriodStartedAt,
            subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt,
            subscription.ActivatedAt,
            subscription.CreatedAt,
            subscription.CanceledAt,
            subscription.PaymentCollectionMethod,
            subscription.Customer?.Id ?? 0,
            subscription.Customer?.Reference,
            subscription.Customer?.Email);
    }

    private static T? Deserialize<T>(string body, string operation)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(502, $"Maxio returned invalid JSON while trying to {operation}.", ex);
        }
    }

    private static bool IsLiveState(string? state)
    {
        if (string.IsNullOrWhiteSpace(state))
        {
            return false;
        }

        return !string.Equals(state, "canceled", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(state, "expired", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(state, "failed_to_create", StringComparison.OrdinalIgnoreCase);
    }

    private static MaxioApiException CreateApiException(string operation, HttpStatusCode statusCode, string body)
    {
        var message = ExtractErrorMessage(body, statusCode);
        return new MaxioApiException(
            (int)statusCode,
            $"Maxio API failed to {operation} ({(int)statusCode}): {message}");
    }

    private static string ExtractErrorMessage(string body, HttpStatusCode statusCode)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return $"Maxio returned {(int)statusCode} ({statusCode}).";
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    var messages = errors.EnumerateArray()
                        .Select(error => error.ValueKind == JsonValueKind.String ? error.GetString() : error.ToString())
                        .Where(message => !string.IsNullOrWhiteSpace(message))
                        .ToList();

                    if (messages.Count > 0)
                    {
                        return string.Join("; ", messages);
                    }
                }
                else if (errors.ValueKind == JsonValueKind.Object)
                {
                    var messages = errors.EnumerateObject()
                        .Select(property => $"{property.Name}: {property.Value}")
                        .ToList();

                    if (messages.Count > 0)
                    {
                        return string.Join("; ", messages);
                    }
                }
                else if (errors.ValueKind == JsonValueKind.String)
                {
                    return errors.GetString() ?? body;
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to returning a bounded plain-text response.
        }

        return body.Length > 500 ? body[..500] : body;
    }
}
