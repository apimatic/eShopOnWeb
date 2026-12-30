using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place that calls Maxio: bounds each call, sends writes once (retries off) and
/// translates every SDK failure into a <see cref="BillingException"/> with a caller-facing status.
/// </summary>
public sealed class MaxioGateway
{
    /// <summary>Shared retries-off options: every write passes this, so the SDK never resends it.</summary>
    public static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
    }

    public MaxioAdvancedBillingClient Client { get; }

    /// <summary>A read (retries stay on); a hang-up of the caller also stops it.</summary>
    public Task<T> Read<T>(Func<MaxioAdvancedBillingClient, CancellationToken, Task<T>> call, CancellationToken ct) =>
        Run<T, RawError>(call, e => e.ReadAsString(), ct, isWrite: false);

    public Task<T> Read<T, TError>(Func<MaxioAdvancedBillingClient, CancellationToken, Task<T>> call,
        Func<TError, string?> describe, CancellationToken ct) =>
        Run(call, describe, ct, isWrite: false);

    /// <summary>A write, sent once and run on the budget alone (not the caller's abort token).</summary>
    public Task<T> Write<T, TError>(Func<MaxioAdvancedBillingClient, RequestOptions, CancellationToken, Task<T>> call,
        Func<TError, string?> describe) =>
        Run<T, TError>((c, t) => call(c, WriteOptions, t), describe, CancellationToken.None, isWrite: true);

    private async Task<T> Run<T, TError>(Func<MaxioAdvancedBillingClient, CancellationToken, Task<T>> call,
        Func<TError, string?> describe, CancellationToken ct, bool isWrite)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(Client, cts.Token);
        }
        catch (ApiException<TError> ex)
        {
            string? text = null;
            try { text = describe(ex.Error); } catch { /* unreadable detail */ }
            if (text is null && ex.Error is ApiError ae && ae.TryGetRawError(out var raw))
                text = raw.ReadAsString();
            throw Map((int)ex.StatusCode, text, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            if (status is >= 200 and < 300)
                throw Unknown("Billing provider returned an unreadable answer.", isWrite, ex);
            throw Map(status, null, ex);
        }
        catch (ApiException ex)
        {
            throw Map((int)ex.StatusCode, null, ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            throw Unknown("Billing provider did not answer in time.", isWrite, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "Billing provider unavailable.", false, ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw Unknown("Billing provider did not answer in time.", isWrite, ex);
        }
    }

    private BillingException Unknown(string message, bool isWrite, Exception ex)
    {
        _logger.LogError(ex, "Maxio call outcome unknown (write: {IsWrite})", isWrite);
        return isWrite
            ? new BillingException(504, message + " The outcome of the request is unknown.", true, ex)
            : new BillingException(504, message, false, ex);
    }

    private BillingException Map(int status, string? detail, Exception ex)
    {
        if (status is 401 or 403)
        {
            _logger.LogError(ex, "Maxio rejected our credentials ({Status})", status);
            return new BillingException(502, "Billing provider unavailable.", false, ex);
        }
        if (status == 429)
            return new BillingException(503, "Billing provider is busy, try again later.", false, ex);
        if (status is >= 400 and < 500)
        {
            _logger.LogWarning("Maxio refused a request with {Status}: {Detail}", status, detail);
            return new BillingException(status,
                string.IsNullOrWhiteSpace(detail) ? "Billing provider rejected the request." : detail!, false, ex);
        }
        _logger.LogError(ex, "Maxio answered {Status}", status);
        return new BillingException(502, "Billing provider failed to process the request.", false, ex);
    }

    public static string? Join(IEnumerable<string>? errors) =>
        errors is null ? null : string.Join("; ", errors);
}
