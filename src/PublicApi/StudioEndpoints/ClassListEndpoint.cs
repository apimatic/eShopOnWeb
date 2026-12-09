using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class ClassListRequest : BaseRequest
{
    public string UserName { get; init; } = string.Empty;
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Lists the studio's classes a shopper can attend, for a range of days (default: today and the next 7 days).
/// </summary>
public class ClassListEndpoint : IEndpoint<IResult, ClassListRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, DateOnly? from, DateOnly? to, StudioService service, CancellationToken ct) =>
            {
                return await HandleAsync(new ClassListRequest { UserName = user.Identity?.Name ?? string.Empty, From = from, To = to, Cancellation = ct }, service);
            })
            .Produces<StudioClassListDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ClassListRequest request, StudioService service) =>
        Results.Ok(await service.ListClassesAsync(request.UserName, request.From, request.To, request.Cancellation));
}
