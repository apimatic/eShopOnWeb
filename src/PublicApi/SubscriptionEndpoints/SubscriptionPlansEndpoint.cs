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
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionPlansEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet(
                "api/subscription-plans",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int? page, SubscriptionBillingService billingService) =>
                    await HandleAsync(billingService, page ?? 1))
            .Produces<SubscriptionPlansResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionBillingService billingService)
    {
        var page = _httpContextAccessor.HttpContext?.Request.Query["page"];
        return await HandleAsync(billingService, int.TryParse(page, out var parsedPage) ? parsedPage : 1);
    }

    private async Task<IResult> HandleAsync(SubscriptionBillingService billingService, int page)
    {
        var callerToken = _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        budget.CancelAfter(RequestBudget);

        try
        {
            return Results.Ok(await billingService.ListPlansAsync(page, budget.Token));
        }
        catch (ArgumentOutOfRangeException)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "The page value is invalid.");
        }
        catch (MaxioBillingFailureException exception)
        {
            return SubscriptionEndpointErrors.FromMaxioFailure(exception);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            return SubscriptionEndpointErrors.DeadlineExceeded();
        }
    }
}
