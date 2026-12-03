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

/// <summary>Lists the studio's classes a shopper can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, DateOnly? from, DateOnly? to) =>
                StudioRunner.RunAsync(http, ct => studio.ListClassesAsync(from, to, ct), r => Results.Ok(r)))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a one-to-one session can start, trainer free or not.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, int? sessionTypeId, DateOnly? from, DateOnly? to) =>
                StudioRunner.RunAsync(http, ct => studio.ListSlotsAsync(sessionTypeId, from, to, ct), r => Results.Ok(r)))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, StudioClassBookingRequest request) =>
            {
                var user = StudioRunner.Caller(http);
                if (user == null) return StudioRunner.FailAsync(401, "Not signed in.");
                if (request.ClassId <= 0) return StudioRunner.FailAsync(400, "'classId' is required.");
                return StudioRunner.RunAsync(http, ct => studio.BookClassAsync(user, request.ClassId, request.Client, false, ct),
                    r => Results.Json(r, statusCode: StatusCodes.Status201Created));
            })
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, StudioAppointmentBookingRequest request) =>
            {
                var user = StudioRunner.Caller(http);
                if (user == null) return StudioRunner.FailAsync(401, "Not signed in.");
                if (request.SessionTypeId <= 0) return StudioRunner.FailAsync(400, "'sessionTypeId' is required.");
                if (request.StartTime == default) return StudioRunner.FailAsync(400, "'startTime' is required.");
                return StudioRunner.RunAsync(http, ct => studio.BookAppointmentAsync(user, request, ct),
                    r => Results.Json(r, statusCode: StatusCodes.Status201Created));
            })
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, long bookingId) =>
            {
                var user = StudioRunner.Caller(http);
                if (user == null) return StudioRunner.FailAsync(401, "Not signed in.");
                return StudioRunner.RunAsync(http, ct => studio.CancelClassAsync(user, bookingId, ct), r => Results.Ok(r));
            })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, long bookingId) =>
            {
                var user = StudioRunner.Caller(http);
                if (user == null) return StudioRunner.FailAsync(401, "Not signed in.");
                return StudioRunner.RunAsync(http, ct => studio.CancelAppointmentAsync(user, bookingId, ct), r => Results.Ok(r));
            })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio) =>
                StudioRunner.RunAsync(http, ct => studio.ListTrainersAsync(ct), r => Results.Ok(r)))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: place a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, StudioAdminClassBookingRequest request) =>
            {
                if (string.IsNullOrWhiteSpace(request.Shopper)) return StudioRunner.FailAsync(400, "'shopper' is required.");
                if (request.ClassId <= 0) return StudioRunner.FailAsync(400, "'classId' is required.");
                return StudioRunner.RunAsync(http, ct => studio.BookClassAsync(request.Shopper.Trim(), request.ClassId, request.Client, true, ct),
                    r => Results.Json(r, statusCode: StatusCodes.Status201Created));
            })
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}
