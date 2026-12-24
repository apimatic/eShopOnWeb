using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioOptions
{
    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public void ConfigureClient(HttpClient client)
    {
        var address = BaseUrl;
        if (string.IsNullOrWhiteSpace(address))
        {
            if (Uri.CheckHostName(Subdomain) != UriHostNameType.Dns || Subdomain.Contains('.'))
                throw new BillingException(BillingFailure.Unavailable);

            address = $"https://{Subdomain}.chargify.com/";
        }

        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.UserInfo != "" ||
            uri.Query != "" || uri.Fragment != "" ||
            !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            throw new BillingException(BillingFailure.Unavailable);

        client.BaseAddress = uri;
        client.Timeout = TimeSpan.FromSeconds(15);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:x"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }
}
