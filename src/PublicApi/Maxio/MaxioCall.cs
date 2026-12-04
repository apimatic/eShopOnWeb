using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one place SDK failures become <see cref="BillingException"/>s: a Maxio refusal the caller can act on
/// keeps its 4xx and reason; our own credentials/quota problems and transport faults become 5xx.
/// </summary>
public static class MaxioCall
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    public static CancellationTokenSource Deadline(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>Case B operations (no typed error body).</summary>
    public static Task<T> Run<T>(Func<Task<T>> call) => Run<T, RawError>(call, null);

    /// <summary>
    /// Runs an SDK call. <paramref name="describe"/> reads the typed body of a Case A operation's error
    /// (the concrete type is only known at the call site); null falls back to the raw body.
    /// </summary>
    public static async Task<T> Run<T, TError>(Func<Task<T>> call, Func<TError, string?>? describe)
        where TError : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            string? reason = null;
            try { reason = describe?.Invoke(ex.Error); } catch { /* generic reason below */ }
            if (reason is null && ex.Error is RawError raw)
                reason = Summarize(raw);
            throw FromStatus((int)ex.StatusCode, reason, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: outcome unknown, cannot read it. Otherwise the provider refused and only the detail is lost.
            throw FromStatus((int)ex.StatusCode, null, ex);
        }
        catch (ApiException ex)
        {
            throw FromStatus((int)ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(503, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new BillingException(502, "The billing system credentials are not configured.", ex);
        }
    }

    public static string Join(System.Collections.Generic.IEnumerable<string>? errors) =>
        errors is null ? "" : string.Join("; ", errors);

    private static string? Summarize(RawError raw)
    {
        string body;
        try { body = raw.ReadAsString(); } catch { return null; }
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("errors", out var errors))
            {
                return errors.ValueKind == JsonValueKind.Array
                    ? string.Join("; ", errors.EnumerateArray().Select(e => e.ToString()))
                    : errors.ToString();
            }
        }
        catch (JsonException) { }
        return body.Length > 300 ? body[..300] : body;
    }

    private static BillingException FromStatus(int status, string? reason, Exception inner)
    {
        // 401/403 are OUR credentials, 429 is OUR quota: not the caller's fault.
        if (status is 401 or 403)
            return new BillingException(502, "The billing system rejected the application's credentials.", inner);
        if (status == 429)
            return new BillingException(503, "The billing system is temporarily busy; retry later.", inner);
        if (status is >= 400 and < 500)
            return new BillingException(status, reason ?? $"The billing system refused the request (HTTP {status}).", inner);
        return new BillingException(502, reason ?? "The billing system could not process the request.", inner);
    }
}
