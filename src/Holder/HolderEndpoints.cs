using System.Globalization;
using System.Text.Json;
using TokenIssuer.Domain;
using XKOVA.SDK;
using XKOVA.SDK.MemberBff;

using TokenIssuer.Infrastructure;
namespace TokenIssuer.Holder;



public static class HolderEndpoints
{
    private const string Guest = "__Host-HolderStart";
    public static void AddHolder(this IServiceCollection services, int port)
    {
        var settings = new HolderSettings(port);
        services.AddSingleton(settings);
        services.AddSingleton(_ => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 512 * 1024 });
        services.AddSingleton(sp => new Provider(sp.GetRequiredService<HttpClient>(), settings.Trust));
        services.AddSingleton(_ => new XKOVAMemberBffClient(settings.Api, settings.Publishable));
        services.AddSingleton<MemberLogin>();

        services.AddSingleton<HolderTransfers>();
    }

    public static async Task MapHolder(this WebApplication app)
    {
        var settings = app.Services.GetRequiredService<HolderSettings>();
        var login = app.Services.GetRequiredService<MemberLogin>();
        var bff = app.Services.GetRequiredService<XKOVAMemberBffClient>();

        var payments = app.Services.GetRequiredService<HolderTransfers>();
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await login.Initialize(startup.Token); }
        catch { throw new InvalidOperationException("Sandbox startup failed. Check application trust, database, grants and registration."); }

        app.MapGet("/login/return", async (HttpContext context, CancellationToken token) =>
        {
            try { await login.Complete(context, token); return Results.Redirect("/"); }
            catch { return Results.Redirect("/?login=failed"); }
        });
        app.MapGet("/wallet", (HttpContext context, CancellationToken ct) => Handle(context, null, ct));
        app.MapPost("/wallet", (HttpContext context, Command input, CancellationToken ct) => Handle(context, input, ct));

        async Task<IResult> Handle(HttpContext context, Command? input, CancellationToken ct)
        {
            var headers = context.Request.Headers;
            IResult Error(string message, int status) => Results.Json(new { error = message }, statusCode: status);
            if (headers["X-Wallet"] != "1") return Error("Open the member wallet.", 403);
            try
            {
                var reference = MemberBrowserSecurity.ReadMemberSessionReference(headers.Cookie, MemberLogin.Cookie);
                var guest = MemberBrowserSecurity.ReadMemberSessionReference(headers.Cookie, Guest);
                if (input != null && (headers.Origin.ToString() != settings.Origin || !MemberBrowserSecurity.VerifyMemberCsrfToken(
                    headers["X-CSRF"].ToString(), reference ?? guest ?? "", settings.Csrf))) return Error("Refresh to renew the session.", 403);
                if (input?.Action == "logout" && reference != null)
                {
                    await bff.LogoutSessionAsync(reference, login.Sessions, ct);
                    reference = null;
                }
                if (reference == null)
                {
                    if (input?.Action == "login" && guest != null)
                        return Results.Ok(new { next = await login.Begin(context.Response, ct) });
                    if (input != null && input.Action != "logout") return Error("Sign in first.", 401);
                    return SignedOut();
                }
                using var resolved = await login.Resolve(reference, ct);
                if (resolved == null) return SignedOut();
                var result = await payments.Run(resolved.Resources, input, ct);
                return Results.Ok(new { view = result.View, next = result.Next, csrf = MemberBrowserSecurity.CreateMemberCsrfToken(reference, settings.Csrf) });
            }
            catch (WalletError e) { return Error(e.Message, e.Status); }
            catch (XKOVAApiException e)
            {
                if (e.RetryAfterSeconds is { } seconds)
                    context.Response.Headers.RetryAfter = Math.Ceiling(seconds).ToString(CultureInfo.InvariantCulture);
                if (e.IsWalletMonitoringNotReady(out _)) return Error("Wallet monitoring is still starting. Refresh before continuing.", 409);
                if (e.IsHumanAuthorizationRequired(out _)) return Error("The saved action requires fresh authorization.", 409);
                return Error("The sandbox request did not complete. Refresh to check its status.", (int)e.Status is >= 400 and <= 599 ? (int)e.Status : 502);
            }
            catch { return Error("Status unavailable. Refresh the saved operation before trying again.", 503); }

            IResult SignedOut()
            {
                var fresh = MemberBrowserSecurity.GenerateOperationAttemptId();
                context.Response.Headers.Append("Set-Cookie", MemberBrowserSecurity.SerializeClearedMemberSessionCookie(MemberLogin.Cookie));
                context.Response.Headers.Append("Set-Cookie", MemberBrowserSecurity.SerializeMemberSessionCookie(Guest, fresh, 900));
                return Results.Ok(new { view = (HolderView?)null, csrf = MemberBrowserSecurity.CreateMemberCsrfToken(fresh, settings.Csrf) });
            }
        }
    }
}
