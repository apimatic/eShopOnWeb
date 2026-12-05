using System;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A provider refusal (4xx the provider stated) carried with its status and reason.</summary>
public class MaxioRefusal : Exception
{
    public int Status { get; }
    public MaxioRefusal(int status, string reason, Exception inner) : base(reason, inner) { Status = status; }
}

/// <summary>The write may have landed: no usable response came back.</summary>
public class MaxioUnknownOutcome : Exception
{
    public MaxioUnknownOutcome(Exception inner) : base("The billing system did not answer; the outcome is unknown.", inner) { }
}

/// <summary>
/// One ladder for every SDK call: each failure kind becomes either a MaxioRefusal (a stated provider 4xx),
/// a MaxioUnknownOutcome (transport), or a BillingException with a caller-safe message.
/// Provider 401/403/429 are OUR credentials/quota and surface as 502/503.
/// </summary>
public static class MaxioGateway
{
    public static async Task<T> Run<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex) { throw Map(ex.StatusCode, Raw(ex.Error), ex); }
        catch (ApiException<CreateCustomerError> ex) { throw Map(ex.StatusCode, Typed(ex.Error, ex.Error.TryGetCustomerErrorResponse1(out var b) ? Json(b.Errors) : null), ex); }
        catch (ApiException<CreateSubscriptionError> ex) { throw Map(ex.StatusCode, Typed(ex.Error, ex.Error.TryGetErrorListResponse1(out var b) ? string.Join("; ", b.Errors) : null), ex); }
        catch (ApiException<UpdateSubscriptionError> ex) { throw Map(ex.StatusCode, Typed(ex.Error, ex.Error.TryGetErrorListResponse1(out var b) ? string.Join("; ", b.Errors) : null), ex); }
        catch (ApiException<PauseSubscriptionError> ex) { throw Map(ex.StatusCode, Typed(ex.Error, ex.Error.TryGetErrorListResponse1(out var b) ? string.Join("; ", b.Errors) : null), ex); }
        catch (ApiException<ResumeSubscriptionError> ex) { throw Map(ex.StatusCode, Typed(ex.Error, ex.Error.TryGetErrorListResponse1(out var b) ? string.Join("; ", b.Errors) : null), ex); }
        catch (ApiException<ReactivateSubscriptionError> ex) { throw Map(ex.StatusCode, Typed(ex.Error, ex.Error.TryGetErrorListResponse1(out var b) ? string.Join("; ", b.Errors) : null), ex); }
        catch (ApiException<MigrateSubscriptionProductError> ex) { throw Map(ex.StatusCode, Typed(ex.Error, ex.Error.TryGetErrorListResponse1(out var b) ? string.Join("; ", b.Errors) : null), ex); }
        catch (ApiException<CreateProductError> ex) { throw Map(ex.StatusCode, Typed(ex.Error, ex.Error.TryGetErrorListResponse1(out var b) ? string.Join("; ", b.Errors) : null), ex); }
        catch (ApiException<CreateProductFamilyError> ex) { throw Map(ex.StatusCode, Typed(ex.Error, ex.Error.TryGetErrorListResponse1(out var b) ? string.Join("; ", b.Errors) : null), ex); }
        catch (ApiException<CancelSubscriptionError> ex) { throw Map(ex.StatusCode, Typed(ex.Error, ex.Error.TryGetCancelSubscriptionErrorResponse(out var b) ? Json(b) : null), ex); }
        catch (ApiException<FindSubscriptionError> ex) { throw Map(ex.StatusCode, Typed(ex.Error, null), ex); }
        catch (ApiException<CreateProductCurrencyPricesError> ex) { throw Map(ex.StatusCode, Typed(ex.Error, ex.Error.TryGetErrorArrayMapResponse1(out var b) ? Flatten(b.Errors) : null), ex); }
        catch (ApiException<UpdateProductCurrencyPricesError> ex) { throw Map(ex.StatusCode, Typed(ex.Error, ex.Error.TryGetErrorArrayMapResponse1(out var b) ? Flatten(b.Errors) : null), ex); }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: the call may have succeeded and we cannot read the result; otherwise keep the provider's status.
            if ((int)ex.StatusCode is >= 200 and < 300) throw new MaxioUnknownOutcome(ex);
            throw Map(ex.StatusCode, null, ex);
        }
        catch (SdkConnectionException ex) { throw new MaxioUnknownOutcome(ex); } // includes SdkTimeoutException
        catch (AuthSchemeException ex)
        {
            throw new BillingException(502, "The billing system is unavailable.", ex);
        }
    }

    public static async Task Run(Func<Task> call) => await Run(async () => { await call(); return true; });

    /// <summary>True when the failure is the provider saying "not found".</summary>
    public static bool IsNotFound(MaxioRefusal r) => r.Status == 404;

    private static string Raw(RawError e)
    {
        var text = e.ReadAsString();
        return text.Length > 500 ? text[..500] : text;
    }

    private static string? Typed(ApiError error, string? body)
    {
        if (!string.IsNullOrWhiteSpace(body)) return body;
        return error.TryGetRawError(out var raw) ? Raw(raw) : null;
    }

    /// <summary>"field: message; message" with duplicates removed, for error maps keyed by field.</summary>
    private static string? Flatten(System.Collections.Generic.IReadOnlyDictionary<string, JsonElement>? errors)
    {
        if (errors is null || errors.Count == 0) return null;
        return string.Join(" ", errors.Select(kv =>
        {
            var msgs = kv.Value.ValueKind == JsonValueKind.Array
                ? kv.Value.EnumerateArray().Select(e => e.ToString()).Distinct()
                : new[] { kv.Value.ToString() };
            return $"{kv.Key}: {string.Join("; ", msgs).TrimEnd('.')}.";
        }));
    }

    private static string? Json(object? o) => o is null ? null : JsonSerializer.Serialize(o);

    private static Exception Map(HttpStatusCode status, string? reason, Exception inner)
    {
        var code = (int)status;
        reason = string.IsNullOrWhiteSpace(reason) ? "The billing system rejected the request." : reason;
        if (code is 401 or 403) return new BillingException(502, "The billing system is unavailable.", inner);
        if (code == 429) return new BillingException(503, "The billing system is busy. Try again shortly.", inner);
        if (code is >= 400 and < 500) return new MaxioRefusal(code, reason, inner);
        return new BillingException(502, "The billing system failed to process the request.", inner);
    }
}
