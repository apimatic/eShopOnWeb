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
/// Places a shopper in any class of the timetable (front desk)
/// </summary>
public class AdminBookStudioClassEndpoint : IEndpoint<IResult, AdminBookStudioClassRequest, StudioServices>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            ([FromBody] AdminBookStudioClassBody? body, ClaimsPrincipal user, StudioServices services, CancellationToken ct) =>
            {
                var request = new AdminBookStudioClassRequest { Body = body };
                request.UserName = StudioHttp.UserName(user);
                request.Cancellation = ct;
                return await HandleAsync(request, services);
            })
            .Produces<object>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(AdminBookStudioClassRequest request, StudioServices services)
    {
        return await StudioHttp.RunAsync(request.Cancellation, services.Logger, async ct =>
        {
            var body = request.Body;
            if (string.IsNullOrWhiteSpace(body?.Shopper)) return StudioHttp.Error(400, "shopper is required.");
            if (body.ClassId is not > 0) return StudioHttp.Error(400, "classId is required.");
            var shopper = await services.Clients.ResolveShopperAsync(body.Shopper, ct);
            var booking = await services.Bookings.BookClassAsync(shopper, body.ClassId.Value, body, true, ct);
            return Results.Ok(new StudioBookingResponse(request.CorrelationId(), booking));
        });
    }
}
