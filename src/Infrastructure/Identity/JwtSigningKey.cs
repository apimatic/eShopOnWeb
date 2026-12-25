using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class JwtSigningKey
{
    public bool IsConfigured { get; }
    public byte[] Bytes { get; }

    public JwtSigningKey(IConfiguration configuration)
    {
        var key = configuration["Authentication:JwtSigningKey"];
        IsConfigured = !string.IsNullOrWhiteSpace(key) && key != AuthorizationConstants.JWT_SECRET_KEY && Encoding.UTF8.GetByteCount(key) >= 32;
        Bytes = Encoding.UTF8.GetBytes(IsConfigured ? key! : AuthorizationConstants.JWT_SECRET_KEY);
    }
}
