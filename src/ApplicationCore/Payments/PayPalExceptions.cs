using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class PayPalApiException : Exception
{
    public PayPalApiException(int statusCode, string errorName, string message, string? debugId, IReadOnlyList<string> issues)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorName = errorName;
        DebugId = debugId;
        Issues = issues;
    }

    public int StatusCode { get; }
    public string ErrorName { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }

    public bool IndicatesExpiredAuthorization
    {
        get
        {
            var text = $"{ErrorName} {Message} {string.Join(' ', Issues)}".ToUpperInvariant();
            return text.Contains("EXPIRED") ||
                   text.Contains("AUTHORIZATION_VOIDED") ||
                   text.Contains("AUTHORIZATION_ALREADY_CAPTURED") ||
                   text.Contains("MAX_CAPTURE_COUNT_EXCEEDED") ||
                   text.Contains("AUTHORIZATION_DECLINED") ||
                   text.Contains("INVALID_RESOURCE_ID") && text.Contains("AUTHORIZATION");
        }
    }

    public string ToOperatorMessage()
    {
        var issueText = Issues.Count > 0 ? $" [{string.Join(", ", Issues)}]" : string.Empty;
        var debugText = string.IsNullOrWhiteSpace(DebugId) ? string.Empty : $" (PayPal debug_id: {DebugId})";
        return $"{Message}{issueText}{debugText}";
    }
}

public class PayPalChallengeRequiredException : Exception
{
    public PayPalChallengeRequiredException(string message) : base(message)
    {
    }
}

public class PaymentOperationException : Exception
{
    public PaymentOperationException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
