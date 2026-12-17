using System;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class PaymentValidationException : Exception
{
    public PaymentValidationException(string message) : base(message) { }
}

public class PaymentNotFoundException : Exception
{
    public PaymentNotFoundException(string message) : base(message) { }
}

public class PaymentConflictException : Exception
{
    public PaymentConflictException(string message) : base(message) { }
}

public class PaymentChallengeRequiredException : Exception
{
    public PaymentChallengeRequiredException(string message) : base(message) { }
}

public class PaymentProviderException : Exception
{
    public PaymentProviderException(string message, int statusCode = 422, string? payPalIssue = null, string? payPalDebugId = null)
        : base(message)
    {
        StatusCode = statusCode;
        PayPalIssue = payPalIssue;
        PayPalDebugId = payPalDebugId;
    }

    public int StatusCode { get; }
    public string? PayPalIssue { get; }
    public string? PayPalDebugId { get; }
}

public class PaymentConfigurationException : Exception
{
    public PaymentConfigurationException(string message) : base(message) { }
}
