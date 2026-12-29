using System;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

internal enum FailureKind
{
    /// <summary>Maxio answered with an error status.</summary>
    Refused,
    /// <summary>Maxio answered 2xx but the body could not be read: the outcome of a write is unknown.</summary>
    Unreadable,
    /// <summary>No answer within the attempt window.</summary>
    Timeout,
    /// <summary>Could not reach Maxio / connection dropped.</summary>
    Unreachable,
    /// <summary>Our credentials were not accepted / are not configured.</summary>
    Credentials,
}

/// <summary>Internal, SDK-independent description of a failed Maxio call. Never leaves the service.</summary>
internal sealed class ProviderFailure : Exception
{
    public ProviderFailure(FailureKind kind, HttpStatusCode? status, string detail, Exception inner)
        : base($"{kind} {(status is null ? "" : ((int)status).ToString())}: {detail}", inner)
    {
        Kind = kind;
        Status = status;
        Detail = detail;
    }

    public FailureKind Kind { get; }
    public HttpStatusCode? Status { get; }
    public string Detail { get; }

    public bool IsNotFound => Kind == FailureKind.Refused && Status == HttpStatusCode.NotFound;

    /// <summary>The connection failed or the answer is unreadable: a write may or may not have taken effect.</summary>
    public bool OutcomeUnknown =>
        Kind is FailureKind.Timeout or FailureKind.Unreachable
        || (Kind == FailureKind.Unreadable && (int?)Status is >= 200 and < 300);

    /// <summary>Runs one SDK call and converts everything the SDK can raise into a ProviderFailure.</summary>
    public static async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException e)
        {
            throw new ProviderFailure(FailureKind.Unreadable, e.StatusCode, "unreadable response", e);
        }
        catch (ApiException e)
        {
            throw new ProviderFailure(FailureKind.Refused, e.StatusCode, DescribeBody(e), e);
        }
        catch (SdkTimeoutException e)
        {
            throw new ProviderFailure(FailureKind.Timeout, null, "timeout", e);
        }
        catch (SdkConnectionException e)
        {
            throw new ProviderFailure(FailureKind.Unreachable, null, "connection failure", e);
        }
        catch (AuthSchemeException e)
        {
            throw new ProviderFailure(FailureKind.Credentials, null, "credentials missing or not applied", e);
        }
    }

    private static string DescribeBody(ApiException e)
    {
        string text = e switch
        {
            ApiException<RawError> r => r.Error.ReadAsString(),
            ApiException<CreateCustomerError> c =>
                c.Error.TryGetCustomerErrorResponseModel(out var m) ? JsonSerializer.Serialize(m)
                : c.Error.TryGetRawError(out var raw) ? raw.ReadAsString() : "",
            ApiException<CreateSubscriptionError> s =>
                s.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors)
                : s.Error.TryGetRawError(out var raw) ? raw.ReadAsString() : "",
            ApiException<MigrateSubscriptionProductError> p =>
                p.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors)
                : p.Error.TryGetRawError(out var raw) ? raw.ReadAsString() : "",
            ApiException<CancelSubscriptionError> k =>
                k.Error.TryGetCancelSubscriptionErrorResponse(out var m) ? JsonSerializer.Serialize(m)
                : k.Error.TryGetRawError(out var raw) ? raw.ReadAsString() : "",
            ApiException<ListProductsForProductFamilyError> l =>
                l.Error.TryGetString(out var m) ? m
                : l.Error.TryGetRawError(out var raw) ? raw.ReadAsString() : "",
            _ => "",
        };
        return text.Length > 300 ? text[..300] : text;
    }
}
