namespace Gateway.Api.Configurations;

public static class CsrfProtection
{
    public const string HeaderName = "X-CSRF";

    // Outro site consegue disparar um formulário, mas não enviar um cabeçalho próprio sem o CORS, que não é liberado.
    public static void UseCsrfProtection(this IApplicationBuilder app)
    {
        app.Use(async (context, next) =>
        {
            var method = context.Request.Method;
            var reads = HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

            if (reads || context.Request.Headers.ContainsKey(HeaderName))
                await next(context);
            else
                await Results.Problem($"Cabeçalho {HeaderName} ausente.", statusCode: StatusCodes.Status403Forbidden)
                    .ExecuteAsync(context);
        });
    }
}
