using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed partial class MaxioClient
{
    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            "find customer", null, cancellationToken, HttpStatusCode.NotFound);
        return response.StatusCode == HttpStatusCode.NotFound ? null : await ReadCustomerAsync(response, reference, cancellationToken);
    }

    public async Task<MaxioCustomer?> TryCreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        // Identity does not store first and last names; use neutral labels rather than inferring names from email.
        var body = new { customer = new { first_name = "eShopOnWeb", last_name = "Shopper", email, reference } };
        using var response = await SendAsync(HttpMethod.Post, "customers.json", "create customer", body,
            cancellationToken, HttpStatusCode.UnprocessableEntity);
        return response.StatusCode == HttpStatusCode.UnprocessableEntity ? null : await ReadCustomerAsync(response, reference, cancellationToken);
    }

    private static async Task<MaxioCustomer> ReadCustomerAsync(HttpResponseMessage response, string reference, CancellationToken cancellationToken)
    {
        var envelope = await ReadAsync<MaxioCustomerEnvelope>(response, cancellationToken);
        return envelope.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer : throw MaxioException.InvalidResponse();
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            "find subscription", null, cancellationToken, HttpStatusCode.NotFound);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return (await ReadAsync<MaxioSubscriptionEnvelope>(response, cancellationToken)).Subscription
            ?? throw MaxioException.InvalidResponse();
    }

    public async Task<(MaxioSubscription? Subscription, HttpStatusCode Status)> TryCreateSubscriptionAsync(
        long customerId, string planHandle, string reference, string token, string collectionMethod, CancellationToken cancellationToken)
    {
        var body = new
        {
            subscription = new { customer_id = customerId, product_handle = planHandle, reference, payment_collection_method = collectionMethod },
            uniqueness_token = token
        };
        using var response = await SendAsync(HttpMethod.Post, "subscriptions.json", "create subscription", body,
            cancellationToken, HttpStatusCode.Conflict, HttpStatusCode.UnprocessableEntity);
        return (!response.IsSuccessStatusCode ? null :
            (await ReadAsync<MaxioSubscriptionEnvelope>(response, cancellationToken)).Subscription
                ?? throw MaxioException.InvalidResponse(), response.StatusCode);
    }
}
