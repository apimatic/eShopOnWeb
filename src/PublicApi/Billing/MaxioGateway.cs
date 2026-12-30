using System;
using System.Net;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place where Maxio SDK failures become <see cref="BillingException"/>s (a status and a reason).
/// </summary>
public sealed class MaxioGateway
{
    /// <summary>Passed to every write: the SDK never resends it. Reads keep the client's retries.</summary>
    public static readonly RequestOptions Once = new() { MaxRetries = 0 };

    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
    }

    public MaxioAdvancedBillingClient Client { get; }

    public async Task<T> Run<T>(string operation, Func<Task<T>> call, bool write = false)
    {
        var captured = ReasonCaptureHandler.Begin();
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            if (status is >= 200 and < 300)
            {
                _logger.LogError(ex, "Maxio {Operation} returned an unreadable success body", operation);
                throw new BillingException(502, "Billing provider answered with a response that could not be processed.", write, ex);
            }

            throw Refused(operation, status, captured);
        }
        catch (ApiException ex)
        {
            throw Refused(operation, (int)ex.StatusCode, captured);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} timed out", operation);
            throw new BillingException(504, "Billing provider did not answer in time.", write, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} connection failed", operation);
            throw new BillingException(502, "Billing provider could not be reached.", write, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not usable for {Operation}", operation);
            throw new BillingException(502, "Billing provider credentials are missing or were rejected.", false, ex);
        }
        catch (OperationCanceledException) when (write)
        {
            throw new BillingException(504, "The request ran out of time; whether it was carried out is unknown.", true);
        }
        catch (OperationCanceledException)
        {
            throw new BillingException(504, "The request ran out of time.");
        }
    }

    public static bool IsNotFound(BillingException ex) => ex.Status == 404;

    private BillingException Refused(string operation, int status, ReasonCaptureHandler.Holder captured)
    {
        var reason = ReasonCaptureHandler.Describe(captured.Body);
        if (status >= 500)
        {
            _logger.LogError("Maxio {Operation} failed with {Status}: {Reason}", operation, status, reason);
            return new BillingException(502, $"Billing provider failed ({status}).{(reason == null ? "" : " " + reason)}");
        }

        _logger.LogWarning("Maxio {Operation} refused with {Status}: {Reason}", operation, status, reason);
        switch (status)
        {
            case 401:
            case 403:
                return new BillingException(502, "Billing provider rejected our credentials.");
            case 429:
                return new BillingException(503, "Billing provider is busy; try again later.");
            case 404:
                return new BillingException(404, reason ?? "Not found at the billing provider.");
            default:
                var mapped = status == 400 ? 400 : status == 409 ? 409 : 422;
                return new BillingException(mapped, reason ?? $"Billing provider refused the request ({status}).");
        }
    }
}
