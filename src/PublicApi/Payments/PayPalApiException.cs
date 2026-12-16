using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PayPalApiException : Exception
{
    public PayPalApiException(string operation, int statusCode, string? errorName, string message, string? debugId, IEnumerable<string>? issues)
        : base(message)
    {
        Operation = operation;
        StatusCode = statusCode;
        ErrorName = errorName;
        DebugId = debugId;
        Issues = issues?.ToList() ?? new List<string>();
    }

    public string Operation { get; }
    public int StatusCode { get; }
    public string? ErrorName { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }

    public bool IsAuthorizationExpiredOrInvalid
    {
        get
        {
            var text = ((ErrorName ?? string.Empty) + " " + Message + " " + string.Join(" ", Issues)).ToUpperInvariant();
            return StatusCode == 422 && (text.Contains("EXPIRED") || text.Contains("VOIDED") || text.Contains("AUTHORIZATION_NOT_FOUND") || text.Contains("AUTHORIZATION_VOIDED") || text.Contains("CANNOT_BE_CAPTURED"));
        }
    }
}
