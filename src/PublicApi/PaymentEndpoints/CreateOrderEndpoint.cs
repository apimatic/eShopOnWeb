using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Places an order from catalog items; it starts awaiting payment.</summary>
public class CreateOrderEndpoint : IEndpoint
{
    public record OrderLine(int CatalogItemId, int Quantity);
    public record ShipTo(string? Street, string? City, string? State, string? Country, string? ZipCode);
    public record CreateOrderRequest(List<OrderLine>? Items, ShipTo? ShipToAddress);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
            {
                var buyer = EndpointUser.Buyer(user);
                if (request.Items is null || request.Items.Count == 0)
                    throw new PaymentException(400, "invalid_request", "items is required.");
                var s = request.ShipToAddress;
                var address = s is null ? null : new Address(s.Street ?? "n/a", s.City ?? "n/a", s.State ?? "n/a", s.Country ?? "n/a", s.ZipCode ?? "n/a");
                var view = await service.PlaceOrderAsync(buyer, request.Items.Select(i => new OrderLineInput(i.CatalogItemId, i.Quantity)).ToList(), address, ct);
                return Results.Created($"api/my-orders#{view.OrderId}", view);
            })
            .Produces<OrderView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }
}
