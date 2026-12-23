using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the caller to a plan
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    private const int MaxFieldLength = 100;
    private const string DefaultLastName = "Shopper";
    internal const int RetryAfterSeconds = 5;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager,
                ISubscriptionService subscriptionService, HttpContext httpContext) =>
            {
                return await HandleAsync(request, user, userManager, subscriptionService, httpContext);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ClaimsPrincipal user,
        UserManager<ApplicationUser> userManager, ISubscriptionService subscriptionService, HttpContext httpContext)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        var productHandle = request.ProductHandle?.Trim();
        if (string.IsNullOrEmpty(productHandle))
        {
            return BadRequest("productHandle is required. Use the handle of a plan returned by GET api/subscription-plans.");
        }

        if (productHandle.Length > MaxFieldLength || request.FirstName?.Length > MaxFieldLength || request.LastName?.Length > MaxFieldLength)
        {
            return BadRequest($"productHandle, firstName and lastName may be at most {MaxFieldLength} characters long.");
        }

        // Who is subscribing comes from the token, never from the request body.
        var userName = user.Identity?.Name;
        var account = string.IsNullOrWhiteSpace(userName) ? null : await userManager.FindByNameAsync(userName);
        if (account is null)
        {
            return Results.Unauthorized();
        }

        var email = string.IsNullOrWhiteSpace(account.Email) ? userName! : account.Email;
        var buyer = new BillingBuyer(
            BuyerId: userName!,
            Email: email,
            FirstName: FirstNonBlank(request.FirstName, LocalPart(email)),
            LastName: FirstNonBlank(request.LastName, DefaultLastName));

        var result = await subscriptionService.SubscribeAsync(buyer, productHandle, httpContext.RequestAborted);

        response.Subscription = result.Subscription?.ToDto();
        switch (result.Outcome)
        {
            case SubscribeOutcome.Created:
                response.Status = CreateSubscriptionResponse.StatusCreated;
                return Results.Created("api/my-subscriptions", response);

            case SubscribeOutcome.AlreadySubscribed:
                response.Status = CreateSubscriptionResponse.StatusExisting;
                response.Message = "You are already subscribed to this plan; no new subscription was created.";
                return Results.Ok(response);

            default:
                response.Status = CreateSubscriptionResponse.StatusPending;
                response.Message = "Your subscription request is still being confirmed with the billing provider. " +
                                   "Repeat the same request shortly to get the result; it will not create a duplicate.";
                httpContext.Response.Headers.RetryAfter = RetryAfterSeconds.ToString();
                return Results.Accepted("api/my-subscriptions", response);
        }
    }

    private static IResult BadRequest(string message) =>
        Results.Content(
            new ErrorDetails { StatusCode = StatusCodes.Status400BadRequest, Message = message }.ToString(),
            "application/json",
            statusCode: StatusCodes.Status400BadRequest);

    private static string FirstNonBlank(string? preferred, string fallback) =>
        string.IsNullOrWhiteSpace(preferred) ? fallback : preferred.Trim();

    private static string LocalPart(string email)
    {
        var at = email.IndexOf('@');
        return at > 0 ? email[..at] : email;
    }
}
