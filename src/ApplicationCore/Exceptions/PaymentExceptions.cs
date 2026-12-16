using System;
using Microsoft.eShopWeb.ApplicationCore.Payments;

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

public class PaymentChallengeRequiredException : Exception
{
    public PaymentChallengeRequiredException(string message) : base(message) { }
}

public static class PayPalErrorClassifier
{
    public static bool RequiresPayerAction(PayPalApiException exception)
    {
        var text = $"{exception.ErrorName} {exception.Message} {exception.Details}".ToUpperInvariant();
        return text.Contains("PAYER_ACTION_REQUIRED") ||
               text.Contains("3DS") ||
               text.Contains("3-D SECURE") ||
               text.Contains("THREE_D_SECURE") ||
               text.Contains("SCA") ||
               text.Contains("AUTHENTICATION_REQUIRED") ||
               text.Contains("CONTINGENCY");
    }

    public static bool IsExpiredAuthorization(PayPalApiException exception)
    {
        var text = $"{exception.ErrorName} {exception.Message} {exception.Details}".ToUpperInvariant();
        return text.Contains("EXPIRED") ||
               text.Contains("AUTHORIZATION_VOIDED") ||
               text.Contains("AUTHORIZATION_ALREADY_VOIDED") ||
               text.Contains("INVALID_AUTHORIZATION");
    }
}
