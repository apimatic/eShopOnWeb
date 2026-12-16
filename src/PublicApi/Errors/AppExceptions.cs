using System;

namespace Microsoft.eShopWeb.PublicApi.Errors;

public class AppException : Exception
{
    public AppException(int statusCode, string code, string message) : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string Code { get; }
}

public sealed class AppValidationException : AppException
{
    public AppValidationException(string message, string code = "validation_error") : base(400, code, message) { }
}

public sealed class AppNotFoundException : AppException
{
    public AppNotFoundException(string message, string code = "not_found") : base(404, code, message) { }
}

public sealed class AppConflictException : AppException
{
    public AppConflictException(string message, string code = "conflict") : base(409, code, message) { }
}

public sealed class AppProviderException : AppException
{
    public AppProviderException(string message, string code, int? providerStatusCode, string? providerDebugId = null)
        : base(MapStatus(providerStatusCode), code, message)
    {
        ProviderStatusCode = providerStatusCode;
        ProviderDebugId = providerDebugId;
    }

    public int? ProviderStatusCode { get; }
    public string? ProviderDebugId { get; }

    private static int MapStatus(int? providerStatus)
    {
        if (providerStatus is null) return 502;
        if (providerStatus is 400 or 404 or 409 or 422) return providerStatus.Value;
        if (providerStatus is 401 or 403) return 502;
        if (providerStatus is 429) return 503;
        return 502;
    }
}

public sealed class AppUnknownOutcomeException : AppException
{
    public AppUnknownOutcomeException(string message, string code = "provider_outcome_unknown") : base(502, code, message) { }
}
