using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Middleware;

public class ExceptionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionMiddleware> _logger;

    public ExceptionMiddleware(RequestDelegate next, ILogger<ExceptionMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext httpContext)
    {
        try
        {
            await _next(httpContext);
        }
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            // The caller went away; there is nobody to answer.
        }
        catch (Exception ex) when (TryMapBillingException(ex, out var statusCode, out var message))
        {
            await WriteErrorAsync(httpContext, statusCode, message);
        }
        catch (Exception ex)
        {
            await HandleExceptionAsync(httpContext, ex);        
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        context.Response.ContentType = "application/json";

        if (exception is DuplicateException duplicationException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Conflict;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = duplicationException.Message
            }.ToString());
        }
        else
        {
            context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = context.Response.StatusCode,
                Message = exception.Message
            }.ToString());
        }
    }

    /// <summary>
    /// One mapping from billing failure kind to caller-facing status. Messages are caller-safe:
    /// never an SDK type name, URL, or credential. Our own misconfiguration or provider outages are
    /// 5xx; only a rejection of the caller's request is passed back as 4xx.
    /// </summary>
    private bool TryMapBillingException(Exception exception, out int statusCode, out string message)
    {
        switch (exception)
        {
            case PlanNotOfferedException planNotOffered:
                statusCode = (int)HttpStatusCode.BadRequest;
                message = planNotOffered.Message;
                return true;
            case SubscriptionInProgressException inProgress:
                statusCode = (int)HttpStatusCode.Conflict;
                message = inProgress.Message;
                return true;
            case BillingProviderException billing:
                (statusCode, message) = billing.Kind switch
                {
                    BillingFailureKind.Rejected => ((int)HttpStatusCode.UnprocessableEntity,
                        billing.ProviderMessages.Count > 0
                            ? $"{billing.Message} {string.Join(" ", billing.ProviderMessages)}"
                            : billing.Message),
                    BillingFailureKind.Unavailable => ((int)HttpStatusCode.ServiceUnavailable,
                        "The billing service is temporarily unavailable. Please try again shortly."),
                    _ => ((int)HttpStatusCode.BadGateway, "The billing service could not process the request."),
                };
                return true;
            case OperationCanceledException:
                // Our own total budget for billing calls ran out (the caller's disconnect is handled above).
                _logger.LogWarning(exception, "Request exceeded its billing-provider time budget");
                statusCode = (int)HttpStatusCode.GatewayTimeout;
                message = "The billing service did not respond in time. Please try again shortly.";
                return true;
            default:
                statusCode = 0;
                message = string.Empty;
                return false;
        }
    }

    private static async Task WriteErrorAsync(HttpContext context, int statusCode, string message)
    {
        context.Response.ContentType = "application/json";
        context.Response.StatusCode = statusCode;
        await context.Response.WriteAsync(new ErrorDetails
        {
            StatusCode = statusCode,
            Message = message
        }.ToString());
    }
}
