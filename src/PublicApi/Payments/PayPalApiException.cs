using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PayPalApiException : Exception
{
    public PayPalApiException(int statusCode, string? errorName, string message, IEnumerable<string>? issues = null, string? debugId = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorName = errorName ?? string.Empty;
        Issues = issues?.ToList() ?? new List<string>();
        DebugId = debugId;
    }

    public int StatusCode { get; }
    public string ErrorName { get; }
    public IReadOnlyList<string> Issues { get; }
    public string? DebugId { get; }

    public bool HasIssueContaining(string text)
    {
        return Issues.Any(i => i.Contains(text, StringComparison.OrdinalIgnoreCase))
            || ErrorName.Contains(text, StringComparison.OrdinalIgnoreCase)
            || Message.Contains(text, StringComparison.OrdinalIgnoreCase);
    }
}

public class PayPalErrorResponse
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("debug_id")]
    public string? DebugId { get; set; }

    [JsonPropertyName("details")]
    public List<PayPalErrorDetail>? Details { get; set; }
}

public class PayPalErrorDetail
{
    [JsonPropertyName("issue")]
    public string? Issue { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("field")]
    public string? Field { get; set; }

    [JsonPropertyName("value")]
    public string? Value { get; set; }
}
