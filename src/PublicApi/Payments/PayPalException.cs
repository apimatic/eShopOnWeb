using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public enum PayPalFailure
{
    /// <summary>PayPal refused the request (declined card, invalid data, wrong state).</summary>
    Rejected,
    NotFound,
    /// <summary>Needs a shopper action in a browser (3DS / payer-action). Not supported.</summary>
    ChallengeRequired,
    /// <summary>PayPal or the network did not give a usable answer; the write may or may not have landed.</summary>
    Unknown,
    /// <summary>Our credentials/configuration are wrong; not the caller's fault.</summary>
    Configuration
}

public class PayPalException : Exception
{
    public PayPalFailure Failure { get; }
    public int? HttpStatus { get; }
    public IReadOnlyList<string> Issues { get; }
    public string? DebugId { get; }

    public PayPalException(PayPalFailure failure, string message, int? httpStatus = null,
        IReadOnlyList<string>? issues = null, string? debugId = null, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
        HttpStatus = httpStatus;
        Issues = issues ?? Array.Empty<string>();
        DebugId = debugId;
    }
}
