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

public class SlotListRequest : BaseRequest
{
    public int? SessionTypeId { get; init; }
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Lists the times a session of one type can start on each day between two dates (trainer availability is not considered).
/// </summary>
public class SlotListEndpoint : IEndpoint<IResult, SlotListRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioService service, CancellationToken ct) =>
            {
                return await HandleAsync(new SlotListRequest { SessionTypeId = sessionTypeId, From = from, To = to, Cancellation = ct }, service);
            })
            .Produces<StudioSlotListDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(SlotListRequest request, StudioService service) =>
        Results.Ok(await service.ListSlotsAsync(request.SessionTypeId, request.From, request.To, request.Cancellation));
}
