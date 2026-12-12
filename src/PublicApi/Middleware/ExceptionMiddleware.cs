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

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        context.Response.ContentType = "application/json";

        var (statusCode, message) = exception switch
        {
            DuplicateException duplicationException => (HttpStatusCode.Conflict, duplicationException.Message),

            // Subscription billing. Billing exception messages are written to be caller-safe.
            PlanNotOfferedException planException => (HttpStatusCode.BadRequest, planException.Message),
            SubscriptionConflictException conflict => (HttpStatusCode.Conflict, conflict.Message),
            SubscriberNotFoundException notFound => (HttpStatusCode.Unauthorized, notFound.Message),
            BillingRequestRejectedException rejected => (HttpStatusCode.UnprocessableEntity,
                rejected.Errors.Count == 0 ? rejected.Message : $"{rejected.Message} {string.Join(" ", rejected.Errors)}"),
            // Our credentials, configuration or the provider being down are never the caller's fault.
            BillingUnavailableException { IsTransient: true } unavailable => (HttpStatusCode.ServiceUnavailable, unavailable.Message),
            BillingException billing => (HttpStatusCode.BadGateway, billing.Message),

            _ => (HttpStatusCode.InternalServerError, exception.Message),
        };

        context.Response.StatusCode = (int)statusCode;
        await context.Response.WriteAsync(new ErrorDetails()
        {
            StatusCode = context.Response.StatusCode,
            Message = message
        }.ToString());
    }
}
