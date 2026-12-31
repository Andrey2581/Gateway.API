using System.Net;

namespace Gateway.Api.Sessions;

public record LoginRequest(string? Email, string? Password);

public record TokenResponse(
    string AccessToken,
    DateTimeOffset AccessTokenExpiresAt,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt);

public class AuthenticationClient(HttpClient http)
{
    public Task<HttpResponseMessage> LoginAsync(LoginRequest login, HttpContext context)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = JsonContent.Create(login) };
        // A Authentication.API limita tentativas pelo IP de quem está entrando, e não pelo do gateway.
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", context.Connection.RemoteIpAddress?.ToString());
        request.Headers.TryAddWithoutValidation("User-Agent", context.Request.Headers.UserAgent.ToString());

        return http.SendAsync(request, context.RequestAborted);
    }

    // Nulo: a sessão acabou. Sem CancellationToken: o token antigo é gasto na chamada, então o novo não pode se perder.
    public async Task<TokenResponse?> RefreshAsync(string refreshToken)
    {
        using var response = await http.PostAsJsonAsync("/api/auth/refresh", new { RefreshToken = refreshToken });
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return null;

        return await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<TokenResponse>();
    }

    public async Task LogoutAsync(string refreshToken)
    {
        using var response = await http.PostAsJsonAsync("/api/auth/logout", new { RefreshToken = refreshToken });
        response.EnsureSuccessStatusCode();
    }
}
