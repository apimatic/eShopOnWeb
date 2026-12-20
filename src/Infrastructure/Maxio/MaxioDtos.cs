using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// DTOs mirror only the fields of the Maxio OpenAPI specification that this integration
// consumes. Property names map to spec field names with the snake_case JSON policy.

internal sealed class MaxioCustomer
{
    public long Id { get; set; }
    public string? Email { get; set; }
    public string? Reference { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

internal sealed class MaxioCustomerResponse
{
    public MaxioCustomer? Customer { get; set; }
}

internal sealed class MaxioProduct
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public long? DefaultProductPricePointId { get; set; }
    public long? ProductPricePointId { get; set; }
    public string? ProductPricePointHandle { get; set; }
    public bool RequireCreditCard { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

internal sealed class MaxioProductResponse
{
    public MaxioProduct? Product { get; set; }
}

internal sealed class MaxioCurrencyPrice
{
    public string? Currency { get; set; }
    public string? Role { get; set; }
}

internal sealed class MaxioPricePoint
{
    public long Id { get; set; }
    public string? Handle { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? Type { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public List<MaxioCurrencyPrice>? CurrencyPrices { get; set; }
}

internal sealed class MaxioPricePointsResponse
{
    public List<MaxioPricePoint> PricePoints { get; set; } = new();
}

internal sealed class MaxioSubscription
{
    public long Id { get; set; }
    public string? State { get; set; }
    public string? Reference { get; set; }
    public string? Currency { get; set; }
    public long? ProductPriceInCents { get; set; }
    public long? ProductPricePointId { get; set; }
    public string? ProductPricePointType { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public MaxioProduct? Product { get; set; }
    public MaxioCustomer? Customer { get; set; }
}

internal sealed class MaxioSubscriptionResponse
{
    public MaxioSubscription? Subscription { get; set; }
}

internal sealed class MaxioErrorResponse
{
    // Maxio uses a oneOf shape for `errors`: string, array of string, or object of arrays.
    public JsonElement Errors { get; set; }
}

internal sealed class CreateMaxioCustomerRequest
{
    public CreateMaxioCustomerFields Customer { get; set; } = new();
}

internal sealed class CreateMaxioCustomerFields
{
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
}

internal sealed class CreateMaxioSubscriptionRequest
{
    public CreateMaxioSubscriptionFields Subscription { get; set; } = new();
}

internal sealed class CreateMaxioSubscriptionFields
{
    public long CustomerId { get; set; }
    public long ProductId { get; set; }
    public long ProductPricePointId { get; set; }
    // A future next_billing_at tells Maxio not to capture any payment at creation.
    public string NextBillingAt { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
}
