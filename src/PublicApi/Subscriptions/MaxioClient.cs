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
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// Wire models and operations are projections of maxio-spec/maxio/openapi.yaml.
internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> settings)
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private MaxioOptions Options => settings.Value;
    public string FamilyHandle => !string.IsNullOrWhiteSpace(Options.ProductFamilyHandle)
        ? Options.ProductFamilyHandle
        : throw new BillingUnavailableException("The Maxio product family is not configured.");

    public async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        var response = await SendAsync<SiteResponse>("readSite", HttpMethod.Get, "site.json", HttpStatusCode.OK, ct);
        return response?.Site is { Id: > 0 } site && !string.IsNullOrEmpty(site.Currency)
            ? site : throw new MaxioException("readSite");
    }

    public async Task<IReadOnlyList<Product>> ListProductsAsync(CancellationToken ct)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(FamilyHandle)}/products.json";
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var batch = await SendAsync<ProductResponse[]>("listProductsForProductFamily", HttpMethod.Get,
                $"{path}?{PageQuery(page)}", HttpStatusCode.OK, ct);
            if (batch is null || batch.Any(item => item?.Product is null))
                throw new MaxioException("listProductsForProductFamily");
            products.AddRange(batch.Select(item => item.Product));
            if (batch.Length < PageSize) return products;
        }
    }

    public async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        // The list operation documents search by reference and represents zero matches as an empty array.
        // q is not an exact filter, so never accept a match without checking the returned reference.
        for (var page = 1; ; page++)
        {
            var batch = await SendAsync<CustomerResponse[]>("listCustomers", HttpMethod.Get,
                $"customers.json?q={Uri.EscapeDataString(reference)}&{PageQuery(page)}", HttpStatusCode.OK, ct);
            if (batch is null || batch.Any(item => item?.Customer is not { Id: > 0 }))
                throw new MaxioException("listCustomers");
            var match = batch.Select(item => item.Customer).FirstOrDefault(customer => customer.Reference == reference);
            if (match is not null || batch.Length < PageSize) return match;
        }
    }

    public async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        var response = await SendAsync<SubscriptionResponse>("readSubscriptionByReference", HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", HttpStatusCode.OK, ct, notFoundIsMissing: true);
        if (response is null) return null;
        return response.Subscription is { Id: > 0 } subscription && subscription.Reference == reference
            ? subscription : throw new MaxioException("readSubscriptionByReference");
    }

    public async Task<Subscription> CreateSubscriptionAsync(Customer? customer, string customerReference, string? email,
        Site site, string handle, string reference, CancellationToken ct)
    {
        // eShop accounts do not store names. Maxio requires both for inline customer creation.
        var body = new
        {
            subscription = new
            {
                productHandle = handle,
                reference,
                paymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice",
                customerId = customer?.Id,
                customerAttributes = customer is null ? new { firstName = "eShop", lastName = "Shopper", email, reference = customerReference } : null
            }
        };
        var response = await SendAsync<SubscriptionResponse>("createSubscription", HttpMethod.Post, "subscriptions.json",
            HttpStatusCode.Created, ct, body);
        return response?.Subscription is { Id: > 0 } subscription && subscription.Reference == reference
            ? subscription : throw new MaxioException("createSubscription");
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(long customerId, CancellationToken ct)
    {
        var response = await SendAsync<SubscriptionResponse[]>("listCustomerSubscriptions", HttpMethod.Get,
            FormattableString.Invariant($"customers/{customerId}/subscriptions.json"), HttpStatusCode.OK, ct);
        if (response is null || response.Any(item => item?.Subscription is not { Id: > 0 }))
            throw new MaxioException("listCustomerSubscriptions");
        return response.Select(item => item.Subscription).ToArray();
    }

    private static string PageQuery(int page) => FormattableString.Invariant($"per_page={PageSize}&page={page}");

    private async Task<T?> SendAsync<T>(string operation, HttpMethod method, string path, HttpStatusCode expected,
        CancellationToken ct, object? body = null, bool notFoundIsMissing = false) where T : class
    {
        if (string.IsNullOrWhiteSpace(Options.ApiKey))
            throw new BillingUnavailableException("Maxio API credentials are not configured.");

        var baseAddress = Options.GetBaseAddress();
        using var request = new HttpRequestMessage(method, new Uri($"{baseAddress.AbsoluteUri.TrimEnd('/')}/{path}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Options.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (notFoundIsMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (response.StatusCode != expected)
            {
                // Don't surface raw Maxio error text: it may contain shopper details.
                var invalid = operation == "createSubscription" && response.StatusCode == HttpStatusCode.UnprocessableEntity &&
                    await HasValidationErrorsAsync(response.Content, ct);
                throw new MaxioException(operation, response.StatusCode, invalid);
            }
            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new MaxioException(operation);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                                   (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new MaxioException(operation);
        }
    }

    private static async Task<bool> HasValidationErrorsAsync(HttpContent content, CancellationToken ct)
    {
        try
        {
            var result = await content.ReadFromJsonAsync<ErrorListResponse>(Json, ct);
            return result?.Errors is { Length: > 0 } errors && errors.All(error => !string.IsNullOrEmpty(error));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed record ErrorListResponse(string[] Errors);

    private sealed record SiteResponse(Site Site);
    private sealed record ProductResponse(Product Product);
    private sealed record CustomerResponse(Customer Customer);
    private sealed record SubscriptionResponse(Subscription Subscription);

    internal sealed record Site(long Id, string Currency, bool RelationshipInvoicingEnabled);
    internal sealed record Product(string? Handle, string? Name, string? Description, long? PriceInCents, int? Interval,
        string? IntervalUnit, DateTimeOffset? ArchivedAt, bool? RequireCreditCard, ProductFamily? ProductFamily);
    internal sealed record ProductFamily(string? Handle);
    internal sealed record Customer(long Id, string? Reference);
    internal sealed record Subscription(long Id, string? Reference, string? State, long? ProductPriceInCents, string? Currency,
        DateTimeOffset? NextAssessmentAt, Product? Product, Customer? Customer);
}
