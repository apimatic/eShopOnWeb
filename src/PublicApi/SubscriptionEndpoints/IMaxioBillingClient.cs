using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface IMaxioBillingClient
{
    Task<MaxioCatalog> GetCatalogAsync(CancellationToken cancellationToken);

    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, CancellationToken cancellationToken);

    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, int customerId, string reference, string paymentCollectionMethod, CancellationToken cancellationToken);
}

public sealed record MaxioCatalog(string Currency, string PaymentCollectionMethod, IReadOnlyList<MaxioPlan> Plans);

public sealed record MaxioPlan(
    string Handle,
    string Name,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

public sealed record MaxioCustomerCreate(string FirstName, string LastName, string Email, string Reference);

public sealed class MaxioCustomer
{
    public int Id { get; init; }
}

public sealed class MaxioSubscription
{
    [JsonPropertyName("id")]
    public int Id { get; init; }

    [JsonPropertyName("state")]
    public string State { get; init; } = string.Empty;

    [JsonPropertyName("product_price_in_cents")]
    public long? ProductPriceInCents { get; init; }

    [JsonPropertyName("current_period_ends_at")]
    public System.DateTimeOffset? CurrentPeriodEndsAt { get; init; }

    [JsonPropertyName("reference")]
    public string? Reference { get; init; }

    [JsonPropertyName("product")]
    public MaxioSubscriptionProduct? Product { get; init; }
}

public sealed class MaxioSubscriptionProduct
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("handle")]
    public string? Handle { get; init; }
}
