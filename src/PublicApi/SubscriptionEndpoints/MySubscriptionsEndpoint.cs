using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (HttpContext context, IMaxioBillingService billingService) => await HandleAsync(context, billingService))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<MySubscriptionDto[]>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext context, IMaxioBillingService billingService)
    {
        var user = await ResolveUserAsync(context);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            return Results.Ok(await billingService.GetMySubscriptionsAsync(user, context.RequestAborted));
        }
        catch (MaxioApiError)
        {
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "The subscription billing service could not complete the request.");
        }
        catch (HttpRequestException)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "The subscription billing service is unavailable.");
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "The subscription billing service timed out.");
        }
    }

    internal static Task<ApplicationUser?> ResolveUserAsync(HttpContext context)
    {
        var username = context.User.Identity?.Name;
        return string.IsNullOrWhiteSpace(username)
            ? Task.FromResult<ApplicationUser?>(null)
            : context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>().FindByNameAsync(username);
    }
}
