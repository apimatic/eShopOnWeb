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
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public void ConfigureClient(HttpClient client)
    {
        var url = BaseUrl;
        if (string.IsNullOrWhiteSpace(url) && Subdomain != null &&
            Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9-]{1,63}\z"))
        {
            url = $"https://{Subdomain}.chargify.com/";
        }

        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == Uri.UriSchemeHttps || (uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)) ||
            uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "")
        {
            // A missing billing configuration must not disable the one-time checkout.
            throw new BillingException(BillingFailure.Unavailable);
        }

        client.BaseAddress = uri;
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:X")));
    }
}
