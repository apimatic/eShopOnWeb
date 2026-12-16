using System;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PaymentNotFoundException : Exception
{
    public PaymentNotFoundException(string message) : base(message) { }
}

public class PaymentValidationException : Exception
{
    public PaymentValidationException(string message) : base(message) { }
}

public class PaymentConflictException : Exception
{
    public PaymentConflictException(string message) : base(message) { }
}

public class PaymentActionRequiredException : Exception
{
    public PaymentActionRequiredException(string message) : base(message) { }
}

public class PayPalApiException : Exception
{
    public PayPalApiException(
        int statusCode,
        string message,
        string? errorName = null,
        string? issue = null,
        string? debugId = null,
        string? description = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorName = errorName;
        Issue = issue;
        DebugId = debugId;
        Description = description;
    }

    public int StatusCode { get; }
    public string? ErrorName { get; }
    public string? Issue { get; }
    public string? DebugId { get; }
    public string? Description { get; }

    public string IssueSummary()
    {
        var parts = new[] { ErrorName, Issue, Description }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToArray();
        return parts.Length == 0 ? Message : string.Join(": ", parts);
    }
}

public class PaymentProviderException : Exception
{
    public PaymentProviderException(string message, int statusCode = 502) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
