using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Lists every trainer with all their contact details (front desk)
/// </summary>
public class ListStudioTrainersEndpoint : IEndpoint<IResult, ListStudioTrainersRequest, StudioServices>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, StudioServices services, CancellationToken ct) =>
            {
                var request = new ListStudioTrainersRequest();
                request.UserName = StudioHttp.UserName(user);
                request.Cancellation = ct;
                return await HandleAsync(request, services);
            })
            .Produces<object>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ListStudioTrainersRequest request, StudioServices services)
    {
        return await StudioHttp.RunAsync(request.Cancellation, services.Logger, async ct =>
        {
            var result = await services.Catalog.ListTrainersAsync(ct);
            var response = new ListStudioTrainersResponse(request.CorrelationId()) { Truncated = result.Truncated };
            response.Trainers.AddRange(result.Trainers);
            return Results.Ok(response);
        });
    }
}
