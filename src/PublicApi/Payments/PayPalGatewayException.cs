using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public enum PayPalFailureKind
{
    ProviderRejected,
    Connection,
    Timeout,
    Deserialization,
    Authentication,
    UnknownOutcome
}

public sealed class PayPalGatewayException : Exception
{
    public PayPalGatewayException(
        string message,
        string operation,
        PayPalFailureKind kind,
        int? statusCode = null,
        string? providerErrorName = null,
        string? providerDebugId = null,
        bool outcomeUnknown = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Operation = operation;
        Kind = kind;
        StatusCode = statusCode;
        ProviderErrorName = providerErrorName;
        ProviderDebugId = providerDebugId;
        OutcomeUnknown = outcomeUnknown;
    }

    public string Operation { get; }
    public PayPalFailureKind Kind { get; }
    public int? StatusCode { get; }
    public string? ProviderErrorName { get; }
    public string? ProviderDebugId { get; }
    public bool OutcomeUnknown { get; }
}
