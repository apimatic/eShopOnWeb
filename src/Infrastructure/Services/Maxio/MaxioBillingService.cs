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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

public class MaxioBillingService : ISubscriptionService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly SemaphoreSlim ApiConcurrency = new(4, 4);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new(StringComparer.Ordinal);

    private readonly HttpClient _httpClient;
    private readonly IRepository<BillingCustomer> _customerRepository;
    private readonly IAppLogger<MaxioBillingService> _logger;
    private readonly Uri _baseUri;
    private readonly string _apiKey;
    private readonly string _productFamilyHandle;

    public MaxioBillingService(
        HttpClient httpClient,
        IOptions<MaxioOptions> options,
        IRepository<BillingCustomer> customerRepository,
        IAppLogger<MaxioBillingService> logger)
    {
        var maxioOptions = options.Value;

        if (string.IsNullOrWhiteSpace(maxioOptions.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured.");
        }

        if (string.IsNullOrWhiteSpace(maxioOptions.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var baseUrl = string.IsNullOrWhiteSpace(maxioOptions.BaseUrl)
            ? BuildBaseUrlFromSubdomain(maxioOptions.Subdomain)
            : maxioOptions.BaseUrl.Trim();

        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("Maxio:BaseUrl or Maxio:Subdomain does not resolve to a valid HTTP(S) base address.");
        }

        _httpClient = httpClient;
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        _baseUri = baseUri;
        _apiKey = maxioOptions.ApiKey;
        _productFamilyHandle = maxioOptions.ProductFamilyHandle.Trim();
        _customerRepository = customerRepository;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var relativePath = $"product_families/handle:{Uri.EscapeDataString(_productFamilyHandle)}/products.json?per_page=200";
        var raw = await SendRawAsync(HttpMethod.Get, relativePath, null, false, cancellationToken);
        var products = ParseList<MaxioProduct>(raw, "product");

        return products
            .Where(product => product.ArchivedAt == null && !string.IsNullOrWhiteSpace(product.Handle))
            .Select(MapPlan)
            .ToList();
    }

    public async Task<SubscriptionEnrollmentResult> SubscribeAsync(
        string userId,
        string email,
        string userName,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioApiException(400, "A plan handle is required.");
        }

        var normalizedPlanHandle = planHandle.Trim();
        var userLock = UserLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await userLock.WaitAsync(cancellationToken);
        try
        {
            var product = await GetProductByHandleAsync(normalizedPlanHandle, cancellationToken);
            if (product is null)
            {
                throw new MaxioApiException(404, $"Subscription plan '{normalizedPlanHandle}' was not found.");
            }

            var productFamilyHandle = product.ProductFamily?.Handle;
            if (!string.Equals(productFamilyHandle, _productFamilyHandle, StringComparison.OrdinalIgnoreCase))
            {
                throw new MaxioApiException(400, $"Subscription plan '{normalizedPlanHandle}' is not part of the configured product family.");
            }

            var customer = await EnsureCustomerAsync(userId, email, userName, cancellationToken);
            var existingSubscriptions = await GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var existing = existingSubscriptions.FirstOrDefault(subscription =>
                IsLiveState(subscription.State) &&
                string.Equals(subscription.Product?.Handle, product.Handle, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                return new SubscriptionEnrollmentResult(MapSubscription(existing, customer), true);
            }

            var subscriptionBody = new Dictionary<string, object?>
            {
                ["product_handle"] = product.Handle ?? normalizedPlanHandle,
                ["customer_id"] = customer.Id
            };

            if (!product.RequireCreditCard)
            {
                subscriptionBody["payment_collection_method"] = await GetPaymentCollectionMethodAsync(cancellationToken);
            }

            var body = new Dictionary<string, object?>
            {
                ["subscription"] = subscriptionBody
            };

            var raw = await SendRawAsync(HttpMethod.Post, "subscriptions.json", body, false, cancellationToken);
            var created = ParseSingle<MaxioSubscription>(raw, "subscription")
                ?? throw new MaxioApiException(502, "Maxio did not return the created subscription.");

            if (created.Product is null)
            {
                var refreshedRaw = await SendRawAsync(HttpMethod.Get, $"subscriptions/{created.Id}.json", null, true, cancellationToken);
                var refreshed = ParseSingle<MaxioSubscription>(refreshedRaw, "subscription");
                if (refreshed is not null)
                {
                    created = refreshed;
                }
            }

            return new SubscriptionEnrollmentResult(MapSubscription(created, customer), false);
        }
        finally
        {
            userLock.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken = default)
    {
        var customer = await FindCustomerByReferenceAsync(userId, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionInfo>();
        }

        await UpsertLocalMappingAsync(userId, customer.Id, customer.Reference, cancellationToken);
        var subscriptions = await GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt)
            .Select(subscription => MapSubscription(subscription, customer))
            .ToList();
    }

    private static string BuildBaseUrlFromSubdomain(string subdomain)
    {
        if (string.IsNullOrWhiteSpace(subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain is not configured and Maxio:BaseUrl is not set.");
        }

        return $"https://{subdomain.Trim()}.chargify.com";
    }

    private async Task<MaxioProduct?> GetProductByHandleAsync(string handle, CancellationToken cancellationToken)
    {
        var raw = await SendRawAsync(
            HttpMethod.Get,
            $"products/handle/{Uri.EscapeDataString(handle)}.json",
            null,
            true,
            cancellationToken);
        return ParseSingle<MaxioProduct>(raw, "product");
    }

    private async Task<string> GetPaymentCollectionMethodAsync(CancellationToken cancellationToken)
    {
        var raw = await SendRawAsync(HttpMethod.Get, "site.json", null, false, cancellationToken);
        var site = ParseSingle<MaxioSite>(raw, "site");
        return site?.RelationshipInvoicingEnabled == true ? "remittance" : "invoice";
    }

    private async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var raw = await SendRawAsync(
            HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null,
            true,
            cancellationToken);
        return ParseSingle<MaxioCustomer>(raw, "customer");
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        string userId,
        string email,
        string userName,
        CancellationToken cancellationToken)
    {
        var existing = await FindCustomerByReferenceAsync(userId, cancellationToken);
        if (existing is not null)
        {
            await UpsertLocalMappingAsync(userId, existing.Id, existing.Reference, cancellationToken);
            return existing;
        }

        var customerEmail = !string.IsNullOrWhiteSpace(email)
            ? email
            : (!string.IsNullOrWhiteSpace(userName) ? userName : $"{userId}@users.eshop.local");

        var body = new
        {
            customer = new
            {
                first_name = "eShop",
                last_name = "Customer",
                email = customerEmail,
                reference = userId
            }
        };

        try
        {
            var raw = await SendRawAsync(HttpMethod.Post, "customers.json", body, false, cancellationToken);
            var created = ParseSingle<MaxioCustomer>(raw, "customer")
                ?? throw new MaxioApiException(502, "Maxio did not return the created customer.");

            await UpsertLocalMappingAsync(userId, created.Id, created.Reference, cancellationToken);
            return created;
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 422)
        {
            var raced = await FindCustomerByReferenceAsync(userId, cancellationToken);
            if (raced is not null)
            {
                await UpsertLocalMappingAsync(userId, raced.Id, raced.Reference, cancellationToken);
                return raced;
            }

            throw;
        }
    }

    private async Task<List<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var raw = await SendRawAsync(
            HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json?per_page=200",
            null,
            false,
            cancellationToken);
        return ParseList<MaxioSubscription>(raw, "subscription");
    }

    private async Task UpsertLocalMappingAsync(
        string userId,
        long maxioCustomerId,
        string? maxioReference,
        CancellationToken cancellationToken)
    {
        try
        {
            var existing = await _customerRepository.FirstOrDefaultAsync(
                new BillingCustomerByUserIdSpecification(userId),
                cancellationToken);

            if (existing is null)
            {
                await _customerRepository.AddAsync(
                    new BillingCustomer(userId, maxioCustomerId, maxioReference),
                    cancellationToken);
            }
            else if (existing.MaxioCustomerId != maxioCustomerId ||
                     !string.Equals(existing.MaxioReference, maxioReference, StringComparison.Ordinal))
            {
                existing.UpdateMaxioCustomer(maxioCustomerId, maxioReference);
                await _customerRepository.UpdateAsync(existing, cancellationToken);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                "Unable to persist Maxio customer mapping for user {UserId}: {Message}",
                userId,
                exception.Message);
        }
    }

    private async Task<string?> SendRawAsync(
        HttpMethod method,
        string relativePath,
        object? body,
        bool allowNotFound,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, new Uri(_baseUri, relativePath));
            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_apiKey}:X"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (body is not null)
            {
                var json = JsonSerializer.Serialize(body);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            HttpResponseMessage response;
            await ApiConcurrency.WaitAsync(cancellationToken);
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            finally
            {
                ApiConcurrency.Release();
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 2)
                {
                    var delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(Math.Pow(2, attempt + 1));
                    if (delay > TimeSpan.FromSeconds(10))
                    {
                        delay = TimeSpan.FromSeconds(10);
                    }

                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                var content = await response.Content.ReadAsStringAsync(cancellationToken);

                if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw CreateException(response.StatusCode, content);
                }

                return content;
            }
        }
    }

    private static MaxioApiException CreateException(HttpStatusCode statusCode, string content)
    {
        var errors = new List<string>();

        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                if (errorsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in errorsElement.EnumerateArray())
                    {
                        errors.Add(item.ValueKind == JsonValueKind.String ? item.GetString() ?? string.Empty : item.ToString());
                    }
                }
                else if (errorsElement.ValueKind == JsonValueKind.String)
                {
                    errors.Add(errorsElement.GetString() ?? string.Empty);
                }
                else if (errorsElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in errorsElement.EnumerateObject())
                    {
                        errors.Add($"{property.Name}: {property.Value}");
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        var message = errors.Count > 0
            ? string.Join("; ", errors.Where(error => !string.IsNullOrWhiteSpace(error)))
            : $"Maxio API request failed with status {(int)statusCode}.";

        if (string.IsNullOrWhiteSpace(message))
        {
            message = $"Maxio API request failed with status {(int)statusCode}.";
        }

        return new MaxioApiException((int)statusCode, message, errors);
    }

    private static List<T> ParseList<T>(string? raw, string wrapperProperty)
    {
        var results = new List<T>();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return results;
        }

        using var document = JsonDocument.Parse(raw);
        var root = document.RootElement;

        JsonElement items;
        if (root.ValueKind == JsonValueKind.Array)
        {
            items = root;
        }
        else if (root.ValueKind == JsonValueKind.Object &&
                 root.TryGetProperty("items", out var itemsProperty) &&
                 itemsProperty.ValueKind == JsonValueKind.Array)
        {
            items = itemsProperty;
        }
        else
        {
            return results;
        }

        foreach (var item in items.EnumerateArray())
        {
            var target = item;
            if (item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty(wrapperProperty, out var wrapped) &&
                wrapped.ValueKind == JsonValueKind.Object)
            {
                target = wrapped;
            }

            var value = target.Deserialize<T>(JsonOptions);
            if (value is not null)
            {
                results.Add(value);
            }
        }

        return results;
    }

    private static T? ParseSingle<T>(string? raw, string wrapperProperty)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return default;
        }

        using var document = JsonDocument.Parse(raw);
        var target = document.RootElement;

        if (target.ValueKind == JsonValueKind.Object &&
            target.TryGetProperty(wrapperProperty, out var wrapped) &&
            wrapped.ValueKind == JsonValueKind.Object)
        {
            target = wrapped;
        }

        return target.Deserialize<T>(JsonOptions);
    }

    private SubscriptionPlan MapPlan(MaxioProduct product)
    {
        return new SubscriptionPlan
        {
            Id = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? string.Empty,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Price = product.PriceInCents / 100m,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit ?? string.Empty,
            RequireCreditCard = product.RequireCreditCard,
            Taxable = product.Taxable,
            ProductFamilyHandle = product.ProductFamily?.Handle ?? _productFamilyHandle
        };
    }

    private static SubscriptionInfo MapSubscription(MaxioSubscription subscription, MaxioCustomer? fallbackCustomer = null)
    {
        var product = subscription.Product;
        var customer = subscription.Customer ?? fallbackCustomer;
        var priceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0;
        var nextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt;

        return new SubscriptionInfo
        {
            Id = subscription.Id,
            State = subscription.State ?? string.Empty,
            ProductId = product?.Id ?? 0,
            PlanHandle = product?.Handle ?? string.Empty,
            PlanName = product?.Name ?? string.Empty,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Interval = product?.Interval ?? 0,
            IntervalUnit = product?.IntervalUnit ?? string.Empty,
            NextBillingDate = nextBillingDate,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            CustomerId = customer?.Id ?? 0,
            CustomerReference = customer?.Reference
        };
    }

    private static bool IsLiveState(string? state)
    {
        return !string.Equals(state, "canceled", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(state, "expired", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(state, "failed_to_create", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(state, "trial_ended", StringComparison.OrdinalIgnoreCase);
    }
}
