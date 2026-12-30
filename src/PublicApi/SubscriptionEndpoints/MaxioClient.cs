using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var response = await GetAsync<MaxioSiteResponse>("site.json", "read site", cancellationToken);
        return response.Site ?? throw MaxioException.InvalidResponse("read site");
    }

    internal async Task<IReadOnlyList<MaxioProduct>> GetFamilyProductsAsync(CancellationToken cancellationToken)
    {
        var familyHandle = Uri.EscapeDataString(options.Value.ProductFamilyHandle ?? "");
        var family = await SendAsync<MaxioProductFamilyResponse>(HttpMethod.Get,
            $"product_families/handle:{familyHandle}.json", "read product family", cancellationToken,
            emptyStatus: HttpStatusCode.NotFound);

        if (family?.ProductFamily is not { Id: > 0, ArchivedAt: null })
        {
            throw MaxioException.Unavailable("The configured Maxio product family is unavailable.");
        }

        const int pageSize = 200;
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<MaxioProductResponse>>(
                $"product_families/{family.ProductFamily.Id}/products.json?page={page}&per_page={pageSize}",
                "list family products", cancellationToken);

            foreach (var item in batch)
            {
                products.Add(item?.Product ?? throw MaxioException.InvalidResponse("list family products"));
            }

            if (batch.Count < pageSize)
            {
                return products;
            }
        }
    }

    internal async Task<MaxioProduct?> FindProductAsync(string handle, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioProductResponse>(HttpMethod.Get,
            $"products/handle/{Uri.EscapeDataString(handle)}.json", "read product", cancellationToken,
            emptyStatus: HttpStatusCode.NotFound);
        return response is null ? null : response.Product ?? throw MaxioException.InvalidResponse("read product");
    }

    internal async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", "find customer", cancellationToken,
            emptyStatus: HttpStatusCode.NotFound);
        return response is null ? null : response.Customer ?? throw MaxioException.InvalidResponse("find customer");
    }

    internal async Task<MaxioCustomer?> TryCreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", "create customer",
            cancellationToken, new { customer }, HttpStatusCode.UnprocessableEntity);
        return response is null ? null : response.Customer ?? throw MaxioException.InvalidResponse("create customer");
    }

    internal async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", "find subscription",
            cancellationToken, emptyStatus: HttpStatusCode.NotFound);
        return response is null ? null : response.Subscription ?? throw MaxioException.InvalidResponse("find subscription");
    }

    internal async Task<MaxioSubscription?> TryCreateSubscriptionAsync(MaxioCreateSubscription subscription,
        CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json",
            "create subscription", cancellationToken, new { subscription }, HttpStatusCode.UnprocessableEntity);
        return response is null ? null : response.Subscription ?? throw MaxioException.InvalidResponse("create subscription");
    }

    internal Task<List<MaxioSubscriptionResponse>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
        => GetAsync<List<MaxioSubscriptionResponse>>($"customers/{customerId}/subscriptions.json",
            "list customer subscriptions", cancellationToken);

    private async Task<T> GetAsync<T>(string path, string operation, CancellationToken cancellationToken) where T : class
        => (await SendAsync<T>(HttpMethod.Get, path, operation, cancellationToken))!;

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, string operation, CancellationToken cancellationToken,
        object? body = null, HttpStatusCode? emptyStatus = null) where T : class
    {
        var settings = options.Value;
        using var request = new HttpRequestMessage(method, new Uri(settings.GetBaseAddress(), path));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode == emptyStatus)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                var status = response.StatusCode == HttpStatusCode.TooManyRequests
                    ? StatusCodes.Status503ServiceUnavailable
                    : StatusCodes.Status502BadGateway;
                throw new MaxioException(status, $"Maxio returned an error for {operation}.", response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw MaxioException.InvalidResponse(operation);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException(StatusCodes.Status504GatewayTimeout, $"Maxio timed out during {operation}.");
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(StatusCodes.Status502BadGateway, $"Could not reach Maxio during {operation}.");
        }
        catch (JsonException)
        {
            throw MaxioException.InvalidResponse(operation);
        }
    }
}
