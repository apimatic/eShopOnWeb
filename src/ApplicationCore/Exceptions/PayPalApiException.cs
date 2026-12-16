using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PayPalErrorDetail
{
    public string? Field { get; set; }
    public string? Issue { get; set; }
    public string? Description { get; set; }
}

public class PayPalApiException : Exception
{
    public int StatusCode { get; }
    public string ErrorName { get; }
    public string? DebugId { get; }
    public IReadOnlyList<PayPalErrorDetail> Details { get; }

    public PayPalApiException(int statusCode, string errorName, string message, string? debugId = null, IEnumerable<PayPalErrorDetail>? details = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorName = errorName;
        DebugId = debugId;
        Details = details?.ToList() ?? new List<PayPalErrorDetail>();
    }

    public string ToActionableMessage()
    {
        var detailText = Details
            .Where(d => !string.IsNullOrWhiteSpace(d.Issue) || !string.IsNullOrWhiteSpace(d.Description))
            .Select(d => string.IsNullOrWhiteSpace(d.Issue) ? d.Description : $"{d.Issue}: {d.Description}")
            .ToList();

        var suffix = detailText.Count > 0 ? $" ({string.Join("; ", detailText)})" : string.Empty;
        var debug = string.IsNullOrWhiteSpace(DebugId) ? string.Empty : $" [debug_id: {DebugId}]";
        return $"PayPal error {ErrorName}: {Message}{suffix}{debug}";
    }
}
