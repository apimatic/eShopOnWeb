using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

/// <summary>
/// A subscribable product ("plan") in a Maxio product family.
/// Tolerates both the classic product serialization (price_in_cents/interval as integers)
/// and the newer catalog serialization (decimal price, string interval).
/// </summary>
public class MaxioPlan
{
    public long Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; } = 1;
    public string? IntervalUnit { get; set; }
    public bool Archived { get; set; }

    /// <summary>Parses a product element from a Maxio products response.</summary>
    public static MaxioPlan? FromJson(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // Unwrap the classic { "product": { ... } } envelope when present.
        if (element.TryGetProperty("product", out var nested) && nested.ValueKind == JsonValueKind.Object)
        {
            element = nested;
        }

        var plan = new MaxioPlan
        {
            Id = ReadInt64(element, "id"),
            Handle = ReadString(element, "handle"),
            Name = ReadString(element, "name"),
            Description = ReadString(element, "description"),
            Interval = ReadInt(element, "interval", 1),
            IntervalUnit = ReadString(element, "interval_unit"),
            Archived = element.TryGetProperty("archived_at", out var archivedAt) &&
                       archivedAt.ValueKind != JsonValueKind.Null
        };

        if (element.TryGetProperty("price_in_cents", out var priceInCents) &&
            priceInCents.ValueKind == JsonValueKind.Number)
        {
            plan.PriceInCents = (long)priceInCents.GetDouble();
        }
        else if (element.TryGetProperty("price", out var price) && price.ValueKind == JsonValueKind.Number)
        {
            // Newer catalog responses express the price as a decimal in major units.
            plan.PriceInCents = (long)Math.Round(price.GetDecimal() * 100m, MidpointRounding.AwayFromZero);
        }

        return plan;
    }

    internal static string? ReadString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    internal static long ReadInt64(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.Number
            ? (long)value.GetDouble()
            : 0;
    }

    internal static int ReadInt(JsonElement element, string propertyName, int fallback)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return fallback;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => (int)value.GetDouble(),
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => fallback
        };
    }

    internal static DateTimeOffset? ReadDateTimeOffset(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
    }
}

/// <summary>A Maxio customer record.</summary>
public class MaxioCustomer
{
    public long Id { get; set; }
    public string? Reference { get; set; }
    public string? Email { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }

    /// <summary>Parses a customer from either a wrapped ({ "customer": {...} }) or bare response body.</summary>
    public static MaxioCustomer? FromJson(JsonElement root)
    {
        var element = root;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("customer", out var nested) && nested.ValueKind == JsonValueKind.Object)
        {
            element = nested;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new MaxioCustomer
        {
            Id = MaxioPlan.ReadInt64(element, "id"),
            Reference = MaxioPlan.ReadString(element, "reference"),
            Email = MaxioPlan.ReadString(element, "email"),
            FirstName = MaxioPlan.ReadString(element, "first_name"),
            LastName = MaxioPlan.ReadString(element, "last_name")
        };
    }
}

/// <summary>Input for creating a Maxio customer.</summary>
public class MaxioCustomerCreate
{
    public MaxioCustomerInput Customer { get; set; } = new();

    /// <summary>
    /// Idempotency token. Maxio rejects a duplicate submission of the same token
    /// within a 60-minute window, which protects against double-click/double-send.
    /// </summary>
    public string UniquenessToken { get; set; } = Guid.NewGuid().ToString();

    public class MaxioCustomerInput
    {
        public string Reference { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string FirstName { get; set; } = string.Empty;
        public string LastName { get; set; } = string.Empty;
    }
}

/// <summary>A Maxio subscription.</summary>
public class MaxioSubscription
{
    public long Id { get; set; }
    public string? State { get; set; }
    public long ProductPriceInCents { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    /// <summary>
    /// End of the current billing period — i.e. when the next recurring charge is
    /// scheduled. Maxio does not return a dedicated "next_billing_date" field;
    /// current_period_ends_at is the documented field for this purpose.
    /// </summary>
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }
    public MaxioPlan? Product { get; set; }
    public MaxioCustomer? Customer { get; set; }

    /// <summary>Parses a subscription from a wrapped or bare response element.</summary>
    public static MaxioSubscription? FromJson(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty("subscription", out var nested) && nested.ValueKind == JsonValueKind.Object)
        {
            element = nested;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var subscription = new MaxioSubscription
        {
            Id = MaxioPlan.ReadInt64(element, "id"),
            State = MaxioPlan.ReadString(element, "state"),
            ProductPriceInCents = MaxioPlan.ReadInt64(element, "product_price_in_cents"),
            PaymentCollectionMethod = MaxioPlan.ReadString(element, "payment_collection_method"),
            CurrentPeriodStartedAt = MaxioPlan.ReadDateTimeOffset(element, "current_period_started_at"),
            CurrentPeriodEndsAt = MaxioPlan.ReadDateTimeOffset(element, "current_period_ends_at"),
            CreatedAt = MaxioPlan.ReadDateTimeOffset(element, "created_at")
        };

        if (element.TryGetProperty("product", out var productElement) && productElement.ValueKind == JsonValueKind.Object)
        {
            subscription.Product = MaxioPlan.FromJson(productElement);
        }

        if (element.TryGetProperty("customer", out var customerElement) && customerElement.ValueKind == JsonValueKind.Object)
        {
            subscription.Customer = MaxioCustomer.FromJson(customerElement);
        }

        return subscription;
    }
}