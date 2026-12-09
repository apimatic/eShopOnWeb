using System;
using System.Net;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>One catch ladder that turns every SDK failure into a <see cref="BillingException"/>.</summary>
public static class MaxioCalls
{
    public static async Task<T> RunAsync<T>(ILogger logger, string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)   // ApiException<TError> (typed and raw) and ResponseDeserializationException
        {
            throw Translate(logger, operation, ex);
        }
        catch (SdkTimeoutException ex)
        {
            logger.LogError(ex, "Maxio {Operation} timed out", operation);
            throw new BillingException(504, $"The billing system did not answer in time ({operation}).", ex);
        }
        catch (SdkConnectionException ex)
        {
            logger.LogError(ex, "Maxio {Operation} connection failure", operation);
            throw new BillingException(502, $"The billing system is unreachable ({operation}).", ex);
        }
        catch (AuthSchemeException ex)
        {
            logger.LogError(ex, "Maxio {Operation}: credentials missing or not applied", operation);
            throw new BillingException(500, "The billing provider is misconfigured.", ex);
        }
    }

    public static async Task RunAsync(ILogger logger, string operation, Func<Task> call) =>
        await RunAsync<int>(logger, operation, async () => { await call(); return 0; });

    /// <summary>True when the connection failed and the write may have landed.</summary>
    public static bool IsUnknownOutcome(BillingException ex) => ex.InnerException is SdkConnectionException;

    public static bool IsNotFound(BillingException ex) =>
        ex.InnerException is ApiException a && a.StatusCode == HttpStatusCode.NotFound;

    private static BillingException Translate(ILogger logger, string operation, ApiException ex)
    {
        var status = (int)ex.StatusCode;
        logger.LogWarning("Maxio {Operation} answered HTTP {Status}", operation, status);
        if (ex is ResponseDeserializationException && status is >= 200 and < 300)
        {
            // a 2xx whose body cannot be read: the outcome is unknown
            return new BillingException(502, $"The billing system returned a response that could not be processed ({operation}).", ex);
        }
        return status switch
        {
            401 or 403 => new BillingException(500, "The billing provider is misconfigured.", ex),
            404 => new BillingException(404, $"The billing system does not know that item ({operation}).", ex),
            429 => new BillingException(503, "The billing system is busy, try again shortly.", ex),
            >= 400 and < 500 => new BillingException(422, $"The billing system refused the request ({operation}, HTTP {status}).", ex),
            _ => new BillingException(502, $"The billing system failed ({operation}, HTTP {status}).", ex),
        };
    }
}
