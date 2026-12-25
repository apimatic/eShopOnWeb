using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options, IConfiguration configuration,
    ILogger<MaxioClient> logger)
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public string FamilyHandle => options.Value.ProductFamilyHandle ?? throw MaxioException.Configuration();

    public async Task<Site> ReadSiteAsync(CancellationToken ct) =>
        (await SendAsync<SiteResponse>("readSite", "site.json", ct))?.Site is { Id: > 0 } site &&
        !string.IsNullOrWhiteSpace(site.Subdomain) && !string.IsNullOrWhiteSpace(site.Currency)
            ? site : throw MaxioException.InvalidResponse();

    public async Task<IReadOnlyList<Product>> ListProductsAsync(CancellationToken ct)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(FamilyHandle)}/products.json";
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var entries = await SendAsync<ProductResponse[]>("listProductsForProductFamily",
                FormattableString.Invariant($"{path}?page={page}&per_page={PageSize}"), ct)
                ?? throw MaxioException.InvalidResponse();
            products.AddRange(entries.Select(entry => entry?.Product ?? throw MaxioException.InvalidResponse()));
            if (entries.Length < PageSize) return products;
        }
    }

    public async Task<Product?> FindProductAsync(string handle, CancellationToken ct) =>
        (await SendAsync<ProductResponse>("readProductByHandle",
            $"products/handle/{Uri.EscapeDataString(handle)}.json", ct, allowNotFound: true))?.Product;

    public async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await SendAsync<CustomerResponse>("readCustomerByReference",
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct, allowNotFound: true);
        return result is null ? null : ValidateCustomer(result.Customer, reference);
    }

    public async Task<Customer> CreateCustomerAsync(NewCustomer customer, CancellationToken ct) =>
        ValidateCustomer((await SendAsync<CustomerResponse>("createCustomer", "customers.json", ct,
            new CreateCustomerRequest(customer), allowCreated: true))?.Customer, customer.Reference);

    public async Task<Subscription[]> ListSubscriptionsAsync(long customerId, CancellationToken ct)
    {
        var result = await SendAsync<SubscriptionResponse[]>("listCustomerSubscriptions",
            $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json", ct)
            ?? throw MaxioException.InvalidResponse();
        return result.Select(entry => ValidateSubscription(entry?.Subscription, customerId)).ToArray();
    }

    public async Task<Subscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken ct) =>
        ValidateSubscription((await SendAsync<SubscriptionResponse>("createSubscription", "subscriptions.json", ct,
            new CreateSubscriptionRequest(subscription), expected: HttpStatusCode.Created))?.Subscription,
            subscription.CustomerId);

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw MaxioException.InvalidResponse();

    private static Subscription ValidateSubscription(Subscription? subscription, long customerId) =>
        subscription is { Id: > 0 } && subscription.Customer?.Id == customerId &&
        !string.IsNullOrWhiteSpace(subscription.State) && !string.IsNullOrWhiteSpace(subscription.Currency)
            ? subscription : throw MaxioException.InvalidResponse();

    private async Task<T?> SendAsync<T>(string operation, string path, CancellationToken ct,
        object? payload = null, bool allowNotFound = false, HttpStatusCode expected = HttpStatusCode.OK,
        bool allowCreated = false) where T : class
    {
        var address = options.Value.GetBaseAddress(configuration["MAXIO_ENVIRONMENT"]);
        // Treat an override's path as an API prefix even if it lacks a trailing slash.
        var baseUrl = address.OriginalString;
        var url = new Uri((baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/") + path);
        using var request = new HttpRequestMessage(payload is null ? HttpMethod.Get : HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(options.Value.ApiKey + ":x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (payload is not null) request.Content = JsonContent.Create(payload, options: JsonOptions);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            // Create Customer is documented as 200; the sandbox also uses 201 for the same schema.
            if (response.StatusCode != expected && !(allowCreated && response.StatusCode == HttpStatusCode.Created))
            {
                // Don't expose upstream error bodies: they may contain customer data.
                logger.LogWarning("Maxio {Operation} returned HTTP {StatusCode}", operation, (int)response.StatusCode);
                throw MaxioException.FromStatus(response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, deadline.Token)
                ?? throw MaxioException.InvalidResponse();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Maxio {Operation} did not complete ({ErrorType})", operation, ex.GetType().Name);
            throw MaxioException.Unavailable();
        }
        catch (JsonException)
        {
            logger.LogWarning("Maxio {Operation} returned invalid JSON", operation);
            throw MaxioException.InvalidResponse();
        }
    }
}
