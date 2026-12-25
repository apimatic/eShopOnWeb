using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

internal static class SubscriptionEndpointResults
{
    public static async Task<IResult> RunAsync<T>(
        Func<Task<T>> operation,
        HttpContext context,
        ILogger logger,
        string operationName,
        CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await operation());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Results.StatusCode(499);
        }
        catch (SubscriptionBillingException exception)
        {
            logger.LogInformation(
                "Subscription request {Operation} returned {StatusCode}; trace {TraceIdentifier}",
                operationName,
                exception.StatusCode,
                context.TraceIdentifier);
            return Results.Problem(statusCode: exception.StatusCode, title: "Subscription request could not be completed.", detail: exception.Message);
        }
        catch (ResponseDeserializationException exception)
        {
            var statusCode = MapProviderStatus(exception.StatusCode);
            logger.LogWarning(
                "Maxio {Operation} returned an unreadable response with status {StatusCode}; trace {TraceIdentifier}",
                operationName,
                (int)exception.StatusCode,
                context.TraceIdentifier);
            return Results.Problem(statusCode: statusCode, title: "Subscription billing is temporarily unavailable.", detail: "The billing provider returned a response that could not be processed.");
        }
        catch (ApiException exception)
        {
            var statusCode = MapProviderStatus(exception.StatusCode);
            logger.LogWarning(
                "Maxio {Operation} returned status {StatusCode}; trace {TraceIdentifier}",
                operationName,
                (int)exception.StatusCode,
                context.TraceIdentifier);
            return Results.Problem(
                statusCode: statusCode,
                title: "Subscription billing request was rejected.",
                detail: statusCode < 500 ? "Review the subscription request and try again." : "Subscription billing is temporarily unavailable.");
        }
        catch (SdkException exception)
        {
            logger.LogError(
                "Maxio {Operation} failed with {ExceptionType}; trace {TraceIdentifier}",
                operationName,
                exception.GetType().Name,
                context.TraceIdentifier);
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Subscription billing is temporarily unavailable.", detail: "The billing provider could not complete the request.");
        }
        catch (DbUpdateException exception)
        {
            logger.LogError(
                "Subscription claim storage failed with {ExceptionType}; trace {TraceIdentifier}",
                exception.GetType().Name,
                context.TraceIdentifier);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Subscription billing is temporarily unavailable.", detail: "The subscription request could not be saved.");
        }
        catch (Exception exception)
        {
            logger.LogError(
                "Subscription {Operation} failed with {ExceptionType}; trace {TraceIdentifier}",
                operationName,
                exception.GetType().Name,
                context.TraceIdentifier);
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Subscription billing is temporarily unavailable.", detail: "The billing provider could not complete the request.");
        }
    }

    private static int MapProviderStatus(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        if (code is 401 or 403)
        {
            return StatusCodes.Status502BadGateway;
        }

        if (code == 429)
        {
            return StatusCodes.Status503ServiceUnavailable;
        }

        return code is >= 400 and < 500 ? code : StatusCodes.Status502BadGateway;
    }
}
