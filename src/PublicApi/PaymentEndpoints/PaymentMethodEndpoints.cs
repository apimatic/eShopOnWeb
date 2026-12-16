using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreatePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpRequest http, ClaimsPrincipal user, ISavedCardService service, CancellationToken cancellationToken) =>
            {
                var body = await PaymentRequestParser.ReadJsonBodyAsync(http, cancellationToken);
                var card = PaymentRequestParser.ParseSaveCard(body);
                var buyerId = PaymentRequestParser.GetUserName(user);
                var result = await service.SaveCardAsync(buyerId, card, cancellationToken);
                var response = new CreatePaymentMethodResponse
                {
                    PaymentMethodId = result.PaymentMethodId,
                    Brand = result.Brand,
                    Last4 = result.Last4,
                    Expiry = result.Expiry,
                    CardholderName = result.CardholderName,
                    CreatedAt = result.CreatedAt
                };
                return Results.Created($"api/payment-methods/{result.PaymentMethodId}", response);
            })
            .Produces<CreatePaymentMethodResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISavedCardService service, CancellationToken cancellationToken) =>
            {
                var buyerId = PaymentRequestParser.GetUserName(user);
                var cards = await service.ListCardsAsync(buyerId, cancellationToken);
                var response = new ListPaymentMethodsResponse
                {
                    PaymentMethods = cards.ToList(),
                    Count = cards.Count
                };
                return Results.Ok(response);
            })
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentMethodEndpoints");
    }
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, ClaimsPrincipal user, ISavedCardService service, CancellationToken cancellationToken) =>
            {
                var buyerId = PaymentRequestParser.GetUserName(user);
                await service.DeleteCardAsync(buyerId, paymentMethodId, cancellationToken);
                return Results.NoContent();
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("PaymentMethodEndpoints");
    }
}
