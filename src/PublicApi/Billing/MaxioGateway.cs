using System;
using System.Net;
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
/// The one place where SDK calls are bounded and SDK failures become <see cref="BillingException"/>s.
/// Reads keep the SDK retry defaults; writes are sent once (the app settles ambiguity by re-reading).
/// </summary>
public class MaxioGateway
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
    }

    public MaxioAdvancedBillingClient Client { get; }

    /// <summary>Request options for a write call: no SDK resend.</summary>
    public RequestOptions? Write => NoRetry;

    public async Task<T> Read<T>(string operation, Func<CancellationToken, Task<T>> call)
    {
        using var cts = new CancellationTokenSource(Budget);
        return await Translate(operation, false, () => call(cts.Token));
    }

    public async Task<T> Send<T>(string operation, Func<CancellationToken, Task<T>> call)
    {
        // A write runs on the call budget alone: a caller hanging up must not cut a write the provider may be carrying out.
        using var cts = new CancellationTokenSource(Budget);
        var result = await Translate(operation, true, () => call(cts.Token));
        _logger.LogInformation("Maxio write {Operation} succeeded", operation);
        return result;
    }

    private async Task<T> Translate<T>(string operation, bool write, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> e)
        {
            throw Refused(operation, e.StatusCode, Truncate(e.Error.ReadAsString()), e);
        }
        catch (ApiException<CreateProductError> e)
        {
            throw Refused(operation, e.StatusCode, ErrorList(e.Error.TryGetErrorListResponseModel(out var m) ? m : null), e);
        }
        catch (ApiException<CreateProductFamilyError> e)
        {
            throw Refused(operation, e.StatusCode, ErrorList(e.Error.TryGetErrorListResponseModel(out var m) ? m : null), e);
        }
        catch (ApiException<CreateSubscriptionError> e)
        {
            throw Refused(operation, e.StatusCode, ErrorList(e.Error.TryGetErrorListResponseModel(out var m) ? m : null), e);
        }
        catch (ApiException<UpdateSubscriptionError> e)
        {
            throw Refused(operation, e.StatusCode, ErrorList(e.Error.TryGetErrorListResponseModel(out var m) ? m : null), e);
        }
        catch (ApiException<PauseSubscriptionError> e)
        {
            throw Refused(operation, e.StatusCode, ErrorList(e.Error.TryGetErrorListResponseModel(out var m) ? m : null), e);
        }
        catch (ApiException<ResumeSubscriptionError> e)
        {
            throw Refused(operation, e.StatusCode, ErrorList(e.Error.TryGetErrorListResponseModel(out var m) ? m : null), e);
        }
        catch (ApiException<ReactivateSubscriptionError> e)
        {
            throw Refused(operation, e.StatusCode, ErrorList(e.Error.TryGetErrorListResponseModel(out var m) ? m : null), e);
        }
        catch (ApiException<MigrateSubscriptionProductError> e)
        {
            throw Refused(operation, e.StatusCode, ErrorList(e.Error.TryGetErrorListResponseModel(out var m) ? m : null), e);
        }
        catch (ApiException<CreateProductCurrencyPricesError> e)
        {
            throw Refused(operation, e.StatusCode, e.Error.TryGetErrorArrayMapResponseModel(out var m) ? Truncate(JsonSerializer.Serialize(m.Errors)) : null, e);
        }
        catch (ApiException<UpdateProductCurrencyPricesError> e)
        {
            throw Refused(operation, e.StatusCode, e.Error.TryGetErrorArrayMapResponseModel(out var m) ? Truncate(JsonSerializer.Serialize(m.Errors)) : null, e);
        }
        catch (ApiException<CreateCustomerError> e)
        {
            throw Refused(operation, e.StatusCode, e.Error.TryGetCustomerErrorResponseModel(out var m) ? Truncate(JsonSerializer.Serialize(m.Errors)) : null, e);
        }
        catch (ApiException e) // CancelSubscriptionError and any body that did not match its declared type
        {
            throw Refused(operation, e.StatusCode, null, e);
        }
        catch (SdkTimeoutException e)
        {
            _logger.LogWarning(e, "Maxio {Operation} timed out", operation);
            throw new BillingException(504, "The billing system did not answer in time.", null, e) { OutcomeUnknown = write };
        }
        catch (SdkConnectionException e)
        {
            _logger.LogWarning(e, "Maxio {Operation} could not complete", operation);
            throw new BillingException(502, "The billing system is unreachable.", null, e) { OutcomeUnknown = write };
        }
        catch (AuthSchemeException e)
        {
            _logger.LogError(e, "Maxio credentials are missing or rejected");
            throw new BillingException(502, "The billing system is not available.", null, e);
        }
        catch (OperationCanceledException e)
        {
            throw new BillingException(504, "The billing system did not answer in time.", null, e) { OutcomeUnknown = write };
        }
    }

    private BillingException Refused(string operation, HttpStatusCode status, string? detail, Exception inner)
    {
        var code = (int)status;
        _logger.LogWarning("Maxio {Operation} refused with HTTP {Status}: {Detail}", operation, code, detail);
        var reason = string.IsNullOrWhiteSpace(detail) ? $"The billing system refused the request (HTTP {code})." : detail;
        // Our own credentials/quota are not the caller's fault; a body we could not read leaves the outcome unknown.
        if (code is 401 or 403)
            return new BillingException(502, "The billing system is not available.", code, inner);
        if (code == 429)
            return new BillingException(503, "The billing system is busy, try again shortly.", code, inner);
        if (code == 404)
            return new BillingException(404, reason, code, inner);
        if (code is >= 400 and < 500)
            return new BillingException(422, reason, code, inner);
        return new BillingException(502, "The billing system failed to process the request.", code, inner) { OutcomeUnknown = true };
    }

    private static string? ErrorList(ErrorListResponseModel? model) =>
        model is null ? null : Truncate(string.Join("; ", model.Errors));

    private static string? Truncate(string? text) =>
        text is { Length: > 300 } ? text[..300] : text;
}
