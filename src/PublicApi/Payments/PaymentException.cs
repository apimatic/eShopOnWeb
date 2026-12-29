using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// A payment failure shaped for the HTTP boundary. <see cref="Definitive"/> means the provider answered with a
/// refusal (so the write did not take effect); otherwise the outcome of a write is unknown.
/// </summary>
public class PaymentException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    public bool Definitive { get; }
    public string? DebugId { get; }

    public PaymentException(int statusCode, string code, string message, bool definitive = true, string? debugId = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        Definitive = definitive;
        DebugId = debugId;
    }
}
