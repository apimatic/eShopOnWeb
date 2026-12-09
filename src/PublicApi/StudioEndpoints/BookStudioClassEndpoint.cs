using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class BookStudioClassRequest : BaseRequest
{
    public int? ClassId { get; set; }

    /// <summary>Optional: the class start time, which narrows the search for it.</summary>
    public DateTimeOffset? StartTime { get; set; }

    /// <summary>Required with a shopper's first booking.</summary>
    public NewStudioClientDetails? NewClient { get; set; }
}

/// <summary>
/// Books the signed-in shopper into a class
/// </summary>
public class BookStudioClassEndpoint : IEndpoint<IResult, BookStudioClassRequest, StudioBookingService, ClaimsPrincipal>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookStudioClassRequest request, StudioBookingService bookings, ClaimsPrincipal user) =>
            {
                return await HandleAsync(request, bookings, user);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(BookStudioClassRequest request, StudioBookingService bookings, ClaimsPrincipal user) =>
        StudioResults.RunAsync(async () =>
        {
            if (request.ClassId is null) throw StudioException.BadRequest("'classId' is required.");
            return Results.Ok(await bookings.BookClassAsync(StudioResults.CallerName(user), request.ClassId.Value, request.StartTime, request.NewClient));
        });
}
