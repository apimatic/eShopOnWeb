using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The app cannot carry out a request: becomes a 4xx (or 5xx) with a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner) => StatusCode = statusCode;

    public static BillingException BadRequest(string m) => new(400, m);
    public static BillingException NotFound(string m) => new(404, m);
    public static BillingException Conflict(string m) => new(409, m);
    public static BillingException Unprocessable(string m) => new(422, m);
}

public static class BillingResults
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    /// <summary>Runs a handler under the call budget and converts every failure into one coherent error body.</summary>
    public static async Task<IResult> Run(ILogger logger, Func<CancellationToken, Task<IResult>> handler)
    {
        using var cts = new CancellationTokenSource(Budget);
        try
        {
            return await handler(cts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || cts.IsCancellationRequested)
        {
            var (status, message) = Map(ex);
            if (status >= 500) logger.LogError(ex, "Billing request failed ({Status})", status);
            else logger.LogWarning("Billing request refused ({Status}): {Message}", status, message);
            return Error(status, message);
        }
    }

    public static IResult Error(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);

    private static (int, string) Map(Exception ex)
    {
        switch (ex)
        {
            case BillingException b:
                return (b.StatusCode, b.Message);
            case ApiException api:
                var reason = Reason(api) ?? $"Maxio answered {(int)api.StatusCode}.";
                var code = (int)api.StatusCode;
                if (code is 401 or 403) return (502, "Billing provider unavailable.");
                if (code == 429) return (503, "Billing provider is busy; try again shortly.");
                if (code is >= 400 and < 500) return (code, reason);
                return (502, "Billing provider failed.");
            case SdkTimeoutException:
            case OperationCanceledException:
                return (504, "The billing provider did not answer in time; the outcome is unknown, repeat the request.");
            case SdkConnectionException:
                return (502, "The billing provider is unreachable.");
            case AuthSchemeException:
                return (502, "Billing provider credentials are missing or rejected.");
            case SdkException:
                return (502, "The billing provider returned an unusable answer.");
            default:
                return (500, "Unexpected error.");
        }
    }

    /// <summary>Best-effort human reason from Maxio's error body.</summary>
    public static string? Reason(ApiException ex)
    {
        static string? List(bool ok, ErrorListResponse1? l) => ok && l != null ? string.Join("; ", l.Errors) : null;

        string? text = ex switch
        {
            ApiException<RawError> r => Clip(r.Error.ReadAsString()),
            ApiException<CreateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l), l),
            ApiException<UpdateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l), l),
            ApiException<PauseSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l), l),
            ApiException<ResumeSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l), l),
            ApiException<ReactivateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l), l),
            ApiException<MigrateSubscriptionProductError> e => List(e.Error.TryGetErrorListResponse1(out var l), l),
            ApiException<CreateProductError> e => List(e.Error.TryGetErrorListResponse1(out var l), l),
            ApiException<CreateProductFamilyError> e => List(e.Error.TryGetErrorListResponse1(out var l), l),
            ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var c) && c != null ? Clip(JsonSerializer.Serialize(c)) : null,
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) && m?.Errors != null ? Clip(JsonSerializer.Serialize(m.Errors)) : null,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string? Clip(string? s) => s is { Length: > 500 } ? s[..500] : s;
}
