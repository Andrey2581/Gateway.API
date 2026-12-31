using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Gateway.Api.Sessions;

// O que fica guardado no Redis. O navegador só conhece o código aleatório que leva até aqui.
public record Session(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt)
{
    // A assinatura não é conferida: o token veio direto da Authentication.API, e as APIs conferem de novo.
    [JsonIgnore]
    public JsonWebToken Token => field ??= new JsonWebToken(AccessToken);

    [JsonIgnore]
    public string UserId => Token.Subject;

    // Para a tela, "admin" é conferido como mais uma permissão.
    public SessionUser ToUser() => new(
        Token.GetClaim(JwtRegisteredClaimNames.Name).Value,
        Token.Claims.Where(c => c.Type is "permission" or "role").Select(c => c.Value).ToList());

    public ClaimsPrincipal ToPrincipal(string scheme) =>
        new(new ClaimsIdentity([new Claim(JwtRegisteredClaimNames.Sub, UserId)], scheme));
}

public record SessionUser(string Name, List<string> Permissions);
