using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>The thing asked about does not exist (or is not the caller's) -> 404.</summary>
public class NotFoundException : Exception
{
    public NotFoundException(string message) : base(message) { }
}

/// <summary>The request is invalid -> 400.</summary>
public class RequestValidationException : Exception
{
    public RequestValidationException(string message) : base(message) { }
}

/// <summary>The request conflicts with the current state -> 409.</summary>
public class ConflictException : Exception
{
    public ConflictException(string message) : base(message) { }
}

/// <summary>Maxio refused the request as unprocessable -> 422.</summary>
public class UnprocessableException : Exception
{
    public UnprocessableException(string message) : base(message) { }
}

/// <summary>Maxio is throttling or unavailable -> 503.</summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(string message, Exception? inner = null) : base(message, inner) { }
}
