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
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }

    public void ConfigureClient(HttpClient client)
    {
        var address = BaseUrl;
        if (string.IsNullOrWhiteSpace(address) && Regex.IsMatch(Subdomain ?? "", @"\A[a-zA-Z0-9-]+\z"))
        {
            address = $"https://{Subdomain}.chargify.com";
        }

        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "")
        {
            throw new BillingException(BillingFailure.Unavailable);
        }

        // Treat a configured path prefix as a directory, not a file to replace.
        client.BaseAddress = address.EndsWith('/') ? uri : new Uri(address + "/");
        client.Timeout = TimeSpan.FromSeconds(30);
        client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:X"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }
}
