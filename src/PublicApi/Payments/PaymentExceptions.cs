using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure that maps directly onto an HTTP answer for our caller.</summary>
public class PaymentException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    public PaymentException(int statusCode, string code, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }
}

/// <summary>A PayPal call failed. <see cref="Unknown"/> means the write may have landed (transport failure, timeout, unreadable 2xx).</summary>
public class PayPalCallException : Exception
{
    public int? PayPalStatus { get; }
    public string? ErrorName { get; }
    public string? Issue { get; }
    public string? DebugId { get; }
    public bool Unknown { get; }

    public PayPalCallException(string message, int? status, string? name, string? issue, string? debugId, bool unknown, Exception inner)
        : base(message, inner)
    {
        PayPalStatus = status; ErrorName = name; Issue = issue; DebugId = debugId; Unknown = unknown;
    }

    public bool NameContains(string s) =>
        (ErrorName?.Contains(s, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (Issue?.Contains(s, StringComparison.OrdinalIgnoreCase) ?? false);
}
