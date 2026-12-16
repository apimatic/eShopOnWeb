using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class PaymentMethodResponse
{
    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public string? Alias { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class ListPaymentMethodsResponse : BaseResponse
{
    public List<PaymentMethodResponse> PaymentMethods { get; set; } = new();
}

public static class PaymentMethodResponseMapper
{
    public static PaymentMethodResponse Map(PaymentMethod paymentMethod)
    {
        return new PaymentMethodResponse
        {
            PaymentMethodId = paymentMethod.Id,
            Brand = paymentMethod.Brand,
            Last4 = paymentMethod.Last4,
            Expiry = paymentMethod.Expiry,
            CardholderName = paymentMethod.CardholderName,
            Alias = paymentMethod.Alias,
            CreatedAt = paymentMethod.CreatedAt
        };
    }

    public static List<PaymentMethodResponse> MapList(IReadOnlyList<PaymentMethod> paymentMethods)
    {
        return paymentMethods.Select(Map).ToList();
    }
}
