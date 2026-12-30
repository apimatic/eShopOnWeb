using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context,
                SubscriptionBillingService billingService,
                CancellationToken cancellationToken) =>
            {
                using var deadline = CreateDeadline(cancellationToken);
                try
                {
                    var plans = await billingService.GetPlansAsync(deadline.Token);
                    return Results.Ok(plans);
                }
                catch (SubscriptionBillingException exception)
                {
                    return Results.Problem(exception.Message, statusCode: exception.StatusCode);
                }
                catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
                {
                    return Results.Problem("The billing provider did not respond in time.", statusCode: 504);
                }
            })
            .Produces<SubscriptionPlansResponse>()
            .ProducesProblem(502)
            .ProducesProblem(504)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionBillingService billingService)
    {
        var plans = await billingService.GetPlansAsync(CancellationToken.None);
        return Results.Ok(plans);
    }

    private static CancellationTokenSource CreateDeadline(CancellationToken requestToken)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        return deadline;
    }
}
