using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PayPalErrorDetail
{
    public string? Field { get; set; }
    public string? Value { get; set; }
    public string? Issue { get; set; }
    public string? Description { get; set; }
    public string? Location { get; set; }
}

public class PayPalApiException : Exception
{
    public PayPalApiException(
        int statusCode,
        string? name,
        string message,
        string? debugId,
        IReadOnlyList<PayPalErrorDetail>? details = null)
        : base(message)
    {
        PayPalStatusCode = statusCode;
        Name = name;
        DebugId = debugId;
        Details = details ?? Array.Empty<PayPalErrorDetail>();
    }

    public int PayPalStatusCode { get; }
    public string? Name { get; }
    public string? DebugId { get; }
    public IReadOnlyList<PayPalErrorDetail> Details { get; }
    public string? PrimaryIssue => Details.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.Issue))?.Issue;
    public string? PrimaryDescription => Details.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.Description))?.Description;

    public bool HasIssue(string issue) =>
        Details.Any(d => string.Equals(d.Issue, issue, StringComparison.OrdinalIgnoreCase));

    public string ToActionableMessage()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(Name)) parts.Add(Name!);
        if (!string.IsNullOrWhiteSpace(PrimaryIssue)) parts.Add(PrimaryIssue!);
        if (!string.IsNullOrWhiteSpace(PrimaryDescription)) parts.Add(PrimaryDescription!);
        if (!string.IsNullOrWhiteSpace(Message)) parts.Add(Message!);
        return string.Join(" - ", parts.Distinct(StringComparer.OrdinalIgnoreCase));
    }
}
