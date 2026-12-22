using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

// Wire models for the Maxio Advanced Billing REST API (snake_case JSON).
// Shapes verified against the live Advanced Billing API and the official
// maxio-com/ab-dotnet-sdk (Maxio.AdvancedBillingSdk) generated models.

internal sealed class MaxioProductWire
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("handle")] public string? Handle { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("price_in_cents")] public int? PriceInCents { get; set; }
    [JsonPropertyName("interval")] public int? Interval { get; set; }
    [JsonPropertyName("interval_unit")] public string? IntervalUnit { get; set; }
    [JsonPropertyName("initial_charge_in_cents")] public int? InitialChargeInCents { get; set; }
    [JsonPropertyName("trial_price_in_cents")] public int? TrialPriceInCents { get; set; }
    [JsonPropertyName("trial_interval")] public int? TrialInterval { get; set; }
    [JsonPropertyName("trial_interval_unit")] public string? TrialIntervalUnit { get; set; }
    [JsonPropertyName("require_credit_card")] public bool? RequireCreditCard { get; set; }
    [JsonPropertyName("taxable")] public bool? Taxable { get; set; }
    [JsonPropertyName("archived_at")] public DateTimeOffset? ArchivedAt { get; set; }
}

internal sealed class MaxioProductWrapperWire
{
    [JsonPropertyName("product")] public MaxioProductWire? Product { get; set; }
}

internal sealed class MaxioCustomerWire
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("email")] public string? Email { get; set; }
    [JsonPropertyName("first_name")] public string? FirstName { get; set; }
    [JsonPropertyName("last_name")] public string? LastName { get; set; }
    [JsonPropertyName("reference")] public string? Reference { get; set; }
    [JsonPropertyName("created_at")] public DateTimeOffset? CreatedAt { get; set; }
}

internal sealed class MaxioCustomerWrapperWire
{
    [JsonPropertyName("customer")] public MaxioCustomerWire? Customer { get; set; }
}

internal sealed class MaxioSubscriptionWire
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("state")] public string? State { get; set; }
    [JsonPropertyName("product_price_in_cents")] public int? ProductPriceInCents { get; set; }
    [JsonPropertyName("current_billing_amount_in_cents")] public int? CurrentBillingAmountInCents { get; set; }
    [JsonPropertyName("currency")] public string? Currency { get; set; }
    [JsonPropertyName("current_period_started_at")] public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    [JsonPropertyName("current_period_ends_at")] public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    [JsonPropertyName("next_assessment_at")] public DateTimeOffset? NextAssessmentAt { get; set; }
    [JsonPropertyName("trial_started_at")] public DateTimeOffset? TrialStartedAt { get; set; }
    [JsonPropertyName("trial_ended_at")] public DateTimeOffset? TrialEndedAt { get; set; }
    [JsonPropertyName("activated_at")] public DateTimeOffset? ActivatedAt { get; set; }
    [JsonPropertyName("expires_at")] public DateTimeOffset? ExpiresAt { get; set; }
    [JsonPropertyName("canceled_at")] public DateTimeOffset? CanceledAt { get; set; }
    [JsonPropertyName("cancel_at_end_of_period")] public bool? CancelAtEndOfPeriod { get; set; }
    [JsonPropertyName("created_at")] public DateTimeOffset? CreatedAt { get; set; }
    [JsonPropertyName("payment_collection_method")] public string? PaymentCollectionMethod { get; set; }
    [JsonPropertyName("reference")] public string? Reference { get; set; }
    [JsonPropertyName("product")] public MaxioProductWire? Product { get; set; }
    [JsonPropertyName("customer")] public MaxioCustomerWire? Customer { get; set; }
}

internal sealed class MaxioSubscriptionWrapperWire
{
    [JsonPropertyName("subscription")] public MaxioSubscriptionWire? Subscription { get; set; }
}

// Request bodies (wrapped per the Advanced Billing API contract).

internal sealed class MaxioCreateCustomerBody
{
    [JsonPropertyName("customer")] public MaxioCreateCustomerBody.CustomerPayload Customer { get; set; } = new();

    internal sealed class CustomerPayload
    {
        [JsonPropertyName("email")] public string Email { get; set; } = string.Empty;
        [JsonPropertyName("first_name")] public string FirstName { get; set; } = string.Empty;
        [JsonPropertyName("last_name")] public string LastName { get; set; } = string.Empty;
        [JsonPropertyName("reference")] public string Reference { get; set; } = string.Empty;
    }
}

internal sealed class MaxioCreateSubscriptionBody
{
    [JsonPropertyName("subscription")] public MaxioCreateSubscriptionBody.SubscriptionPayload Subscription { get; set; } = new();

    internal sealed class SubscriptionPayload
    {
        [JsonPropertyName("customer_id")] public int CustomerId { get; set; }
        [JsonPropertyName("product_handle")] public string ProductHandle { get; set; } = string.Empty;
        [JsonPropertyName("payment_collection_method")] public string? PaymentCollectionMethod { get; set; }
    }
}

/// <summary>
/// Raised when the Maxio API returns a non-success status. <see cref="Errors"/> carries
/// the API's error messages (e.g. the "errors" array on a 422 response).
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, IReadOnlyList<string> errors, string? rawBody)
        : base(BuildMessage(statusCode, errors, rawBody))
    {
        StatusCode = statusCode;
        Errors = errors;
        RawBody = rawBody;
    }

    public int StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
    public string? RawBody { get; }

    private static string BuildMessage(int statusCode, IReadOnlyList<string> errors, string? rawBody)
    {
        if (errors.Count > 0)
        {
            return $"Maxio API returned {statusCode}: {string.Join("; ", errors)}";
        }

        return string.IsNullOrWhiteSpace(rawBody)
            ? $"Maxio API returned status {statusCode}."
            : $"Maxio API returned status {statusCode}: {rawBody}";
    }
}

/// <summary>Raised when the Maxio integration is missing required configuration.</summary>
public class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}

internal static class MaxioResponseParser
{
    /// <summary>
    /// Extracts error messages from a Maxio error body. The API returns either
    /// {"errors": ["..."]} or {"errors": {"field": ["..."]}}; both are flattened.
    /// </summary>
    public static IReadOnlyList<string> ExtractErrors(string body)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(body))
        {
            return errors;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return errors;
            }

            if (!document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                return errors;
            }

            switch (errorsElement.ValueKind)
            {
                case System.Text.Json.JsonValueKind.Array:
                    foreach (var item in errorsElement.EnumerateArray())
                    {
                        errors.Add(item.ToString());
                    }

                    break;
                case System.Text.Json.JsonValueKind.Object:
                    foreach (var property in errorsElement.EnumerateObject())
                    {
                        if (property.Value.ValueKind == System.Text.Json.JsonValueKind.Array)
                        {
                            foreach (var item in property.Value.EnumerateArray())
                            {
                                errors.Add($"{property.Name}: {item}");
                            }
                        }
                        else
                        {
                            errors.Add($"{property.Name}: {property.Value}");
                        }
                    }

                    break;
                default:
                    errors.Add(errorsElement.ToString());
                    break;
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Not JSON — the caller falls back to the raw body.
        }

        return errors;
    }
}