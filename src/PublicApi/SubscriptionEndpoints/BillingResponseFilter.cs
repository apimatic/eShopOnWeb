using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingResponseFilter(IHostEnvironment environment, JwtSigningKey signingKey) : IAsyncActionFilter
{
    public const string ShopperPolicy = "SubscriptionShopper";

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        if (signingKey.IsDemoKey && !environment.IsDevelopment())
        {
            context.Result = Problem(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");
            return;
        }

        var executed = await next();
        if (executed.Exception is SubscriptionBillingException failure)
        {
            executed.ExceptionHandled = true;
            executed.Result = failure.Failure switch
            {
                BillingFailure.Unavailable => Problem(StatusCodes.Status503ServiceUnavailable, "Subscription billing is temporarily unavailable."),
                BillingFailure.CustomerNameRequired => Problem(StatusCodes.Status400BadRequest, "First and last name are required for the first subscription."),
                BillingFailure.EnrollmentRejected => Problem(StatusCodes.Status422UnprocessableEntity, "Billing declined the enrollment."),
                _ => Problem(StatusCodes.Status502BadGateway, "Billing could not complete the request.")
            };
        }
    }

    private static ObjectResult Problem(int status, string title) => new(new ProblemDetails { Status = status, Title = title })
    {
        StatusCode = status,
        ContentTypes = { "application/problem+json" }
    };
}
