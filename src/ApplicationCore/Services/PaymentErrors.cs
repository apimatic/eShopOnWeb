using System;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

internal static class PaymentErrors
{
    /// <summary>Turns a processor failure into the failure a caller sees: distinct kinds, no leaked internals.</summary>
    public static PaymentException From(PaymentGatewayException ex)
    {
        var issues = ex.Issues.Count > 0 ? " (" + string.Join(", ", ex.Issues) + ")" : string.Empty;
        return ex.Kind switch
        {
            GatewayFailureKind.Rejected => new PaymentException(422, "The payment processor refused the request" + issues + ": " + ex.Message, ex.DebugId, ex),
            GatewayFailureKind.NotFound => new PaymentException(404, "The payment processor does not know the referenced item.", ex.DebugId, ex),
            GatewayFailureKind.OutcomeUnknown => new PaymentException(504, "The payment processor did not answer in time. The outcome is unknown; repeat the same request to settle it.", ex.DebugId, ex),
            _ => new PaymentException(502, "The payment processor is currently unavailable.", ex.DebugId, ex),
        };
    }
}

internal static class CardValidation
{
    public static void Validate(CardInput card)
    {
        var digits = new string((card.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.Length < 12 || digits.Length > 19)
            throw PaymentException.Invalid("Card number is not valid.");
        if (!Regex.IsMatch(card.Expiry ?? string.Empty, @"^\d{4}-(0[1-9]|1[0-2])$"))
            throw PaymentException.Invalid("Card expiry must be formatted YYYY-MM.");
    }
}
