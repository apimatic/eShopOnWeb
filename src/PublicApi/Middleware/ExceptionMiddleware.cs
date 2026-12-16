using System;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Middleware;

public class ExceptionMiddleware
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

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

        if (exception is PaymentOperationException paymentException)
        {
            context.Response.StatusCode = paymentException.StatusCode;
            await WriteJsonAsync(context, new
            {
                statusCode = context.Response.StatusCode,
                error = paymentException.Code,
                message = paymentException.Message
            });
            return;
        }

        if (exception is PayPalApiException paypalException)
        {
            context.Response.StatusCode = MapPayPalStatus(paypalException);
            await WriteJsonAsync(context, new
            {
                statusCode = context.Response.StatusCode,
                error = paypalException.Name,
                issue = paypalException.PrimaryIssue,
                debugId = paypalException.DebugId,
                message = paypalException.ToActionableMessage(),
                details = paypalException.Details.Select(d => new
                {
                    field = d.Field,
                    issue = d.Issue,
                    description = d.Description,
                    location = d.Location
                }).ToList()
            });
            return;
        }

        if (exception is DuplicateException duplicationException)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Conflict;
            await WriteJsonAsync(context, new ErrorDetails
            {
                StatusCode = context.Response.StatusCode,
                Message = duplicationException.Message
            });
            return;
        }

        context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
        await WriteJsonAsync(context, new ErrorDetails
        {
            StatusCode = context.Response.StatusCode,
            Message = exception.Message
        });
    }

    private static int MapPayPalStatus(PayPalApiException exception)
    {
        if (exception.HasIssue("PAYER_ACTION_REQUIRED"))
        {
            return StatusCodes.Status422UnprocessableEntity;
        }
        return exception.PayPalStatusCode switch
        {
            400 => StatusCodes.Status400BadRequest,
            404 => StatusCodes.Status404NotFound,
            409 => StatusCodes.Status409Conflict,
            422 => StatusCodes.Status422UnprocessableEntity,
            _ => StatusCodes.Status502BadGateway
        };
    }

    private static async Task WriteJsonAsync(HttpContext context, object payload)
    {
        await context.Response.WriteAsync(JsonSerializer.Serialize(payload, JsonOptions));
    }
}
