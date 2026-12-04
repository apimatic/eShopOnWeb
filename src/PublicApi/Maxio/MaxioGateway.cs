using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A request the app cannot carry out; carries the HTTP status and a reason for the caller.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    public BillingException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>Raised when the outcome of a write is unknown (the connection failed after Maxio may have acted).</summary>
public class UnknownOutcomeException : Exception
{
    public UnknownOutcomeException(Exception inner) : base("unknown outcome", inner) { }
}

/// <summary>In-process claims: a second concurrent caller on the same key is refused.</summary>
public class MaxioClaims
{
    private readonly ConcurrentDictionary<string, byte> _held = new();

    public IDisposable Acquire(string key)
    {
        if (!_held.TryAdd(key, 0))
            throw new BillingException(409, "Another request for the same resource is already in progress; try again shortly.");
        return new Releaser(this, key);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly MaxioClaims _owner;
        private readonly string _key;
        private int _done;
        public Releaser(MaxioClaims owner, string key) { _owner = owner; _key = key; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) _owner._held.TryRemove(_key, out _);
        }
    }
}

/// <summary>Translates Maxio SDK failures into BillingException (caller problems become 4xx, provider problems 5xx).</summary>
public static class MaxioGateway
{
    /// <summary>A read on an operation whose error case is RawError.</summary>
    public static Task<T> Read<T>(Func<Task<T>> op) =>
        Run(op, (ApiException<RawError> e) => RawReason(e.Error), write: false);

    /// <summary>A write (or typed-error read). <paramref name="describe"/> reads the typed body inside the typed catch.</summary>
    public static Task<T> Write<T, TErr>(Func<Task<T>> op, Func<TErr, string?> describe) where TErr : ApiError =>
        Run(op, (ApiException<TErr> e) => describe(e.Error) ?? (e.Error.TryGetRawError(out var raw) ? RawReason(raw) : null), write: true);

    public static string? RawReason(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("errors", out var errs))
                return errs.ValueKind == JsonValueKind.Array ? string.Join("; ", errs.EnumerateArray().Select(x => x.ToString())) : errs.ToString();
            return text.Length > 300 ? text[..300] : text;
        }
        catch { return null; }
    }

    public static string? Errors(ErrorListResponse1 e) => string.Join("; ", e.Errors);

    public static string Json(object payload) => JsonSerializer.Serialize(payload, payload.GetType());

    private static async Task<T> Run<T, TEx>(Func<Task<T>> op, Func<TEx, string?> describe, bool write) where TEx : ApiException
    {
        try
        {
            return await op();
        }
        catch (TEx ex)
        {
            throw FromStatus(ex.StatusCode, describe(ex));
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and < 300 && write) throw new UnknownOutcomeException(ex);
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            throw FromStatus(ex.StatusCode, null);
        }
        catch (SdkConnectionException ex)
        {
            if (write) throw new UnknownOutcomeException(ex);
            throw new BillingException(ex is SdkTimeoutException ? 504 : 503, "The billing system is unavailable; try again later.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new BillingException(502, "The billing system is not available.", ex);
        }
    }

    public static BillingException FromStatus(HttpStatusCode status, string? reason)
    {
        reason = string.IsNullOrWhiteSpace(reason) ? null : reason;
        return (int)status switch
        {
            404 => new BillingException(404, reason ?? "Not found."),
            409 => new BillingException(409, reason ?? "Conflict."),
            400 or 422 => new BillingException(422, reason ?? "The billing system rejected the request."),
            _ => new BillingException(502, "The billing system failed to process the request."),
        };
    }
}
