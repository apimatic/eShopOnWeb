using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Middleware;

public class ExceptionMiddleware
{
    private readonly RequestDelegate _next;

    public ExceptionMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext httpContext)
    {
        try
        {
            await _next(httpContext);
        }
        catch (Exception ex)
        {
            await HandleExceptionAsync(httpContext, ex);        
        }
    }

    /// <summary>
    /// The one mapping from billing failure kind to HTTP status. Provider outages, throttling and our own
    /// credential problems are never reported as the caller's fault; billing exception messages are caller-safe.
    /// </summary>
    private static (int Status, string Message) MapBillingException(BillingException exception) => exception switch
    {
        InvalidSubscriptionPlanException e => ((int)HttpStatusCode.BadRequest, e.Message),
        SubscriptionConflictException e => ((int)HttpStatusCode.Conflict, e.Message),
        BillingRejectedException e => ((int)HttpStatusCode.UnprocessableEntity,
            e.Errors.Count == 0 ? e.Message : $"{e.Message} {string.Join(" ", e.Errors)}"),
        BillingOutcomeUnknownException e => ((int)HttpStatusCode.Accepted, e.Message),
        _ => ((int)HttpStatusCode.ServiceUnavailable, exception.Message),
    };

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        context.Response.ContentType = "application/json";

        if (exception is BillingException billingException)
        {
            var (status, message) = MapBillingException(billingException);
            context.Response.StatusCode = status;
            if (status == (int)HttpStatusCode.ServiceUnavailable)
            {
                context.Response.Headers.RetryAfter = "5";
            }
            await context.Response.WriteAsync(new ErrorDetails()
            {
                StatusCode = status,
                Message = message
            }.ToString());
        }
        else if (exception is DuplicateException duplicationException)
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
}
