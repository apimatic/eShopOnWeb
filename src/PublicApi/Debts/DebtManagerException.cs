using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Debts;

/// <summary>
/// A request the debt manager cannot carry out. <see cref="StatusCode"/> is the 4xx the endpoint answers with and
/// <see cref="Reason"/> is the caller-safe text it shows; neither ever carries an SDK type name, URL or secret.
/// </summary>
public sealed class DebtManagerException : Exception
{
    public DebtManagerException(int statusCode, string reason, Exception? inner = null,
        HttpStatusCode? providerStatus = null, bool unknownOutcome = false)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        Reason = reason;
        ProviderStatus = providerStatus;
        UnknownOutcome = unknownOutcome;
    }

    public int StatusCode { get; }
    public string Reason { get; }

    /// <summary>The status Spinwheel answered with, when it answered at all.</summary>
    public HttpStatusCode? ProviderStatus { get; }

    /// <summary>True when the call may or may not have reached Spinwheel (dropped connection, timeout).</summary>
    public bool UnknownOutcome { get; }

    public static DebtManagerException NotLinked() =>
        new(StatusCodes.Conflict, "Link your Spinwheel user first (PUT /api/debts/link).");

    private static class StatusCodes
    {
        public const int Conflict = 409;
    }
}
