using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using StackExchange.Redis;

namespace Gateway.Api.Sessions;

public class SessionStore(IConnectionMultiplexer redis, IDataProtectionProvider dataProtection)
{
    // Cifrado: quem ler o Redis não obtém os tokens.
    private readonly IDataProtector _protector = dataProtection.CreateProtector("Session");

    public static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public async Task<Session?> GetAsync(string id)
    {
        var value = (string?)await redis.GetDatabase().StringGetAsync(Key(id));
        if (value is null)
            return null;

        try
        {
            return JsonSerializer.Deserialize<Session>(_protector.Unprotect(value));
        }
        catch (CryptographicException)
        {
            // As chaves de proteção mudaram: a sessão não pode mais ser lida e a pessoa entra de novo.
            return null;
        }
    }

    public Task SetAsync(string id, Session session) => redis.GetDatabase().StringSetAsync(
        Key(id), _protector.Protect(JsonSerializer.Serialize(session)), session.ExpiresAt - DateTimeOffset.UtcNow);

    public Task RemoveAsync(string id) => redis.GetDatabase().KeyDeleteAsync(Key(id));

    // Gravado pela Authentication.API quando o acesso do usuário muda.
    public async Task<DateTimeOffset?> GetRevokedAtAsync(string userId)
    {
        var value = await redis.GetDatabase().StringGetAsync($"revoked:{userId}");
        return value.TryParse(out long seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
    }

    // Só o hash do código vai para o Redis: quem listar as chaves não consegue montar um cookie.
    private static string Key(string id) =>
        "session:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
}
