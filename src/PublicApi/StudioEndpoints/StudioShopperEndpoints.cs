using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>List the studio's classes shoppers can attend (default: today and the following 7 days)</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, StudioService studio, CancellationToken ct) =>
            {
                using var budget = MindbodyGateway.StartBudget(ct);
                try
                {
                    var response = new ListStudioClassesResponse(Guid.NewGuid());
                    response.Classes.AddRange(await studio.ListClassesAsync(from, to, budget.Token));
                    return Results.Ok(response);
                }
                catch (StudioException ex) { return StudioResults.Failure(ex); }
            })
            .Produces<ListStudioClassesResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>List the times a session of one type can start on each day between two dates</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
            {
                using var budget = MindbodyGateway.StartBudget(ct);
                try
                {
                    var (id, slots) = await studio.ListSlotsAsync(sessionTypeId, from, to, budget.Token);
                    var response = new ListStudioSlotsResponse(Guid.NewGuid()) { SessionTypeId = id };
                    response.Slots.AddRange(slots);
                    return Results.Ok(response);
                }
                catch (StudioException ex) { return StudioResults.Failure(ex); }
            })
            .Produces<ListStudioSlotsResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Book the signed-in shopper into a class</summary>
public class StudioClassBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookClassRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                using var budget = MindbodyGateway.StartBudget(ct);
                try { return Results.Ok(await studio.BookClassAsync(user.Identity?.Name, request, budget.Token)); }
                catch (StudioException ex) { return StudioResults.Failure(ex); }
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Book the signed-in shopper into a one-to-one session</summary>
public class StudioAppointmentBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookAppointmentRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                using var budget = MindbodyGateway.StartBudget(ct);
                try { return Results.Ok(await studio.BookAppointmentAsync(user.Identity?.Name, request, budget.Token)); }
                catch (StudioException ex) { return StudioResults.Failure(ex); }
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancel the signed-in shopper's own class booking</summary>
public class StudioClassBookingDeleteEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                using var budget = MindbodyGateway.StartBudget(ct);
                try { return Results.Ok(await studio.CancelClassBookingAsync(user.Identity?.Name, bookingId, budget.Token)); }
                catch (StudioException ex) { return StudioResults.Failure(ex); }
            })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancel the signed-in shopper's own session booking</summary>
public class StudioAppointmentBookingDeleteEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                using var budget = MindbodyGateway.StartBudget(ct);
                try { return Results.Ok(await studio.CancelAppointmentBookingAsync(user.Identity?.Name, bookingId, budget.Token)); }
                catch (StudioException ex) { return StudioResults.Failure(ex); }
            })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}
