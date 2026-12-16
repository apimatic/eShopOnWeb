using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class EntityNotFoundException : Exception
{
    public EntityNotFoundException(string message) : base(message) { }
}

public class AccessDeniedException : Exception
{
    public AccessDeniedException(string message) : base(message) { }
}

public class StateConflictException : Exception
{
    public StateConflictException(string message) : base(message) { }
}

public class BusinessRuleException : Exception
{
    public BusinessRuleException(string message) : base(message) { }
}

public class PaymentProcessingException : Exception
{
    public int? ProviderStatusCode { get; }
    public string? ProviderIssue { get; }
    public string? ProviderDebugId { get; }

    public PaymentProcessingException(string message, int? providerStatusCode = null, string? providerIssue = null, string? providerDebugId = null, Exception? innerException = null)
        : base(message, innerException)
    {
        ProviderStatusCode = providerStatusCode;
        ProviderIssue = providerIssue;
        ProviderDebugId = providerDebugId;
    }
}

public class AuthorizationExpiredException : Exception
{
    public AuthorizationExpiredException(string message) : base(message) { }
}

public class PayPalApiException : Exception
{
    public int StatusCode { get; }
    public string ErrorName { get; }
    public IReadOnlyList<string> Issues { get; }
    public IReadOnlyList<string> Descriptions { get; }
    public string? DebugId { get; }

    public PayPalApiException(
        int statusCode,
        string errorName,
        string message,
        IEnumerable<string>? issues = null,
        IEnumerable<string>? descriptions = null,
        string? debugId = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorName = errorName;
        Issues = issues?.ToList() ?? new List<string>();
        Descriptions = descriptions?.ToList() ?? new List<string>();
        DebugId = debugId;
    }

    public bool IsExpiredAuthorization =>
        Issues.Any(i => i.Contains("AUTHORIZATION_EXPIRED", StringComparison.OrdinalIgnoreCase))
        || Message.Contains("expired", StringComparison.OrdinalIgnoreCase)
        || Descriptions.Any(d => d.Contains("expired", StringComparison.OrdinalIgnoreCase));
}
