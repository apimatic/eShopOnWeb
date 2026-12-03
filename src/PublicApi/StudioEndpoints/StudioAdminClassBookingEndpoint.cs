using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioAdminClassBookingRequest(AdminClassBookingBody Body, CancellationToken Ct);

/// <summary>A front-desk operator places a shopper in any class on the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint<IResult, StudioAdminClassBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminClassBookingBody body, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioAdminClassBookingRequest(body, ct), service))
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioAdminClassBookingRequest request, StudioService service)
    {
        if (string.IsNullOrWhiteSpace(request.Body.Shopper))
            throw new StudioException(400, "shopper-required", "shopper is required.");
        var booking = await service.BookClassAsync(request.Body.Shopper, true, request.Body.ClassId, request.Body.Profile, request.Ct);
        return Results.Json(booking, statusCode: StatusCodes.Status201Created);
    }
}
