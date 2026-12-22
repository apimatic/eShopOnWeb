using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

/// <summary>
/// JSON options shared by the Maxio client. Maxio uses snake_case property names.
/// </summary>
public static class MaxioJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };
}

/// <summary>A Maxio product (a subscription plan).</summary>
public record MaxioProduct
{
    public long Id { get; init; }
    public string? Handle { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public long? PriceInCents { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public long? InitialChargeInCents { get; init; }
    public long? TrialPriceInCents { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public bool RequestCreditCard { get; init; }
    public bool RequireCreditCard { get; init; }
    public bool Taxable { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
}

/// <summary>A Maxio customer.</summary>
public record MaxioCustomer
{
    public long Id { get; init; }
    public string? Reference { get; init; }
    public string? Email { get; init; }
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
}

/// <summary>A Maxio subscription.</summary>
public record MaxioSubscription
{
    public long Id { get; init; }
    public string? State { get; init; }
    public long BalanceInCents { get; init; }
    public long ProductPriceInCents { get; init; }
    public string? PaymentCollectionMethod { get; init; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }
    public MaxioProduct? Product { get; init; }
    public MaxioCustomer? Customer { get; init; }
}

/// <summary>Envelope for Maxio error responses: {"errors": ["..."]}.</summary>
file record MaxioErrorEnvelope([property: JsonPropertyName("errors")] List<string>? Errors);

internal static class MaxioDeserializer
{
    /// <summary>
    /// Deserializes a JSON array that wraps each item under the given property name
    /// (e.g. [{"product": {...}}]). Tolerates a bare array of objects as well.
    /// </summary>
    public static List<T> DeserializeWrappedArray<T>(string json, string propertyName)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var results = new List<T>();
        if (root.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        foreach (var element in root.EnumerateArray())
        {
            if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out var nested))
            {
                results.Add(nested.Deserialize<T>(MaxioJson.Options)!);
            }
            else
            {
                results.Add(element.Deserialize<T>(MaxioJson.Options)!);
            }
        }

        return results;
    }

    /// <summary>
    /// Deserializes a single object that may be wrapped under the given property name
    /// (e.g. {"customer": {...}}) or returned bare.
    /// </summary>
    public static T? DeserializeWrappedObject<T>(string json, string propertyName)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return default;
        }

        if (root.TryGetProperty(propertyName, out var nested))
        {
            return nested.Deserialize<T>(MaxioJson.Options);
        }

        return root.Deserialize<T>(MaxioJson.Options);
    }

    public static List<string> ParseErrors(string json)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<MaxioErrorEnvelope>(json, MaxioJson.Options);
            return envelope?.Errors ?? new List<string>();
        }
        catch (JsonException)
        {
            return new List<string>();
        }
    }
}