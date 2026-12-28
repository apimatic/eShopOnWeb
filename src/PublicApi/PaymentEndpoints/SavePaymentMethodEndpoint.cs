using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class SavePaymentMethodRequest : CardInput
{
    /// <summary>Card details may be nested here or sent flat on the body.</summary>
    public CardInput? Card { get; set; }
}

/// <summary>Vaults a card for the signed-in shopper. The response only describes it (brand, last four).</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, HttpRequest http, ClaimsPrincipal user, PaymentMethodService service) =>
            {
                var saved = await service.SaveAsync(Caller.BuyerId(user), request.Card ?? request, http.Headers["Idempotency-Key"].ToString());
                return Results.Created($"api/payment-methods/{saved.PaymentMethodId}", saved);
            })
            .Produces<PaymentMethodView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }
}
