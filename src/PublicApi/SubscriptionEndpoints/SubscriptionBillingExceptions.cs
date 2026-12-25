using System.Net;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioBillingFailureException : System.Exception
{
    public MaxioBillingFailureException(
        string operation,
        HttpStatusCode? statusCode,
        bool outcomeUnknown,
        System.Exception innerException,
        bool isResponseDeserializationFailure = false)
        : base("Maxio billing is temporarily unavailable.", innerException)
    {
        Operation = operation;
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
        IsResponseDeserializationFailure = isResponseDeserializationFailure;
    }

    public string Operation { get; }

    public HttpStatusCode? StatusCode { get; }

    public bool OutcomeUnknown { get; }

    public bool IsResponseDeserializationFailure { get; }

    public bool IsDefiniteRejection =>
        StatusCode is { } statusCode &&
        (int)statusCode >= 400 &&
        (int)statusCode < 500;
}

internal sealed class SubscriptionPlanNotFoundException : System.Exception
{
}

internal sealed class SubscriptionUserNotFoundException : System.Exception
{
}

internal sealed class CustomerEmailRequiredException : System.Exception
{
}
