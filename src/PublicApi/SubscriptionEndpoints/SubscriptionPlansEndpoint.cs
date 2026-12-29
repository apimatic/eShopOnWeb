using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the plans offered for the configured Maxio product family.</summary>
public class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionPlansEndpoint.Request, MaxioSubscriptionService>
{
    public class Request : BaseRequest
    {
        public CancellationToken Ct { get; set; }
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioSubscriptionService service, CancellationToken ct) =>
                await HandleAsync(new Request { Ct = ct }, service))
            .Produces<PlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(Request request, MaxioSubscriptionService service) =>
        SubscriptionResults.Run(async () =>
        {
            var (plans, truncated) = await service.ListPlansAsync(request.Ct);
            return Results.Ok(new PlansResponse(request.CorrelationId()) { Plans = plans, Truncated = truncated });
        });
}
