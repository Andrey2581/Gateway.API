using System.Net.Http.Headers;
using System.Threading.RateLimiting;
using Gateway.Api.Sessions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.FileProviders;
using StackExchange.Redis;
using Yarp.ReverseProxy.Transforms;

namespace Gateway.Api.Configurations;

public static class GatewayConfig
{
    private const string AuthenticationAddress = "ReverseProxy:Clusters:authentication:Destinations:default:Address";

    public static void ConfigureGateway(this WebApplicationBuilder builder)
    {
        builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

        var services = builder.Services;
        services.AddProblemDetails();
        // shortcut: chaves no perfil do usuário da máquina; em contêiner, gravar em volume para manter as sessões.
        services.AddDataProtection().SetApplicationName("Gateway.API");

        services.AddSingleton<IConnectionMultiplexer>(provider =>
        {
            var options = ConfigurationOptions.Parse(
                provider.GetRequiredService<IConfiguration>().GetConnectionString("Redis")!);
            options.AbortOnConnectFail = false;
            options.BacklogPolicy = BacklogPolicy.FailFast;
            options.ConnectTimeout = 1000;

            return ConnectionMultiplexer.Connect(options);
        });
        services.AddHealthChecks().AddCheck<RedisHealthCheck>("redis");

        services.AddSingleton<SessionStore>();
        services.AddScoped<SessionService>();
        services.AddHttpClient<AuthenticationClient>((provider, client) =>
        {
            client.BaseAddress = new Uri(provider.GetRequiredService<IConfiguration>()[AuthenticationAddress]!);
            client.Timeout = TimeSpan.FromSeconds(15);
        });

        services.AddAuthentication(SessionAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, SessionAuthenticationHandler>(
                SessionAuthenticationHandler.SchemeName, null);
        services.AddAuthorization();

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // shortcut: conta por instância; com mais de uma, contar no Redis.
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Features.Get<Session>()?.UserId ?? context.Connection.RemoteIpAddress?.ToString() ?? "",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = context.RequestServices.GetRequiredService<IConfiguration>()
                            .GetValue("RequestsPerMinute", 300),
                        Window = TimeSpan.FromMinutes(1)
                    }));
        });

        services.AddResponseCompression(options => options.EnableForHttps = true);

        services.AddReverseProxy()
            .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
            .AddTransforms(context => context.AddRequestTransform(transform =>
            {
                // Troca o cookie pelo token: as APIs não conhecem a sessão, e o navegador não conhece o token.
                var session = transform.HttpContext.Features.GetRequiredFeature<Session>();
                transform.ProxyRequest.Headers.Remove("Cookie");
                transform.ProxyRequest.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", session.AccessToken);

                return ValueTask.CompletedTask;
            }));
    }

    public static void UseGateway(this WebApplication app)
    {
        if (string.IsNullOrWhiteSpace(app.Configuration.GetConnectionString("Redis")))
            throw new InvalidOperationException("Configuração ausente: ConnectionStrings:Redis. Veja o README.");

        // Primeiro, para as páginas de erro também saírem com os cabeçalhos.
        app.UseSecurityHeaders();
        app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            // Dependência fora do ar é passageiro; qualquer outra coisa é defeito.
            StatusCodeSelector = exception =>
                exception is RedisException or TimeoutException or HttpRequestException or TaskCanceledException
                    ? StatusCodes.Status503ServiceUnavailable
                    : StatusCodes.Status500InternalServerError
        });

        if (!app.Environment.IsDevelopment())
            app.UseHsts();
        app.UseHttpsRedirection();

        // Em produção o gateway também entrega a Ecommerce.UI compilada: mesmo endereço, sem precisar de CORS.
        var ui = app.Configuration["UiPath"] is { Length: > 0 } path ? UiFiles(path) : null;
        if (ui is not null)
        {
            // Só os arquivos da tela: comprimir respostas com dados da sessão em HTTPS abre espaço para o ataque BREACH.
            app.UseWhen(context => !context.Request.Path.StartsWithSegments("/api"), files => files.UseResponseCompression());
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = ui.FileProvider });
            app.UseStaticFiles(ui);
        }

        app.UseRouting();
        app.UseCsrfProtection();
        app.UseAuthentication();
        app.UseRateLimiter();
        app.UseAuthorization();

        app.MapHealthChecks("/health");
        app.MapSession();
        app.MapReverseProxy();

        if (ui is not null)
        {
            // As rotas da tela só existem no Angular; as da API que não existem continuam dando 404.
            app.MapFallback("/api/{**rest}", () => Results.NotFound());
            app.MapFallbackToFile("index.html", ui);
        }
    }

    private static StaticFileOptions UiFiles(string path) => new()
    {
        FileProvider = new PhysicalFileProvider(Path.GetFullPath(path)),
        // O index aponta para arquivos com hash no nome: se ficasse em cache, a versão nova demoraria a aparecer.
        OnPrepareResponse = context =>
        {
            if (context.File.Name == "index.html")
                context.Context.Response.Headers.CacheControl = "no-cache";
        }
    };
}
