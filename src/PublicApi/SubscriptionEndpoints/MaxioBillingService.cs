using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface IMaxioBillingService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<MySubscriptionDto>> GetMySubscriptionsAsync(ApplicationUser user, CancellationToken cancellationToken);
    Task<SubscribeResponse> SubscribeAsync(ApplicationUser user, string productHandle, CancellationToken cancellationToken);
}

public sealed class MaxioBillingService : IMaxioBillingService
{
    private const string HttpClientName = "Maxio";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingService> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _userLocks = new(StringComparer.Ordinal);

    public MaxioBillingService(
        IHttpClientFactory httpClientFactory,
        IOptions<MaxioOptions> options,
        ILogger<MaxioBillingService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        var familyHandle = Uri.EscapeDataString($"handle:{_options.ProductFamilyHandle}");
        var products = await GetAsync<List<MaxioProductEnvelope>>(
            $"product_families/{familyHandle}/products.json", cancellationToken);

        return products
            .Where(item => item.Product is { ArchivedAt: null, Handle: not null, Name: not null, PriceInCents: not null })
            .Select(item => new SubscriptionPlanDto
            {
                ProductHandle = item.Product!.Handle!,
                Name = item.Product.Name!,
                PriceInCents = item.Product.PriceInCents!.Value,
                Currency = site.Currency,
                BillingInterval = item.Product.Interval,
                BillingIntervalUnit = item.Product.IntervalUnit
            })
            .OrderBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<IReadOnlyList<MySubscriptionDto>> GetMySubscriptionsAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(user.Id, cancellationToken);
        if (customer?.Id is not long customerId)
        {
            return Array.Empty<MySubscriptionDto>();
        }

        var subscriptions = await GetAsync<List<MaxioSubscriptionEnvelope>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken);
        var site = await GetSiteAsync(cancellationToken);

