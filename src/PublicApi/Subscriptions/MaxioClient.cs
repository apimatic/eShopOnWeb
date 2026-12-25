using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public async Task<MaxioSite> GetSiteAsync(CancellationToken ct) =>
        (await GetAsync<SiteEnvelope>("site.json", ct)).Site ?? throw MaxioBillingException.InvalidResponse();

    public Task<FamilyEnvelope[]> ListFamiliesAsync(CancellationToken ct) =>
        GetAsync<FamilyEnvelope[]>("product_families.json", ct);

    public Task<ProductEnvelope[]> ListProductsAsync(long familyId, int page, int pageSize, CancellationToken ct) =>
        GetAsync<ProductEnvelope[]>(FormattableString.Invariant(
            $"product_families/{familyId}/products.json?page={page}&per_page={pageSize}&include_archived=false"), ct);

    public async Task<MaxioProduct?> FindProductAsync(string handle, CancellationToken ct) =>
        (await FindAsync<ProductEnvelope>($"products/handle/{Uri.EscapeDataString(handle)}.json", ct))?.Product;

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct) =>
        (await FindAsync<CustomerEnvelope>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct))?.Customer;

    public async Task<MaxioCustomer> CreateCustomerAsync(CreateCustomer customer, CancellationToken ct) =>
        (await PostAsync<CustomerEnvelope>("customers.json", new CreateCustomerEnvelope(customer), ct)).Customer
        ?? throw MaxioBillingException.InvalidResponse();

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken ct) =>
        (await FindAsync<SubscriptionEnvelope>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", ct))?.Subscription;

    public Task<SubscriptionEnvelope[]> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        GetAsync<SubscriptionEnvelope[]>($"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json", ct);

    public async Task<MaxioSubscription> CreateSubscriptionAsync(CreateSubscription subscription, Guid token, CancellationToken ct) =>
        (await PostAsync<SubscriptionEnvelope>("subscriptions.json", new CreateSubscriptionEnvelope(token, subscription), ct)).Subscription
        ?? throw MaxioBillingException.InvalidResponse();

    private async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(HttpMethod.Get, path, null, false, ct) ?? throw MaxioBillingException.InvalidResponse();

    private Task<T?> FindAsync<T>(string path, CancellationToken ct) where T : class =>
        SendAsync<T>(HttpMethod.Get, path, null, true, ct);

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken ct) where T : class =>
        await SendAsync<T>(HttpMethod.Post, path, body, false, ct) ?? throw MaxioBillingException.InvalidResponse();

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct)
        where T : class
    {
        var settings = options.Value;
        if (http.BaseAddress is null || string.IsNullOrWhiteSpace(settings.ApiKey) || string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            throw new MaxioBillingException(503, "Subscription billing is not configured.");

        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.ApiKey + ":X")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
                return null;

            if (!response.IsSuccessStatusCode)
            {
                // Do not surface or log response bodies; they can contain customer data.
                throw response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500
                    ? new MaxioBillingException(503, "The billing provider is temporarily unavailable.", response.StatusCode)
                    : new MaxioBillingException(502, "The billing provider could not complete the request.", response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw MaxioBillingException.InvalidResponse();
        }
        catch (JsonException)
        {
            throw MaxioBillingException.InvalidResponse();
        }
        catch (HttpRequestException)
        {
            throw MaxioBillingException.Unavailable();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw MaxioBillingException.Unavailable();
        }
    }
}
