using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class NotFoundException : Exception
{
    public NotFoundException(string message) : base(message)
    {
    }
}

public class ValidationException : Exception
{
    public ValidationException(string message) : base(message)
    {
    }
}

public class ConflictException : Exception
{
    public ConflictException(string message) : base(message)
    {
    }
}

public class PaymentProviderException : Exception
{
    public PaymentProviderException(
        string message,
        int statusCode = 502,
        string? providerError = null,
        IReadOnlyList<string>? issues = null,
        int? providerStatusCode = null) : base(message)
    {
        StatusCode = statusCode;
        ProviderError = providerError;
        Issues = issues ?? Array.Empty<string>();
        ProviderStatusCode = providerStatusCode;
    }

    public int StatusCode { get; }
    public string? ProviderError { get; }
    public IReadOnlyList<string> Issues { get; }
    public int? ProviderStatusCode { get; }
}

public class PaymentApprovalRequiredException : Exception
{
    public PaymentApprovalRequiredException(string message) : base(message)
    {
    }
}
