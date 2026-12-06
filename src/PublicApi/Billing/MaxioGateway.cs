using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place Maxio SDK failures become <see cref="BillingException"/>s. Every SDK call in the app goes through here.
/// </summary>
public class MaxioGateway
{
    /// <summary>Reads may be retried by the SDK; writes are sent exactly once.</summary>
    public static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
    }

    public MaxioAdvancedBillingClient Client { get; }

    public async Task<T> Read<T>(Func<MaxioAdvancedBillingClient, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await call(Client, ct);
        }
        catch (Exception ex) when (Translate(ex, false) is { } translated)
        {
            throw translated;
        }
    }

    public async Task<T> Write<T>(Func<MaxioAdvancedBillingClient, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await call(Client, ct);
        }
        catch (Exception ex) when (Translate(ex, true) is { } translated)
        {
            throw translated;
        }
    }

    private BillingException? Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case BillingException:
                return null;
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Maxio answered with a body that could not be read (HTTP {Status})", (int)rde.StatusCode);
                return (int)rde.StatusCode is >= 200 and < 300 && write
                    ? new MaxioUnknownOutcomeException("Maxio's answer could not be read, so the outcome is unknown.", rde)
                    : new BillingException(502, "Maxio returned a response that could not be processed.", true, rde);
            case ApiException api:
            {
                var status = (int)api.StatusCode;
                var detail = Detail(api);
                _logger.LogWarning("Maxio refused {Method} (HTTP {Status}): {Detail}", api.Method, status, detail);
                var reason = string.IsNullOrWhiteSpace(detail) ? $"Maxio refused the request (HTTP {status})." : detail;
                return status switch
                {
                    401 or 403 => new BillingException(502, "The billing system is not available.", true, api),
                    429 => new BillingException(503, "The billing system is busy, try again shortly.", true, api),
                    >= 400 and < 500 => new BillingException(status, reason, true, api),
                    _ => new BillingException(502, "The billing system failed to process the request.", true, api),
                };
            }
            case SdkConnectionException conn:
                _logger.LogError(conn, "Maxio did not answer");
                return write
                    ? new MaxioUnknownOutcomeException("Maxio did not answer, so the outcome is unknown.", conn)
                    : new BillingException(502, "The billing system could not be reached.", true, conn);
            case AuthSchemeException auth:
                _logger.LogError(auth, "Maxio credentials are missing or could not be applied");
                return new BillingException(502, "The billing system is not available.", true, auth);
            case OperationCanceledException oce when write:
                return new MaxioUnknownOutcomeException("The billing call ran out of time, so the outcome is unknown.", oce);
            default:
                return null;
        }
    }

    /// <summary>The reason text Maxio gave, read in the concrete typed case (never through a shared ApiError helper).</summary>
    private static string? Detail(ApiException api)
    {
        static string? Errs(ErrorListResponse1? l) => l is null ? null : string.Join("; ", l.Errors);
        static string? Raw(ApiError e) => e.TryGetRawError(out var raw) ? Trim(raw.ReadAsString()) : null;

        switch (api)
        {
            case ApiException<RawError> r: return Trim(r.Error.ReadAsString());
            case ApiException<CreateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var v1) ? Errs(v1) : Raw(e.Error);
            case ApiException<UpdateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var v2) ? Errs(v2) : Raw(e.Error);
            case ApiException<PauseSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var v3) ? Errs(v3) : Raw(e.Error);
            case ApiException<ResumeSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var v4) ? Errs(v4) : Raw(e.Error);
            case ApiException<ReactivateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var v5) ? Errs(v5) : Raw(e.Error);
            case ApiException<MigrateSubscriptionProductError> e: return e.Error.TryGetErrorListResponse1(out var v6) ? Errs(v6) : Raw(e.Error);
            case ApiException<CreateProductError> e: return e.Error.TryGetErrorListResponse1(out var v7) ? Errs(v7) : Raw(e.Error);
            case ApiException<CreateProductFamilyError> e: return e.Error.TryGetErrorListResponse1(out var v8) ? Errs(v8) : Raw(e.Error);
            case ApiException<CancelSubscriptionError> e: return Raw(e.Error);
            case ApiException<FindSubscriptionError> e: return Raw(e.Error);
            case ApiException<CreateCustomerError> e: return Raw(e.Error);
            case ApiException<CreateProductCurrencyPricesError> e:
                return e.Error.TryGetErrorArrayMapResponse1(out var m) && m.Errors is not null
                    ? string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"))
                    : Raw(e.Error);
            default: return null;
        }
    }

    private static string? Trim(string? s) => s is { Length: > 300 } ? s[..300] : s;
}
