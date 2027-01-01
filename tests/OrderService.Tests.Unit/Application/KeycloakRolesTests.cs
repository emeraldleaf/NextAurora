using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace OrderService.Tests.Unit.Application;

/// <summary>
/// A signed token goes through the real JWT bearer setup of ServiceDefaults, and the test asks what
/// an endpoint would ask: is this caller in the role? Only the signing key is ours, where Keycloak's
/// would be. A test on the options alone stayed green for months while every role check answered no.
/// </summary>
public class KeycloakRolesTests
{
    private const string Issuer = "https://keycloak.test/realms/nextaurora";

    [Theory]
    [InlineData("""{"roles":["seller"]}""", true)]
    [InlineData("""{"roles":["buyer","seller"]}""", true)]
    [InlineData("""{"roles":["buyer"]}""", false)]
    [InlineData("""{"roles":["Seller"]}""", false)]
    [InlineData("""{"roles":[]}""", false)]
    [InlineData("""{"roles":"seller"}""", false)]
    [InlineData("""{"roles":[{"name":"seller"}]}""", false)]
    [InlineData("""{"groups":["seller"]}""", false)]
    [InlineData("""["seller"]""", false)]
    [InlineData("""[["seller"]]""", false)]
    [InlineData("""[{"roles":["seller"]}]""", false)]
    [InlineData("42", false)]
    [InlineData("null", false)]
    [InlineData("\"seller\"", false)]
    [InlineData(null, false)]
    public async Task A_role_counts_only_where_Keycloak_puts_it(string? realmAccess, bool isSeller)
    {
        // ARRANGE — A token as Keycloak signs it, with realm_access in the given shape. A token
        // without roles, or with another shape, must not be an error: the caller is signed in.
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test-key" };
        using var host = BuildHost(key);
        var context = new DefaultHttpContext { RequestServices = host.Services };
        context.Request.Headers.Authorization = $"Bearer {SignToken(key, realmAccess)}";

        // ACT — What UseAuthentication() does for each request.
        var result = await context.AuthenticateAsync();

        // ASSERT — Two invariants:
        //  1) The token is accepted in every case, so a "no" below comes from the role.
        //  2) The caller is a seller only when the realm role says so, spelled exactly like that.
        result.Succeeded.Should().BeTrue(result.Failure?.ToString());
        result.Principal!.IsInRole("seller").Should().Be(isSeller);
    }

    private static string SignToken(RsaSecurityKey key, string? realmAccess)
    {
        var access = realmAccess is null ? "" : $", \"realm_access\": {realmAccess}";
        var expires = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var payload = $$"""{"iss": "{{Issuer}}", "aud": "nextaurora-api", "sub": "user-1", "exp": {{expires}}{{access}}}""";
        return new JsonWebTokenHandler().CreateToken(payload, new SigningCredentials(key, SecurityAlgorithms.RsaSha256));
    }

    private static IHost BuildHost(RsaSecurityKey key)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Authentication:Authority"] = Issuer,
        });
        builder.AddServiceDefaults();

        // What the service normally downloads from Keycloak: the issuer and the signing keys.
        var metadata = new OpenIdConnectConfiguration { Issuer = Issuer };
        metadata.SigningKeys.Add(key);
        builder.Services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o => o.Configuration = metadata);
        return builder.Build();
    }
}
