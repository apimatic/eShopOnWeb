using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? BaseUrl { get; set; }
    public string? ProductFamilyHandle { get; set; }

    public void ConfigureClient(HttpClient client)
    {
        var address = BaseUrl;
        if (string.IsNullOrWhiteSpace(address))
        {
            if (!Regex.IsMatch(Subdomain ?? "", @"\A[a-zA-Z0-9-]{1,63}\z"))
                throw new BillingException(BillingFailure.Unavailable);

            address = $"https://{Subdomain}.chargify.com";
        }

        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "")
            throw new BillingException(BillingFailure.Unavailable);

        client.BaseAddress = uri;
        client.Timeout = TimeSpan.FromSeconds(15);
        client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:x")));
    }
}
