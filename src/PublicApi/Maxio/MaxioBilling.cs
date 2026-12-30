using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioBilling(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioBilling> logger)
{
    private const int PageSize = 200;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = await ListEligibleProductsAsync(cancellationToken);
        var site = await ReadSiteAsync(cancellationToken);
        return products.Select(product => ToPlan(product, site.Currency)).ToArray();
    }

    public async Task<SubscriptionDetails?> SubscribeAsync(
        ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = GetCustomerReference(user.Id);
        var reference = "eshoponweb-subscription-" + ReferenceHash(user.Id, options.Value.ProductFamilyHandle, planHandle);
        var existing = await FindSubscriptionAsync(reference, cancellationToken);
        if (existing is not null)
            return await ConfirmSignupAsync(existing, customerReference, reference, cancellationToken);

        var products = await ListEligibleProductsAsync(cancellationToken);
        var product = products.FirstOrDefault(product => product.Handle == planHandle);
        if (product is null)
            return null;

        var site = await ReadSiteAsync(cancellationToken);
        var customer = await EnsureCustomerAsync(user, customerReference, cancellationToken);
        var body = new
        {
            Subscription = new
            {
                CustomerId = customer.Id,
                ProductHandle = product.Handle,
                Reference = reference,
                PaymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
            }
        };

        var created = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", cancellationToken,
            JsonContent.Create(body, options: JsonOptions), HttpStatusCode.UnprocessableEntity);

        // Maxio rejects duplicate references. A concurrent request may have completed first.
        var subscription = created?.Subscription ?? await FindSubscriptionAsync(reference, cancellationToken);
        if (subscription is null)
            throw MaxioException.SubscriptionRejected();

        return await ConfirmSignupAsync(subscription, customerReference, reference, cancellationToken);
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(GetCustomerReference(userId), cancellationToken);
        if (customer is null)
            return Array.Empty<SubscriptionDetails>();

        var path = FormattableString.Invariant($"customers/{customer.Id}/subscriptions.json");
        var subscriptions = await GetAsync<MaxioSubscriptionResponse[]>(path, cancellationToken);
        return subscriptions.Select(response => ToDetails(response.Subscription)).ToArray();
    }

    private async Task<List<MaxioProduct>> ListEligibleProductsAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString(options.Value.ProductFamilyHandle!);
        var products = new List<MaxioProduct>();

        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}&include_archived=false");
            var results = await GetAsync<MaxioProductResponse[]>(path, cancellationToken);
            products.AddRange(results.Select(result => result.Product)
                .Where(product => product is { ArchivedAt: null, RequireCreditCard: false }));
            if (results.Length < PageSize)
                return products;
        }
    }

    private async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var response = await GetAsync<MaxioSiteResponse>("site.json", cancellationToken);
        if (response.Site is not { } site || string.IsNullOrWhiteSpace(site.Currency))
            throw MaxioException.UnexpectedResponse();

        return site;
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        var existing = await FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
            return existing;

        if (string.IsNullOrWhiteSpace(user.Email))
            throw MaxioException.EmailRequired();

        // Identity stores an email and username. Maxio also requires a first and last name.
        var body = new
        {
            Customer = new
            {
                FirstName = (user.UserName ?? user.Email).Split('@', 2)[0],
                LastName = "eShopOnWeb",
                user.Email,
                Reference = reference
            }
        };

        var created = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", cancellationToken,
            JsonContent.Create(body, options: JsonOptions), HttpStatusCode.UnprocessableEntity);

        var customer = created?.Customer ?? await FindCustomerAsync(reference, cancellationToken);
        return ConfirmCustomer(customer, reference);
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get, path, cancellationToken,
            expectedFailure: HttpStatusCode.NotFound);
        return result is null ? null : ConfirmCustomer(result.Customer, reference);
    }

    private async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get, path, cancellationToken,
            expectedFailure: HttpStatusCode.NotFound);
        return result?.Subscription;
    }

    private async Task<SubscriptionDetails> ConfirmSignupAsync(MaxioSubscription subscription,
        string customerReference, string reference, CancellationToken cancellationToken)
    {
        var details = ConfirmSubscription(subscription, customerReference, reference);
        // A reference lookup may see the record while Maxio is still creating the subscription.
        for (var delay = 250; details.State == "pending" && delay <= 2000; delay *= 2)
        {
            await Task.Delay(delay, cancellationToken);
            var current = await FindSubscriptionAsync(reference, cancellationToken) ?? throw MaxioException.Unavailable();
            details = ConfirmSubscription(current, customerReference, reference);
        }

        return details.State == "failed_to_create" ? throw MaxioException.SubscriptionRejected() : details;
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        await SendAsync<T>(HttpMethod.Get, path, cancellationToken) ?? throw MaxioException.UnexpectedResponse();

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, CancellationToken cancellationToken,
        HttpContent? content = null, HttpStatusCode? expectedFailure = null) where T : class
    {
        // Keep path prefixes from BaseUrl overrides, including overrides without a trailing slash.
        var baseAddress = http.BaseAddress!.AbsoluteUri;
        var separator = baseAddress.EndsWith('/') ? string.Empty : "/";
        var address = new Uri(baseAddress + separator + path);
        using var request = new HttpRequestMessage(method, address) { Content = content };
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode == expectedFailure)
                return null;

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Maxio returned HTTP {StatusCode} for a {Method} request.",
                    (int)response.StatusCode, method);
                throw response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    ? MaxioException.Unavailable()
                    : MaxioException.UnexpectedResponse();
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw MaxioException.UnexpectedResponse();
        }
        catch (JsonException)
        {
            logger.LogWarning("Maxio returned an unreadable JSON response.");
            throw MaxioException.UnexpectedResponse();
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("A connection to Maxio could not be completed.");
            throw MaxioException.Unavailable();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("A Maxio request timed out.");
            throw MaxioException.Unavailable();
        }
    }

    private static MaxioCustomer ConfirmCustomer(MaxioCustomer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer
            : throw MaxioException.UnexpectedResponse();

    private static SubscriptionDetails ConfirmSubscription(MaxioSubscription subscription, string customerReference, string reference)
    {
        if (subscription.Reference != reference)
            throw MaxioException.UnexpectedResponse();

        ConfirmCustomer(subscription.Customer, customerReference);
        return ToDetails(subscription);
    }

    private static SubscriptionPlan ToPlan(MaxioProduct product, string currency)
    {
        if (product.PriceInCents is not long price || product.Interval <= 0 ||
            string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw MaxioException.UnexpectedResponse();

        return new(product.Handle, product.Name, product.Description, price, currency, product.Interval, product.IntervalUnit);
    }

    private static SubscriptionDetails ToDetails(MaxioSubscription? subscription)
    {
        if (subscription is not { Id: > 0 } || string.IsNullOrWhiteSpace(subscription.State) ||
            string.IsNullOrWhiteSpace(subscription.Currency))
            throw MaxioException.UnexpectedResponse();

        return new(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.Product?.Interval,
            subscription.Product?.IntervalUnit, subscription.State, subscription.NextAssessmentAt);
    }

    private static string GetCustomerReference(string userId) => "eshoponweb-customer-" + ReferenceHash(userId);

    private static string ReferenceHash(params string?[] parts) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts))).ToLowerInvariant();
}
