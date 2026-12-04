using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one place SDK failures become <see cref="MaxioException"/>s, and the one place the total time budget is applied.
/// </summary>
public class MaxioGateway
{
    /// <summary>Writes are never resent by the SDK; the app settles them (see SettleAsync).</summary>
    public static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    public MaxioAdvancedBillingClient Client { get; }

    public MaxioGateway(MaxioAdvancedBillingClient client)
    {
        Client = client;
    }

    /// <summary>Runs one request's whole Maxio conversation under a single deadline.</summary>
    public static async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> body, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(MaxioServiceCollectionExtensions.CallBudget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new MaxioException(504, "Billing provider did not answer in time.");
        }
    }

    /// <summary>For an operation whose error is the typed <typeparamref name="TError"/>.</summary>
    public async Task<T> CallAsync<T, TError>(Func<Task<T>> operation, Func<TError, string?>? describe = null)
        where TError : ApiError
    {
        try
        {
            return await operation();
        }
        catch (ApiException<TError> ex)
        {
            string? reason = describe?.Invoke(ex.Error);
            if (reason == null && ex.Error.TryGetRawError(out var raw)) reason = Trim(raw.ReadAsString());
            throw FromStatus((int)ex.StatusCode, reason, ex);
        }
        catch (Exception ex) when (ex is not MaxioException and not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    /// <summary>For an operation whose error is a <see cref="RawError"/>.</summary>
    public async Task<T> CallRawAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation();
        }
        catch (ApiException<RawError> ex)
        {
            throw FromStatus((int)ex.StatusCode, Trim(ex.Error.ReadAsString()), ex);
        }
        catch (Exception ex) when (ex is not MaxioException and not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    /// <summary>
    /// Runs a write. If its connection fails after Maxio may have acted, the outcome is settled by re-reading
    /// Maxio with <paramref name="reread"/> (null = the write did not land) instead of reporting a failure.
    /// </summary>
    public static async Task<T> SettleAsync<T>(Func<Task<T>> write, Func<Task<T?>> reread) where T : class
    {
        try
        {
            return await write();
        }
        catch (MaxioUnknownOutcomeException ex)
        {
            T? found = null;
            try { found = await reread(); }
            catch (MaxioException) { /* still unknown */ }
            if (found != null) return found;
            throw new MaxioException(502, "The billing provider did not confirm the change; its outcome is unknown. Check the subscription before retrying.", ex);
        }
    }

    private static Exception Translate(Exception ex) => ex switch
    {
        ResponseDeserializationException r => (int)r.StatusCode is >= 200 and < 300
            ? new MaxioUnknownOutcomeException(502, "The billing provider returned a response that could not be read.", ex)
            : FromStatus((int)r.StatusCode, null, ex),
        SdkTimeoutException => new MaxioUnknownOutcomeException(504, "Billing provider did not answer in time.", ex),
        SdkConnectionException => new MaxioUnknownOutcomeException(502, "Billing provider is unreachable.", ex),
        AuthSchemeException => new MaxioException(502, "Billing provider credentials are not usable.", ex),
        ApiException a => FromStatus((int)a.StatusCode, null, ex),
        _ => ex,
    };

    private static MaxioException FromStatus(int status, string? reason, Exception inner)
    {
        // Our credentials or our quota are not the caller's fault.
        if (status is 401 or 403) return new MaxioException(502, "Billing provider rejected the application's credentials.", inner);
        if (status == 429) return new MaxioException(503, "Billing provider is temporarily limiting requests.", inner);
        if (status is >= 400 and < 500)
            return new MaxioException(status, string.IsNullOrWhiteSpace(reason) ? $"Billing provider refused the request ({status})." : reason, inner);
        return new MaxioException(502, "Billing provider failed to process the request.", inner);
    }

    public static string? JoinErrors(IEnumerable<string>? errors) => errors == null ? null : string.Join("; ", errors);

    private static string Trim(string s) => s.Length > 300 ? s[..300] : s;
}
