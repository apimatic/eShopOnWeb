using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionEndpoints(ILogger<SubscriptionEndpoints> logger)
    : IEndpoint<IResult, SubscribeRequest, SubscriptionService, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("api")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints");

        group.MapGet("subscription-plans", (SubscriptionService service, HttpContext context) =>
            ExecuteAsync(context, async ct => Results.Ok(new PlansResponse(await service.PlansAsync(ct)))))
            .Produces<PlansResponse>();

        group.MapPost("subscriptions", HandleAsync)
            .Produces<SubscribeResponse>().ProducesProblem(400).ProducesProblem(409).ProducesProblem(422);

        group.MapGet("my-subscriptions", (SubscriptionService service, HttpContext context) =>
            ExecuteAsync(context, async ct =>
            {
                var user = await service.ShopperAsync(context.User);
                if (user == null)
                    return Results.Unauthorized();

                return Results.Ok(new MySubscriptionsResponse(await service.MineAsync(user, ct)));
            })).Produces<MySubscriptionsResponse>();
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, SubscriptionService service, HttpContext context) =>
        ExecuteAsync(context, async ct =>
        {
            if (string.IsNullOrWhiteSpace(request.PlanHandle))
                return Results.Problem(statusCode: 400, title: "A planHandle is required.");

            var user = await service.ShopperAsync(context.User);
            if (user == null)
                return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(user.Email))
                return Results.Problem(statusCode: 422, title: "Your account needs an email address to subscribe.");

            var subscription = await service.SubscribeAsync(user, request.PlanHandle, ct);
            return subscription == null
                ? Results.Problem(statusCode: 400, title: "Select an available plan.")
                : Results.Ok(new SubscribeResponse(subscription));
        });

    private async Task<IResult> ExecuteAsync(HttpContext context, Func<CancellationToken, Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            return await action(budget.Token);
        }
        catch (BillingPendingException)
        {
            context.Response.Headers.RetryAfter = "5";
            return Results.Problem(statusCode: 409, title: "Enrollment is pending confirmation. Check your subscriptions.");
        }
        catch (Exception ex)
        {
            // The host's general exception middleware echoes exception messages.
            // Keep provider payloads, credentials, customer details and database errors private.
            logger.LogWarning("Billing request {Endpoint} ({TraceId}) encountered {Failure} with status {Status}",
                context.Request.Path, context.TraceIdentifier, ex.GetType().Name, (ex as ApiException)?.StatusCode);
            var (status, title) = ex switch
            {
                ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponseModel(out _) =>
                    (422, "The billing provider could not accept your account details."),
                ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out _) =>
                    (422, "The billing provider declined enrollment in this plan."),
                SdkTimeoutException or OperationCanceledException => (504, "Billing request timed out."),
                SdkConnectionException or ApiException { StatusCode: HttpStatusCode.TooManyRequests } =>
                    (503, "Billing is temporarily unavailable."),
                SdkException or InvalidBillingResponseException => (502, "Could not verify the billing response."),
                _ => (500, "Could not process the billing request.")
            };
            return Results.Problem(statusCode: status, title: title);
        }
    }
}
