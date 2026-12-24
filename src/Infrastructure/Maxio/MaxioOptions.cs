using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }

    public void ConfigureClient(HttpClient client)
    {
        var url = BaseUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            if (!Regex.IsMatch(Subdomain ?? "", @"\A[a-zA-Z0-9-]{1,63}\z"))
                throw new BillingException(BillingFailure.Unavailable);

            url = $"https://{Subdomain}.chargify.com";
        }

        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https") ||
            address.UserInfo != "" || address.Query != "" || address.Fragment != "")
            throw new BillingException(BillingFailure.Unavailable);

        // Treat the entire override path as the API root, even without a final slash.
        client.BaseAddress = new Uri(url.EndsWith('/') ? url : url + "/");
        client.Timeout = TimeSpan.FromSeconds(15);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:x"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }
}
