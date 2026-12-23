using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Turns billing failures into RFC 7807 problem responses with a status code the caller can act on. The
/// messages come from <see cref="BillingException"/>, which never carries credentials or provider payloads.
/// </summary>
public class BillingExceptionFilter : IEndpointFilter
{
    private static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(5);

    private readonly ILogger<BillingExceptionFilter> _logger;

    public BillingExceptionFilter(ILogger<BillingExceptionFilter> logger)
    {
        _logger = logger;
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (SubscriptionPlanNotFoundException exception)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status404NotFound, title: "Subscription plan not found");
        }
        catch (SubscriptionRejectedException exception)
        {
            _logger.LogInformation("The billing system rejected a subscription request: {Errors}", exception.Errors);
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status422UnprocessableEntity, title: "Subscription rejected",
                extensions: new Dictionary<string, object?> { ["errors"] = exception.Errors });
        }
        catch (BillingUnavailableException exception)
        {
            _logger.LogWarning(exception, "Subscription billing is temporarily unavailable.");
            var retryAfter = exception.RetryAfter ?? DefaultRetryAfter;
            context.HttpContext.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status503ServiceUnavailable, title: "Billing temporarily unavailable");
        }
        catch (BillingConfigurationException exception)
        {
            _logger.LogError(exception, "Subscription billing is misconfigured.");
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status503ServiceUnavailable, title: "Subscription billing is not available");
        }
        catch (BillingException exception)
        {
            _logger.LogError(exception, "The billing system returned an unusable response.");
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status502BadGateway, title: "Billing system error");
        }
    }
}
