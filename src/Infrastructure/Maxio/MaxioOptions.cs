using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public void ConfigureClient(HttpClient client)
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new MaxioException(MaxioFailure.Configuration);

        var address = BaseUrl;
        if (string.IsNullOrWhiteSpace(address))
        {
            if (Subdomain == null || !Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9-]{1,63}\z"))
                throw new MaxioException(MaxioFailure.Configuration);
            address = $"https://{Subdomain}.chargify.com/";
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.UserInfo != "" ||
            uri.Query != "" || uri.Fragment != "" ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)))
            throw new MaxioException(MaxioFailure.Configuration);

        client.BaseAddress = uri;
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:X"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }
}
