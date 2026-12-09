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

/// <summary>A front-desk operator places a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint<IResult, StudioAdminClassBookingEndpoint.Request, StudioService>
{
    public class Body
    {
        /// <summary>The shopper eShop user name.</summary>
        public string? Shopper { get; set; }
        public int ClassId { get; set; }
        /// <summary>Needed only when the shopper is not a studio client yet.</summary>
        public NewClientDetails? Client { get; set; }
    }

    public record Request(Body Body, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (Body body, StudioService service, CancellationToken ct) =>
            {
                if (body is null || string.IsNullOrWhiteSpace(body.Shopper)) throw new StudioException(400, "shopper is required.");
                if (body.ClassId <= 0) throw new StudioException(400, "classId is required.");
                return await HandleAsync(new Request(body, ct), service);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(Request request, StudioService service) =>
        Results.Ok(await service.AdminBookClassAsync(request.Body.Shopper!.Trim(), request.Body.ClassId, request.Body.Client, request.Ct));
}
