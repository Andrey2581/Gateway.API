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
        return PostAsync("/api/auth/login", login, context, context.RequestAborted);
    }

    // Nulo: a sessão acabou. Sem CancellationToken: o token antigo é gasto na chamada, então o novo não pode se perder.
    public async Task<TokenResponse?> RefreshAsync(string refreshToken)
    {
        using var response = await http.PostAsJsonAsync("/api/auth/refresh", new { RefreshToken = refreshToken });
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return null;

        return await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<TokenResponse>();
    }

    public async Task LogoutAsync(string refreshToken, HttpContext context)
    {
        using var response = await PostAsync("/api/auth/logout", new { RefreshToken = refreshToken }, context);
        response.EnsureSuccessStatusCode();
    }

    // A Authentication.API limita tentativas e registra acessos pelo IP da pessoa, e não pelo do gateway.
    private Task<HttpResponseMessage> PostAsync<T>(string url, T body, HttpContext context,
        CancellationToken cancellationToken = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", context.Connection.RemoteIpAddress?.ToString());
        request.Headers.TryAddWithoutValidation("User-Agent", context.Request.Headers.UserAgent.ToString());

        return http.SendAsync(request, cancellationToken);
    }
}
