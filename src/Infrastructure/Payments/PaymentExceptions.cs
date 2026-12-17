using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalConfigurationException : Exception
{
    public PayPalConfigurationException(string message) : base(message)
    {
    }
}

public class PayPalApiException : Exception
{
    public PayPalApiException(
        int statusCode,
        string name,
        string message,
        string? debugId,
        IReadOnlyList<PayPalErrorDetail> details)
        : base(message)
    {
        StatusCode = statusCode;
        Name = name;
        DebugId = debugId;
        Details = details;
    }

    public int StatusCode { get; }
    public string Name { get; }
    public string? DebugId { get; }
    public IReadOnlyList<PayPalErrorDetail> Details { get; }

    public bool HasIssue(string issue)
        => Details.Any(d => string.Equals(d.Issue, issue, StringComparison.OrdinalIgnoreCase));

    public bool HasAnyIssue(params string[] issues)
        => Details.Any(d => issues.Any(i => string.Equals(d.Issue, i, StringComparison.OrdinalIgnoreCase)));

    public string DescribeIssues()
    {
        if (Details.Count == 0)
        {
            return string.Empty;
        }

        return string.Join("; ", Details.Select(d =>
            string.IsNullOrWhiteSpace(d.Description) ? d.Issue : $"{d.Issue}: {d.Description}"));
    }
}

public class PayPalErrorDetail
{
    public string? Field { get; set; }
    public string? Value { get; set; }
    public string? Location { get; set; }
    public string Issue { get; set; } = string.Empty;
    public string? Description { get; set; }
}

public class PaymentOperationException : Exception
{
    public PaymentOperationException(int statusCode, string code, string message, IEnumerable<string>? details = null)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
        Details = details?.Where(d => !string.IsNullOrWhiteSpace(d)).ToList() ?? new List<string>();
    }

    public int StatusCode { get; }
    public string Code { get; }
    public IReadOnlyList<string> Details { get; }
}
