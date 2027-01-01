using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CatalogService.Tests.Integration;

/// <summary>
/// Always-succeeds authentication handler, registered as the default scheme by
/// <see cref="CatalogApiFactory"/> in <c>ConfigureTestServices</c>. Real CatalogService auth is
/// JWT Bearer against Keycloak — irrelevant to what these tests exercise (caching, persistence,
/// concurrency tokens). The handler stamps a fixed authenticated principal so the product write
/// endpoints are reachable without standing up an identity provider.
///
/// <para>
/// The principal has the seller role, unless the request names another one in
/// <see cref="RoleHeader"/>. How the role gets out of a real Keycloak token is covered by
/// <c>KeycloakRolesTests</c>.
/// </para>
/// </summary>
public sealed class TestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";

    /// <summary>Request header with the role to sign in with, instead of seller.</summary>
    public const string RoleHeader = "X-Test-Role";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        Claim[] claims =
        [
            new(ClaimTypes.NameIdentifier, "test-seller"),
            new("preferred_username", "test-seller"),
            new(ClaimTypes.Role, Request.Headers.TryGetValue(RoleHeader, out var role) ? role.ToString() : "seller"),
        ];
        var identity = new ClaimsIdentity(claims, SchemeName);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
