using System;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>An error with a caller-safe message and the HTTP status it should surface as.</summary>
public class PaymentException : Exception
{
    public int StatusCode { get; }
    public string? Code { get; }
    public string? DebugId { get; }

    public PaymentException(int statusCode, string message, string? code = null, string? debugId = null)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
        DebugId = debugId;
    }

    public static PaymentException NotFound(string what) => new((int)HttpStatusCode.NotFound, $"{what} was not found.");
    public static PaymentException Conflict(string message) => new((int)HttpStatusCode.Conflict, message);
    public static PaymentException BadRequest(string message) => new((int)HttpStatusCode.BadRequest, message);

    /// <summary>One mapping from a gateway failure to a caller-facing status, used at every call site.</summary>
    public static PaymentException From(PayPalGatewayException ex) => ex.Failure switch
    {
        PayPalFailure.ApprovalRequired => new((int)HttpStatusCode.NotImplemented, ex.Message, "PAYER_ACTION_REQUIRED"),
        PayPalFailure.Configuration => new((int)HttpStatusCode.BadGateway, ex.Message, ex.Code, ex.DebugId),
        PayPalFailure.UnknownOutcome when ex.ProviderStatus == 409 => new((int)HttpStatusCode.Conflict, ex.Message, ex.Code, ex.DebugId),
        PayPalFailure.UnknownOutcome when ex.ProviderStatus is 429 or 503 => new((int)HttpStatusCode.ServiceUnavailable, ex.Message, ex.Code, ex.DebugId),
        PayPalFailure.UnknownOutcome => new((int)HttpStatusCode.BadGateway, ex.Message, "OUTCOME_UNKNOWN"),
        _ when ex.ProviderStatus is 429 or 503 => new((int)HttpStatusCode.ServiceUnavailable, ex.Message, ex.Code, ex.DebugId),
        _ when ex.ProviderStatus == 409 => new((int)HttpStatusCode.Conflict, ex.Message, ex.Code, ex.DebugId),
        _ when ex.ProviderStatus is >= 400 and < 500 => new((int)HttpStatusCode.UnprocessableEntity, ex.Message, ex.Code, ex.DebugId),
        _ => new((int)HttpStatusCode.BadGateway, ex.Message, ex.Code, ex.DebugId)
    };
}

public static class ClaimStore
{
    /// <summary>
    /// Inserts <paramref name="entity"/> as a claim. Returns false when the store refuses it because the
    /// primary key already exists (a second caller). The entity is detached on refusal.
    /// </summary>
    public static async Task<bool> TryClaimAsync(CatalogContext db, object entity, CancellationToken ct)
    {
        var entry = db.Add(entity);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (IsDuplicate(ex))
        {
            entry.State = EntityState.Detached;
            return false;
        }
    }

    /// <summary>Releases a claim after the provider refused the call, so the caller may try again.</summary>
    public static async Task ReleaseAsync(CatalogContext db, CancellationToken ct, params object[] entities)
    {
        foreach (var e in entities) db.Remove(e);
        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>
    /// What the store raises when a primary key already exists: DbUpdateException on a relational store, and on the
    /// in-memory provider an ArgumentException ("same key") or InvalidOperationException (key already tracked).
    /// </summary>
    public static bool IsDuplicate(Exception ex) =>
        ex is DbUpdateException ||
        (ex is ArgumentException && ex.Message.Contains("same key", StringComparison.OrdinalIgnoreCase)) ||
        (ex is InvalidOperationException && ex.Message.Contains("already being tracked", StringComparison.OrdinalIgnoreCase));
}
