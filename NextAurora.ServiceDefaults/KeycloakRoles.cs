using System.Security.Claims;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace NextAurora.ServiceDefaults;

/// <summary>
/// Copies Keycloak's realm roles into role claims, so <c>RequireRole("seller")</c> and
/// <c>User.IsInRole("seller")</c> work.
///
/// <para>
/// Keycloak puts the roles one level down in the token: <c>"realm_access": {"roles": ["seller"]}</c>.
/// .NET turns that into ONE claim named <c>realm_access</c> whose value is the JSON text. It never
/// looks inside, so <c>RoleClaimType = "realm_access.roles"</c> matches nothing and every role check
/// answers no.
/// </para>
/// </summary>
public static class KeycloakRoles
{
    /// <summary>The realm role that may create and change products. See <c>nextaurora-realm.json</c>.</summary>
    public const string Seller = "seller";

    /// <summary>
    /// Runs once per request, after the signature, issuer, audience and lifetime of the token were
    /// checked. A token without roles, or with the claim in another shape, simply gets no role: the
    /// caller is signed in and every role check still answers no.
    /// </summary>
    public static void AddRoleClaims(ClaimsPrincipal? principal, SecurityToken token)
    {
        // Read from the token, not from the claim: .NET makes one claim per entry of an array, so
        // [{"roles": ["seller"]}] would look like the object that Keycloak sends.
        if (principal?.Identity is not ClaimsIdentity identity
            || token is not JsonWebToken jwt
            || !jwt.TryGetPayloadValue<JsonElement>("realm_access", out var realmAccess)
            || realmAccess.ValueKind != JsonValueKind.Object
            || !realmAccess.TryGetProperty("roles", out var roles)
            || roles.ValueKind != JsonValueKind.Array)
            return;

        foreach (var role in roles.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String))
            identity.AddClaim(new Claim(identity.RoleClaimType, role.GetString()!));
    }
}
