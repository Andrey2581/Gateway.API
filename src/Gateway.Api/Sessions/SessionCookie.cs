namespace Gateway.Api.Sessions;

public static class SessionCookie
{
    public const string Name = "session";

    public static string? Read(HttpRequest request) =>
        request.Cookies[Name] is { Length: > 0 } id ? id : null;

    public static void Write(HttpResponse response, string id, DateTimeOffset expiresAt) =>
        response.Cookies.Append(Name, id, Options(expiresAt));

    public static void Delete(HttpResponse response) => response.Cookies.Delete(Name, Options());

    private static CookieOptions Options(DateTimeOffset? expires = null) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Strict,
        Path = "/api",
        Expires = expires
    };
}
