using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public class MaxioBillingService : ISubscriptionBillingService
{
    private const int MaxProductsPerPage = 200;

    private static readonly HashSet<string> ExistingSubscriptionStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "active", "trialing", "pending", "assessing", "past_due", "soft_failure", "unpaid",
        "paused", "suspended", "awaiting_signup", "on_hold"
    };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingService> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(_options.ProductFamilyHandle)}/products.json?per_page={MaxProductsPerPage}&page={page}&include_archived=false";
            var items = await SendAsync<List<ProductResponse>>(HttpMethod.Get, path, null, cancellationToken);
            var products = items ?? new List<ProductResponse>();

            plans.AddRange(products
                .Where(item => item.Product != null && item.Product.ArchivedAt == null)
                .Select(item => ToPlan(item.Product!)));

            if (products.Count < MaxProductsPerPage)
            {
                break;
            }
        }

        return plans.OrderBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<SubscriptionSnapshot> SubscribeAsync(
        SubscriptionCustomer customer,
        string planHandle,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var plan = (await GetPlansAsync(cancellationToken))
            .FirstOrDefault(item => string.Equals(item.Handle, planHandle, StringComparison.Ordinal));

        if (plan == null)
        {
            throw new SubscriptionBillingException(HttpStatusCode.NotFound, "The requested subscription plan is unavailable.");
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new SubscriptionBillingException(HttpStatusCode.Conflict, "This plan requires a payment method that this subscription flow does not collect.");
        }

        var maxioCustomer = await GetOrCreateCustomerAsync(customer, cancellationToken);
        var existing = await FindExistingSubscriptionAsync(maxioCustomer.Id, plan.Handle, cancellationToken);
        if (existing != null)
        {
            return existing;
        }

        var uniquenessToken = CreateUniquenessToken(customer.Reference, plan.Handle);
        var request = new CreateSubscriptionRequest
        {
            Subscription = new CreateSubscription
            {
                CustomerId = maxioCustomer.Id,
                ProductHandle = plan.Handle,
                PaymentCollectionMethod = "remittance"
            },
            UniquenessToken = uniquenessToken
        };

        SubscriptionResponse? response;
        try
        {
            response = await SendAsync<SubscriptionResponse>(HttpMethod.Post, "subscriptions.json", request, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            // Maxio rejects a repeated uniqueness token. Read the system of record to
            // distinguish a successful first request from an unrelated conflict.
            existing = await FindExistingSubscriptionAsync(maxioCustomer.Id, plan.Handle, cancellationToken);
            if (existing != null)
            {
                return existing;
            }

            throw new SubscriptionBillingException(HttpStatusCode.Conflict, "A subscription request for this plan is already being processed.");
        }
        catch (MaxioApiException ex)
        {
            _logger.LogWarning("Maxio rejected subscription creation with HTTP status {StatusCode}.", (int)ex.StatusCode);
            _logger.LogDebug("Maxio subscription creation validation details: {ErrorSummary}", ex.ErrorSummary);
            throw ToBillingException(ex);
        }
        catch (SubscriptionBillingException ex) when (ex.StatusCode == HttpStatusCode.ServiceUnavailable && ex.InnerException != null)
        {
            existing = await FindExistingSubscriptionAsync(maxioCustomer.Id, plan.Handle, cancellationToken);
            if (existing != null)
            {
                return existing;
            }

            throw;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Maxio subscription creation did not return a response.");
            existing = await FindExistingSubscriptionAsync(maxioCustomer.Id, plan.Handle, cancellationToken);
            if (existing != null)
            {
                return existing;
            }

            throw new SubscriptionBillingException(HttpStatusCode.ServiceUnavailable, "Maxio billing is temporarily unavailable.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Maxio subscription creation timed out.");
            existing = await FindExistingSubscriptionAsync(maxioCustomer.Id, plan.Handle, cancellationToken);
            if (existing != null)
            {
                return existing;
            }

            throw new SubscriptionBillingException(HttpStatusCode.ServiceUnavailable, "Maxio billing is temporarily unavailable.", ex);
        }

        if (response?.Subscription == null)
        {
            throw new SubscriptionBillingException(HttpStatusCode.BadGateway, "Maxio returned an incomplete subscription response.");
        }

        var created = ToSnapshot(response.Subscription);
        try
        {
            var confirmed = (await GetCustomerSubscriptionsAsync(maxioCustomer.Id, cancellationToken))
                .FirstOrDefault(subscription => subscription.Id == created.Id);
            return confirmed ?? created;
        }
        catch (Exception ex) when (ex is SubscriptionBillingException || ex is HttpRequestException || ex is JsonException)
        {
            _logger.LogDebug(ex, "Maxio created subscription {SubscriptionId}, but a follow-up read failed.", created.Id);
            return created;
        }
    }

    public async Task<IReadOnlyList<SubscriptionSnapshot>> GetSubscriptionsAsync(
        SubscriptionCustomer customer,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var maxioCustomer = await FindCustomerByReferenceAsync(customer.Reference, cancellationToken);
        if (maxioCustomer == null)
        {
            return Array.Empty<SubscriptionSnapshot>();
        }

        return await GetCustomerSubscriptionsAsync(maxioCustomer.Id, cancellationToken);
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(SubscriptionCustomer customer, CancellationToken cancellationToken)
    {
        var existing = await FindCustomerByReferenceAsync(customer.Reference, cancellationToken);
        if (existing != null)
        {
            return existing;
        }

        var request = new CreateCustomerRequest
        {
            Customer = new CreateCustomer
            {
                FirstName = customer.FirstName,
                LastName = customer.LastName,
                Email = customer.Email,
                Reference = customer.Reference
            },
            UniquenessToken = Guid.NewGuid().ToString("D")
        };

        try
        {
            var response = await SendAsync<CustomerResponse>(HttpMethod.Post, "customers.json", request, cancellationToken);
            if (response?.Customer == null)
            {
                throw new SubscriptionBillingException(HttpStatusCode.BadGateway, "Maxio returned an incomplete customer response.");
            }

            return response.Customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict || ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Customer reference is unique in Maxio; on a parallel signup the winner's
            // customer is fetched instead of creating a second one.
            existing = await FindCustomerByReferenceAsync(customer.Reference, cancellationToken);
            if (existing != null)
            {
                return existing;
            }

            throw ToBillingException(ex);
        }
        catch (MaxioApiException ex)
        {
            _logger.LogWarning("Maxio rejected customer creation with HTTP status {StatusCode}.", (int)ex.StatusCode);
            throw ToBillingException(ex);
        }
    }

    private async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        try
        {
            var response = await SendAsync<CustomerResponse>(HttpMethod.Get, path, null, cancellationToken);
            return response?.Customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (MaxioApiException ex)
        {
            _logger.LogWarning("Maxio customer lookup failed with HTTP status {StatusCode}.", (int)ex.StatusCode);
            throw ToBillingException(ex);
        }
    }

    private async Task<SubscriptionSnapshot?> FindExistingSubscriptionAsync(long customerId, string planHandle, CancellationToken cancellationToken)
    {
        var subscriptions = await GetCustomerSubscriptionsAsync(customerId, cancellationToken);
        return subscriptions
            .Where(subscription => string.Equals(subscription.PlanHandle, planHandle, StringComparison.Ordinal)
                && ExistingSubscriptionStates.Contains(subscription.State))
            .OrderByDescending(subscription => subscription.Id)
            .FirstOrDefault();
    }

    private async Task<IReadOnlyList<SubscriptionSnapshot>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var response = await SendAsync<List<SubscriptionResponse>>(
            HttpMethod.Get,
            $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json",
            null,
            cancellationToken);

        return (response ?? new List<SubscriptionResponse>())
            .Where(item => item.Subscription != null)
            .Select(item => ToSnapshot(item.Subscription!))
            .ToArray();
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new SubscriptionBillingException(HttpStatusCode.ServiceUnavailable, "Maxio billing is temporarily unavailable.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SubscriptionBillingException(HttpStatusCode.ServiceUnavailable, "Maxio billing is temporarily unavailable.", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                throw new MaxioApiException(response.StatusCode, GetErrorSummary(errorBody));
            }

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
        }
    }

    private void EnsureConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey)
            || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle)
            || _httpClient.BaseAddress == null)
        {
            throw new SubscriptionBillingException(HttpStatusCode.ServiceUnavailable, "Maxio billing is not configured.");
        }
    }

    private static SubscriptionPlan ToPlan(MaxioProduct product) => new()
    {
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit ?? string.Empty,
        PricePointHandle = product.ProductPricePointHandle,
        RequiresPaymentMethod = product.RequireCreditCard
    };

    private static SubscriptionSnapshot ToSnapshot(MaxioSubscription subscription)
    {
        var nextBilling = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt;
        return new SubscriptionSnapshot
        {
            Id = subscription.Id,
            PlanHandle = subscription.Product?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? "Subscription",
            PriceInCents = subscription.ProductPriceInCents,
            Currency = subscription.Currency,
            State = subscription.State ?? string.Empty,
            NextBillingDate = nextBilling
        };
    }

    private static SubscriptionBillingException ToBillingException(MaxioApiException exception)
    {
        var statusCode = exception.StatusCode == HttpStatusCode.NotFound
            ? HttpStatusCode.BadGateway
            : exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? HttpStatusCode.BadGateway
                : exception.StatusCode == HttpStatusCode.UnprocessableEntity
                    ? HttpStatusCode.UnprocessableEntity
                    : HttpStatusCode.BadGateway;

        return new SubscriptionBillingException(statusCode, "Maxio could not complete the billing request.");
    }

    private static string CreateUniquenessToken(string customerReference, string planHandle)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"eshop-subscription\n{customerReference}\n{planHandle}"));
        return Convert.ToHexString(bytes);
    }

    private static string GetErrorSummary(string errorBody)
    {
        try
        {
            using var document = JsonDocument.Parse(errorBody);
            if (!document.RootElement.TryGetProperty("errors", out var errors))
            {
                return "Maxio returned validation errors.";
            }

            var details = new List<string>();
            if (errors.ValueKind == JsonValueKind.Array)
            {
                details.AddRange(errors.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString() ?? string.Empty));
            }
            else if (errors.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in errors.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Array)
                    {
                        details.AddRange(property.Value.EnumerateArray()
                            .Where(item => item.ValueKind == JsonValueKind.String)
                            .Select(item => item.GetString() ?? string.Empty));
                    }
                    else if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        details.Add(property.Value.GetString() ?? string.Empty);
                    }
                }
            }

            var summary = string.Join("; ", details.Where(detail => !string.IsNullOrWhiteSpace(detail)));
            return string.IsNullOrWhiteSpace(summary) ? "Maxio returned validation errors." : summary[..Math.Min(summary.Length, 500)];
        }
        catch (JsonException)
        {
            return "Maxio returned an unreadable error response.";
        }
    }

    private sealed class MaxioApiException : Exception
    {
        public MaxioApiException(HttpStatusCode statusCode, string errorSummary)
        {
            StatusCode = statusCode;
            ErrorSummary = errorSummary;
        }

        public HttpStatusCode StatusCode { get; }
        public string ErrorSummary { get; }
    }

    private sealed class ProductResponse
    {
        public MaxioProduct? Product { get; set; }
    }

    private sealed class MaxioProduct
    {
        public string? Handle { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        public long PriceInCents { get; set; }
        public int Interval { get; set; }
        public string? IntervalUnit { get; set; }
        public string? ArchivedAt { get; set; }
        public string? ProductPricePointHandle { get; set; }
        public bool RequireCreditCard { get; set; }
    }

    private sealed class CustomerResponse
    {
        public MaxioCustomer? Customer { get; set; }
    }

    private sealed class MaxioCustomer
    {
        public long Id { get; set; }
    }

    private sealed class CreateCustomerRequest
    {
        public CreateCustomer Customer { get; set; } = new();
        public string UniquenessToken { get; set; } = string.Empty;
    }

    private sealed class CreateCustomer
    {
        public string FirstName { get; set; } = string.Empty;
        public string LastName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Reference { get; set; } = string.Empty;
    }

    private sealed class CreateSubscriptionRequest
    {
        public CreateSubscription Subscription { get; set; } = new();
        public string UniquenessToken { get; set; } = string.Empty;
    }

    private sealed class CreateSubscription
    {
        public long CustomerId { get; set; }
        public string ProductHandle { get; set; } = string.Empty;
        public string PaymentCollectionMethod { get; set; } = string.Empty;
    }

    private sealed class SubscriptionResponse
    {
        public MaxioSubscription? Subscription { get; set; }
    }

    private sealed class MaxioSubscription
    {
        public long Id { get; set; }
        public string? State { get; set; }
        public long ProductPriceInCents { get; set; }
        public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
        public DateTimeOffset? NextAssessmentAt { get; set; }
        public string? Currency { get; set; }
        public MaxioSubscriptionProduct? Product { get; set; }
    }

    private sealed class MaxioSubscriptionProduct
    {
        public string? Handle { get; set; }
        public string? Name { get; set; }
    }
}
