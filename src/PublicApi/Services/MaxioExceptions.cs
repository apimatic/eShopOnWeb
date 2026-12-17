using System;

namespace Microsoft.eShopWeb.PublicApi.Services;

public abstract class MaxioIntegrationException : Exception
{
    protected MaxioIntegrationException(string message, int? providerStatusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        ProviderStatusCode = providerStatusCode;
    }

    public int? ProviderStatusCode { get; }
}

public sealed class MaxioValidationException : MaxioIntegrationException
{
    public MaxioValidationException(string message) : base(message)
    {
    }
}

public sealed class MaxioNotFoundException : MaxioIntegrationException
{
    public MaxioNotFoundException(string message) : base(message)
    {
    }
}

public sealed class MaxioConflictException : MaxioIntegrationException
{
    public MaxioConflictException(string message) : base(message)
    {
    }
}

public sealed class MaxioUnauthorizedException : MaxioIntegrationException
{
    public MaxioUnauthorizedException(string message) : base(message)
    {
    }
}

public sealed class MaxioProviderException : MaxioIntegrationException
{
    public MaxioProviderException(string message, int? providerStatusCode = null, Exception? innerException = null)
        : base(message, providerStatusCode, innerException)
    {
    }
}

public sealed class MaxioUnknownOutcomeException : MaxioIntegrationException
{
    public MaxioUnknownOutcomeException(string message) : base(message, 503)
    {
    }
}

internal sealed class MaxioBudgetExceededException : Exception
{
    public MaxioBudgetExceededException(Exception innerException)
        : base("The Maxio call exceeded the total request budget.", innerException)
    {
    }
}