        return subscriptions
            .Where(item => item.Subscription is not null)
            .Select(item => MaxioContractProjection.ToDto(item.Subscription!, site.Currency))
            .OrderByDescending(item => item.SubscriptionId)
            .ToArray();
    }

    public async Task<SubscribeResponse> SubscribeAsync(ApplicationUser user, string productHandle, CancellationToken cancellationToken)
    {
        var userLock = _userLocks.GetOrAdd(user.Id, _ => new SemaphoreSlim(1, 1));
        await userLock.WaitAsync(cancellationToken);
        try
        {
            var plans = await GetPlansAsync(cancellationToken);
            var plan = plans.SingleOrDefault(item => string.Equals(item.ProductHandle, productHandle, StringComparison.Ordinal));
            if (plan is null)
            {
                throw new ArgumentException("The selected product is not an available plan.", nameof(productHandle));
            }

            var customer = await EnsureCustomerAsync(user, cancellationToken);
            var customerId = customer.Id ?? throw new InvalidOperationException("Maxio customer response did not include an ID.");
            var site = await GetSiteAsync(cancellationToken);
            var reference = BuildSubscriptionReference(user.Id, plan.ProductHandle);

            var existingSubscriptions = await ListCustomerSubscriptionsAsync(customerId, cancellationToken);
            var existing = existingSubscriptions
                .Select(item => item.Subscription)
                .FirstOrDefault(item => item is not null && string.Equals(item.Reference, reference, StringComparison.Ordinal));
            if (existing is not null)
            {
                return new SubscribeResponse { Created = false, Subscription = MaxioContractProjection.ToDto(existing, site.Currency) };
            }

            var request = new MaxioCreateSubscriptionRequest
            {
                Subscription = new MaxioCreateSubscription
                {
                    ProductHandle = plan.ProductHandle,
                    CustomerId = customerId,
                    Reference = reference,
                    PaymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
                }
            };

            try
            {
                var created = await SendAsync<MaxioSubscriptionEnvelope>(
                    HttpMethod.Post,
                    "subscriptions.json",
                    request,
                    cancellationToken);

                if (created.Subscription is null)
                {
                    throw new InvalidOperationException("Maxio subscription response did not include a subscription.");
                }

                return new SubscribeResponse { Created = true, Subscription = MaxioContractProjection.ToDto(created.Subscription, site.Currency) };
            }
            catch (MaxioApiError ex) when (ex.StatusCode == (int)HttpStatusCode.UnprocessableEntity)
            {
                // A retry after a concurrent request may find the subscription created by that request.
                var afterConflict = await ListCustomerSubscriptionsAsync(customerId, cancellationToken);
                var matching = afterConflict
                    .Select(item => item.Subscription)
                    .FirstOrDefault(item => item is not null && string.Equals(item.Reference, reference, StringComparison.Ordinal));
                if (matching is not null)
                {
                    return new SubscribeResponse { Created = false, Subscription = MaxioContractProjection.ToDto(matching, site.Currency) };
                }

                throw;
            }
        }
        finally
        {
            userLock.Release();
        }
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var existing = await FindCustomerAsync(user.Id, cancellationToken);
        if (existing?.Id is not null)
        {
            return existing;
        }

        var email = user.Email ?? user.UserName;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new InvalidOperationException("The authenticated eShop user does not have an email address.");
        }

        var name = email.Split('@', 2)[0];
        if (string.IsNullOrWhiteSpace(name))
        {
            name = "Shopper";
        }

        var request = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomer
            {
                FirstName = name,
                LastName = "Shopper",
                Email = email,
                Reference = user.Id
            }
        };

        try
        {
            var response = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json", request, cancellationToken);
            return response.Customer ?? throw new InvalidOperationException("Maxio customer response did not include a customer.");
        }
        catch (MaxioApiError ex) when (ex.StatusCode == (int)HttpStatusCode.UnprocessableEntity)
        {
            // The contract guarantees customer reference uniqueness. Resolve the winner of a create race.
            var racedCustomer = await FindCustomerAsync(user.Id, cancellationToken);
            if (racedCustomer?.Id is not null)
            {
                return racedCustomer;
            }

            throw;
        }
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var encodedReference = Uri.EscapeDataString(reference);
        var customers = await GetAsync<List<MaxioCustomerEnvelope>>(
            $"customers.json?q={encodedReference}&page=1&per_page=200", cancellationToken);

        return customers
            .Select(item => item.Customer)
            .FirstOrDefault(item => item is not null && string.Equals(item.Reference, reference, StringComparison.Ordinal));
    }

    private Task<List<MaxioSubscriptionEnvelope>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
        GetAsync<List<MaxioSubscriptionEnvelope>>($"customers/{customerId}/subscriptions.json", cancellationToken);

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var response = await GetAsync<MaxioSiteEnvelope>("site.json", cancellationToken);
        return response.Site ?? throw new InvalidOperationException("Maxio site response did not include site details.");
    }

    private async Task<T> GetAsync<T>(string relativeUri, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, relativeUri);
        return await SendAsync<T>(request, cancellationToken);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string relativeUri, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, relativeUri);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        return await SendAsync<T>(request, cancellationToken);
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await _httpClientFactory.CreateClient(HttpClientName)
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            IReadOnlyList<string>? errors = null;
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                try
                {
                    var errorResponse = await response.Content.ReadFromJsonAsync<MaxioErrorListResponse>(JsonOptions, cancellationToken);
                    errors = errorResponse?.Errors;
                }
                catch (JsonException)
                {
                    // Other Maxio endpoints use their own error schemas; retain the status without logging a raw body.
                }
            }

            _logger.LogWarning(
                "Maxio {Method} request to {Path} returned HTTP {StatusCode}. Errors: {Errors}",
                request.Method,
                request.RequestUri?.AbsolutePath,
                (int)response.StatusCode,
                errors is { Count: > 0 } ? string.Join("; ", errors) : "(none)");
            throw new MaxioApiError((int)response.StatusCode, errors);
        }

        var result = await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
        return result ?? throw new InvalidOperationException("Maxio returned an empty response body.");
    }

    private static string BuildSubscriptionReference(string userId, string productHandle)
    {
        var input = Encoding.UTF8.GetBytes($"{userId}:{productHandle}");
        var digest = SHA256.HashData(input);
        return $"eshop-{Convert.ToHexString(digest).ToLowerInvariant()}";
    }

    public static void ConfigureHttpClient(IServiceProvider serviceProvider, HttpClient client)
    {
        var options = serviceProvider.GetRequiredService<IOptions<MaxioOptions>>().Value;
        var baseUrl = options.GetBaseUrl();
        client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        client.Timeout = TimeSpan.FromSeconds(30);

        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:x"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }
}
