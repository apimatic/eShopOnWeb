using System;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// A request the debt manager cannot carry out. <see cref="StatusCode"/> is always a 4xx and
/// <see cref="Reason"/> is safe to show the shopper (it never carries SDK type names, URLs or secrets).
/// </summary>
public sealed class DebtManagerException : Exception
{
    public DebtManagerException(int statusCode, string reason, Exception? innerException = null)
        : base(reason, innerException)
    {
        StatusCode = statusCode;
        Reason = reason;
    }

    public int StatusCode { get; }
    public string Reason { get; }

    public static DebtManagerException BadRequest(string reason) => new(400, reason);
    public static DebtManagerException NotFound(string reason) => new(404, reason);
    public static DebtManagerException Conflict(string reason) => new(409, reason);
}
