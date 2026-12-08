using System;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one place SDK failures become <see cref="MaxioFailure"/>. Every Maxio call goes through
/// <see cref="Read{T}"/> or <see cref="Write{T}"/> so every failure kind is handled the same way.
/// </summary>
public class MaxioGateway
{
    // The app owns write recovery (claims + re-reads), so the SDK never resends a write.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly ILogger<MaxioGateway> _logger;
    public MaxioAdvancedBillingClient Client { get; }

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
    }

    public Task<T> Read<T>(Func<MaxioAdvancedBillingClient, RequestOptions?, Task<T>> call) => Invoke(call, write: false);

    public Task<T> Write<T>(Func<MaxioAdvancedBillingClient, RequestOptions?, Task<T>> call) => Invoke(call, write: true);

    private async Task<T> Invoke<T>(Func<MaxioAdvancedBillingClient, RequestOptions?, Task<T>> call, bool write)
    {
        try
        {
            return await call(Client, write ? NoRetry : null);
        }
        catch (ApiException<RawError> ex) { throw Api(ex, ex.Error.ReadAsString()); }
        catch (ApiException<CreateProductError> ex) { throw Api(ex, Describe(ex.Error.TryGetErrorListResponse1(out var b) ? b : null, ex.Error)); }
        catch (ApiException<CreateProductFamilyError> ex) { throw Api(ex, Describe(ex.Error.TryGetErrorListResponse1(out var b) ? b : null, ex.Error)); }
        catch (ApiException<CreateSubscriptionError> ex) { throw Api(ex, Describe(ex.Error.TryGetErrorListResponse1(out var b) ? b : null, ex.Error)); }
        catch (ApiException<UpdateSubscriptionError> ex) { throw Api(ex, Describe(ex.Error.TryGetErrorListResponse1(out var b) ? b : null, ex.Error)); }
        catch (ApiException<PauseSubscriptionError> ex) { throw Api(ex, Describe(ex.Error.TryGetErrorListResponse1(out var b) ? b : null, ex.Error)); }
        catch (ApiException<ResumeSubscriptionError> ex) { throw Api(ex, Describe(ex.Error.TryGetErrorListResponse1(out var b) ? b : null, ex.Error)); }
        catch (ApiException<ReactivateSubscriptionError> ex) { throw Api(ex, Describe(ex.Error.TryGetErrorListResponse1(out var b) ? b : null, ex.Error)); }
        catch (ApiException<MigrateSubscriptionProductError> ex) { throw Api(ex, Describe(ex.Error.TryGetErrorListResponse1(out var b) ? b : null, ex.Error)); }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw Api(ex, ex.Error.TryGetCustomerErrorResponse1(out var b) ? JsonSerializer.Serialize(b) : RawOrDefault(ex.Error));
        }
        catch (ApiException<CreateProductCurrencyPricesError> ex)
        {
            throw Api(ex, ex.Error.TryGetErrorArrayMapResponse1(out var b) ? JsonSerializer.Serialize(b) : RawOrDefault(ex.Error));
        }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            string reason;
            if (ex.Error.TryGetCancelSubscriptionErrorResponse(out var b)) reason = JsonSerializer.Serialize(b);
            else if (ex.Error.TryGetNoContent(out var nc)) reason = nc.ReadAsString();
            else reason = RawOrDefault(ex.Error);
            throw Api(ex, reason);
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: the call may have succeeded and its result is unreadable. Otherwise only the detail was lost.
            var success = (int)ex.StatusCode is >= 200 and < 300;
            _logger.LogError(ex, "Maxio answered {Status} with a body the SDK could not read", (int)ex.StatusCode);
            if (success)
            {
                throw new MaxioFailure(502, "Maxio answered with a response that could not be processed.", write, ex);
            }
            throw new MaxioFailure(MapStatus((int)ex.StatusCode), "Maxio refused the request.", false, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio call timed out");
            throw new MaxioFailure(504, "Maxio did not answer in time.", write, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio call failed without a response");
            throw new MaxioFailure(502, "Maxio could not be reached.", write, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were rejected");
            throw new MaxioFailure(502, "The billing system is unavailable.", false, ex);
        }
    }

    private MaxioFailure Api(ApiException ex, string body)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio answered {Status} for {Method}: {Body}", status, ex.Method, body);
        // Our credentials or quota are not the caller's fault.
        var reason = status is 401 or 403
            ? "The billing system is unavailable."
            : string.IsNullOrWhiteSpace(body) ? $"Maxio refused the request (HTTP {status})." : $"Maxio refused the request: {body}";
        return new MaxioFailure(MapStatus(status), reason, outcomeUnknown: false, inner: ex);
    }

    public static int MapStatus(int maxioStatus) => maxioStatus switch
    {
        404 => 404,
        422 => 422,
        401 or 403 => 502,
        429 => 503,
        >= 400 and < 500 => 409,
        _ => 502,
    };

    private static string Describe(ErrorListResponse1? list, ApiError error) =>
        list is not null ? string.Join("; ", list.Errors) : RawOrDefault(error);

    private static string RawOrDefault(ApiError error) =>
        error.TryGetRawError(out var raw) ? raw.ReadAsString() : string.Empty;
}
