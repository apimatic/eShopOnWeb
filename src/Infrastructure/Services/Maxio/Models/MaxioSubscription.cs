using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;

/// <summary>
/// A Maxio subscription. <see cref="NextAssessmentAt"/> is the date the next
/// charge is assessed (Maxio's "next billing date"). Possible states include:
/// active, trialing, past_due, awaiting_signup, awaiting_signup_date,
/// on_hold, unpaid, pending, canceled, expired.
/// </summary>
public class MaxioSubscription
{
    public int Id { get; set; }

    public string? State { get; set; }

    public string? Reference { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? NextAssessmentAt { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public int? CurrentBillingAmountInCents { get; set; }

    public int? BalanceInCents { get; set; }

    public MaxioProduct? Product { get; set; }

    public MaxioCustomer? Customer { get; set; }
}

/// <summary>
/// Payload for POST /subscriptions.json.
/// When no payment method is captured at signup, <see cref="NextBillingAt"/>
/// must be set to a future date so the first charge (and the signup payment)
/// is deferred — Maxio rejects immediate-charge signups without a payment
/// method with 422 "No payment method was on file for the ... balance".
/// </summary>
public class MaxioSubscriptionRequest
{
    public int CustomerId { get; set; }

    public int ProductId { get; set; }

    public string? Reference { get; set; }

    [JsonConverter(typeof(UtcSecondsDateTimeOffsetConverter))]
    public DateTimeOffset? NextBillingAt { get; set; }
}

/// <summary>
/// Serializes a DateTimeOffset as a UTC "yyyy-MM-ddTHH:mm:ssZ" timestamp,
/// the format the Maxio API documents for next_billing_at.
/// </summary>
public class UtcSecondsDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return DateTimeOffset.Parse(reader.GetString() ?? string.Empty);
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
    }
}