using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class AdminBookStudioClassRequest : BaseRequest
{
    /// <summary>The shopper eShop user name (e-mail).</summary>
    public string? Shopper { get; set; }

    public int? ClassId { get; set; }

    /// <summary>Optional: the class start time, which narrows the search for it.</summary>
    public DateTimeOffset? StartTime { get; set; }
}

/// <summary>
/// Places a shopper in any class of the timetable (front desk)
/// </summary>
public class AdminBookStudioClassEndpoint : IEndpoint<IResult, AdminBookStudioClassRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminBookStudioClassRequest request, StudioBookingService bookings) =>
            {
                return await HandleAsync(request, bookings);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(AdminBookStudioClassRequest request, StudioBookingService bookings) =>
        StudioResults.RunAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(request.Shopper)) throw StudioException.BadRequest("'shopper' is required.");
            if (request.ClassId is null) throw StudioException.BadRequest("'classId' is required.");
            return Results.Ok(await bookings.BookClassForShopperAsync(request.Shopper, request.ClassId.Value, request.StartTime));
        });
}
