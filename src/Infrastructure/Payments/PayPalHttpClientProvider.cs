using System;
using System.Net.Http;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public sealed class PayPalHttpClientProvider
{
    public PayPalHttpClientProvider()
    {
        Client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(60)
        };
    }

    public HttpClient Client { get; }
}
