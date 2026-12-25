using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBillingService(HttpClient client, IOptions<MaxioOptions> options)
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly MaxioOptions _options = options.Value;

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await ReadSiteAsync(cancellationToken);
        var plans = new List<SubscriptionPlan>();
        await foreach (var product in ListProductsAsync(cancellationToken))
        {
            plans.Add(new SubscriptionPlan(product.Handle!, product.Name!, product.PriceInCents!.Value,
                site.Currency, product.Interval!.Value, product.IntervalUnit!));
        }
        return plans;
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string? email, string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = Reference("eshop-c-", userId);
        var subscriptionReference = Reference("eshop-s-", $"{customerReference}:{planHandle}");
        var existing = await FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            return new Enrollment(ConfirmEnrollment(existing, customerReference, subscriptionReference), Created: false);
        }

        var available = false;
        await foreach (var product in ListProductsAsync(cancellationToken))
        {
            if (product.Handle == planHandle)
            {
                available = true;
                break;
            }
        }
        if (!available) throw new BillingException(BillingFailure.PlanUnavailable);

        var site = await ReadSiteAsync(cancellationToken);
        var collectionMethod = site.RelationshipInvoicingEnabled == true ? "remittance" : "invoice";
        var customer = await FindCustomerAsync(customerReference, cancellationToken)
            ?? await CreateCustomerAsync(customerReference, email, cancellationToken);
        var request = new MaxioCreateSubscriptionRequest(new MaxioCreateSubscription(customer.Id, planHandle,
            subscriptionReference, collectionMethod));

        try
        {
            var response = await SendAsync<MaxioSubscriptionResponse>("subscriptions.json", cancellationToken, request);
            return new Enrollment(ConfirmEnrollment(response?.Subscription, customerReference, subscriptionReference), Created: true);
        }
        catch (BillingException ex) when (IsCreateRejection(ex))
        {
            // Maxio enforces unique references. Another request may have enrolled the shopper
            // after our initial lookup. Check the reference rather than parsing Maxio error text.
            existing = await FindSubscriptionAsync(subscriptionReference, cancellationToken);
            if (existing is null) throw new BillingException(BillingFailure.EnrollmentRejected, ex.UpstreamStatus);
            return new Enrollment(ConfirmEnrollment(existing, customerReference, subscriptionReference), Created: false);
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(Reference("eshop-c-", userId), cancellationToken);
        if (customer is null) return Array.Empty<BillingSubscription>();

        var subscriptions = await SendAsync<MaxioSubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", cancellationToken);
        return subscriptions!.Select(item =>
        {
            if (item?.Subscription?.Customer?.Id != customer.Id) throw new BillingException(BillingFailure.Upstream);
            return ToSubscription(item!.Subscription);
        }).ToArray();
    }

    private async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSiteResponse>("site.json", cancellationToken);
        if (response?.Site is not { } site || string.IsNullOrWhiteSpace(site.Currency))
        {
            throw new BillingException(BillingFailure.Upstream);
        }
        return site;
    }

    private async IAsyncEnumerable<MaxioProduct> ListProductsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        _options.GetBaseAddress(); // Validate settings before using the configured handle.
        var familyHandle = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{familyHandle}/products.json?page={page}&per_page={PageSize}&include_archived=false";
            var products = await SendAsync<MaxioProductResponse[]>(path, cancellationToken);
            foreach (var entry in products!)
            {
                if (entry?.Product is not { } p) throw new BillingException(BillingFailure.Upstream);
                if (p.ArchivedAt is not null || p.RequireCreditCard != false || string.IsNullOrEmpty(p.Handle)) continue;
                if (string.IsNullOrWhiteSpace(p.Name) || p.PriceInCents is null or < 0 ||
                    p.Interval is null or <= 0 || string.IsNullOrWhiteSpace(p.IntervalUnit))
                {
                    throw new BillingException(BillingFailure.Upstream);
                }
                yield return p;
            }
            if (products!.Length < PageSize) yield break;
        }
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>($"customers/lookup.json?reference={reference}",
            cancellationToken, allowNotFound: true);
        return response is null ? null : ConfirmCustomer(response.Customer, reference);
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(string reference, string? email, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(email)) throw new BillingException(BillingFailure.EmailRequired);
        // ASP.NET Identity has no first/last name in this app. Do not infer a legal name from email.
        var request = new MaxioCreateCustomerRequest(new MaxioCreateCustomer("eShop", "Shopper", email, reference));
        try
        {
            var response = await SendAsync<MaxioCustomerResponse>("customers.json", cancellationToken, request);
            return ConfirmCustomer(response?.Customer, reference);
        }
        catch (BillingException ex) when (IsCreateRejection(ex))
        {
            var existing = await FindCustomerAsync(reference, cancellationToken);
            if (existing is null) throw;
            return existing;
        }
    }

    private async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>($"subscriptions/lookup.json?reference={reference}",
            cancellationToken, allowNotFound: true);
        return response is null ? null : response.Subscription ?? throw new BillingException(BillingFailure.Upstream);
    }

    private async Task<T?> SendAsync<T>(string path, CancellationToken cancellationToken, object? body = null,
        bool allowNotFound = false) where T : class
    {
        var baseAddress = _options.GetBaseAddress().AbsoluteUri;
        var address = new Uri($"{baseAddress.TrimEnd('/')}/{path}");
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x")));
        request.Headers.Accept.ParseAdd("application/json");
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                var failure = response.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingFailure.Unavailable,
                    HttpStatusCode.GatewayTimeout => BillingFailure.Timeout,
                    _ => BillingFailure.Upstream
                };
                throw new BillingException(failure, response.StatusCode);
            }
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw new BillingException(BillingFailure.Upstream);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or System.IO.IOException)
        {
            throw new BillingException(BillingFailure.Upstream);
        }
    }

    private static bool IsCreateRejection(BillingException ex) =>
        ex.UpstreamStatus is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict;

    private static MaxioCustomer ConfirmCustomer(MaxioCustomer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new BillingException(BillingFailure.Upstream);

    private static BillingSubscription ConfirmEnrollment(MaxioSubscription? subscription, string customerReference, string reference)
    {
        if (subscription?.Reference != reference || subscription.Customer?.Reference != customerReference)
        {
            throw new BillingException(BillingFailure.Upstream);
        }
        return ToSubscription(subscription);
    }

    private static BillingSubscription ToSubscription(MaxioSubscription subscription)
    {
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.Currency) || string.IsNullOrWhiteSpace(subscription.State))
        {
            throw new BillingException(BillingFailure.Upstream);
        }
        return new BillingSubscription(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.State, subscription.NextAssessmentAt);
    }

    // Stable across processes, no email or other mutable/customer-supplied identity in references.
    private static string Reference(string prefix, string value) => prefix +
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
