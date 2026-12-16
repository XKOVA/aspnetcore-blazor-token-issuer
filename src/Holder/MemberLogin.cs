using System.Security.Cryptography;
using System.Text;
using XKOVA.SDK;
using XKOVA.SDK.MemberBff;
using XKOVA.SDK.Models;

using TokenIssuer.Infrastructure;
namespace TokenIssuer.Holder;

public sealed class HolderSettings
{
    private static string Require(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value &&
        value == value.Trim() && !value.Any(char.IsControl) ? value : throw new InvalidOperationException($"Check {name}.");
    public string Origin { get; }
    public string Callback => Origin + "/login/return";

    public string Workspace { get; } = Require("XKOVA_WORKSPACE");
    public string Application { get; } = Require("XKOVA_APPLICATION");
    public string TokenId { get; } = Require("XKOVA_TOKEN_ID");
    public string Tenant { get; } = Require("XKOVA_TENANT_ID");
    public string ChainId { get; } = Require("XKOVA_CHAIN_ID");
    public string TokenAddress { get; } = SafeReview.Address(Require("XKOVA_TOKEN_ADDRESS"));
    public string RelayKey { get; } = Require("XKOVA_RELAY_KEY");
    public Forwarder Forwarder { get; } = new(SafeReview.Address(Require("XKOVA_FORWARDER_ADDRESS")), Require("XKOVA_FORWARDER_NAME"), Require("XKOVA_FORWARDER_VERSION"));
    public string Publishable { get; } = Require("XKOVA_PUBLISHABLE_KEY");
    public string Namespace { get; } = Require("XKOVA_PROVIDER_NAMESPACE");
    public long Version { get; } = long.Parse(Require("XKOVA_CONFIG_VERSION"));
    public Trust Trust { get; } = Trust.Entra(Require("ENTRA_TENANT_ID"), Require("ENTRA_CLIENT_ID"), Require("ENTRA_CLIENT_SECRET"));
    public XKOVAClientOptions Api { get; } = new()
    {
        BaseUri = new("https://sandbox-api.xkova.com"),
        ApiKey = Require("XKOVA_API_KEY"),
        RequestTimeout = TimeSpan.FromSeconds(15)
    };
    public Vault Vault { get; }
    public byte[] Csrf { get; }
    public HolderSettings(int port)
    {
        Trust.Validate();
        if (RelayKey == Api.ApiKey || !RelayKey.StartsWith("xkv_test_", StringComparison.Ordinal) || !Api.ApiKey.StartsWith("xkv_test_", StringComparison.Ordinal) ||
            !Publishable.StartsWith("xkova_pk_sandbox_", StringComparison.Ordinal) || Version < 1)
            throw new InvalidOperationException("Only dedicated sandbox registrations are accepted.");
        Origin = $"https://localhost:{port}";
        var secret = Convert.FromBase64String(Require("HOLDER_VAULT_KEY"));
        if (secret.Length != 32) throw new InvalidOperationException("Expected a random 256-bit key.");
        Vault = new(Require("HOLDER_DATABASE"), Derive("database"), MemberRecords.Options());
        Csrf = Derive("csrf");
        CryptographicOperations.ZeroMemory(secret);
        byte[] Derive(string purpose) => HMACSHA256.HashData(secret,
            Encoding.UTF8.GetBytes($"issuer/holder/v1/{purpose}/{Workspace}/{Application}/{Version}"));
    }
}

public sealed record LoginFlow(string Nonce, DateTimeOffset Expires, string? SubjectDigest = null, string? MemberId = null, bool ExchangeStarted = false)
{
    public override string ToString() => "Confidential authorization";
}

/// <summary>One sandbox registration per running BFF. Changes of trust require a new sign-in.</summary>
public sealed class MemberLogin(HolderSettings settings, Provider provider, XKOVAMemberBffClient bff)
{
    public Sessions Sessions { get; } = new(settings.Vault);
    private readonly Authorizations authorizations = new(settings.Vault);
    private readonly RecordStore<LoginFlow> flows = new(settings.Vault, "login", flow => flow.Expires);
    private Assurance? policy;

    public async Task Initialize(CancellationToken token)
    {
        using var tenant = XKOVAClient.ForTenant(settings.Api with { TenantOnly = true });
        var apps = await tenant.Tenant.ListMemberAuthApplicationsAsync(new() { Limit = new System.Numerics.BigInteger(100) }, token);
        var app = apps?.Data.SingleOrDefault(a => a.Id == settings.Application);
        if (app == null || app.Status != "active" || app.WorkspaceId != settings.Workspace || app.ProviderKind != "oidc" ||
            app.PublishableKey != settings.Publishable || app.ProviderNamespace != settings.Namespace ||
            app.Issuer != settings.Trust.Issuer || app.Audience != settings.Trust.ClientId || app.JwksUri != settings.Trust.Keys ||
            app.ConfigVersion != settings.Version || app.ProofBindingMode != "authorization_nonce" ||
            app.AllowedJwtAlgorithms is not ["RS256"] || app.MaxAuthAgeSeconds <= 0)
            throw new InvalidOperationException("Check the active sandbox application, provider trust and version.");
        var allowed = await tenant.Tenant.ListMemberAuthAllowedOriginsAsync(new() { ApplicationId = settings.Application }, token);
        var redirects = await tenant.Tenant.ListMemberAuthRedirectUrlsAsync(new() { ApplicationId = settings.Application }, token);
        if (allowed?.Data.Any(a => a.Origin == settings.Origin) != true ||
            !new[] { settings.Callback }.All(uri =>
                redirects?.Data.Any(r => r.Url == uri && r.Purpose == "authorization_result") == true))
            throw new InvalidOperationException("Register the exact origin and both return URLs.");
        await provider.VerifyDiscovery(token);
        await settings.Vault.Migrate(token);
        await settings.Vault.PurgeExpired(token);
        policy = new(Math.Min(300, checked((int)app.MaxAuthAgeSeconds)), app.RequiredAcrValues.ToArray(), [], false);
    }
    public async Task<string> Begin(HttpResponse response, CancellationToken token)
    {
        var start = await bff.BeginAuthorizationAsync("oidc", settings.Origin, settings.Callback, authorizations, cancellationToken: token);
        await flows.PutAsync(start.State, new(start.Nonce, DateTimeOffset.Parse(start.ExpiresAt)), token);
        SetFlow(response, start.State);
        return provider.Start(start.State, start.Nonce, start.CodeChallenge, settings.Callback, policy!);
    }

    public const string Cookie = "__Host-IssuerHolder";
    public const string Prefix = "__Host-HolderFlow";
    public static void SetFlow(HttpResponse response, string state) =>
        response.Headers.Append("Set-Cookie", MemberBrowserSecurity.SerializeMemberFlowCookie(
            MemberBrowserSecurity.MemberFlowCookieName(Prefix, state), state));

    public Task Complete(HttpContext context, CancellationToken token)
    {
        var callback = new Uri(settings.Callback + context.Request.QueryString.Value);
        var flow = MemberBrowserSecurity.ReadMemberCallbackFlow(context.Request.Headers.Cookie, Prefix, callback)
            ?? throw new InvalidOperationException();
        return flows.RunExclusiveAsync(flow.State, async ct =>
        {
            var current = await flows.GetAsync(flow.State, ct);
            if (current == null || current.Expires <= DateTimeOffset.UtcNow) throw new InvalidOperationException();
            var binding = new MemberBinding(settings.Trust.Issuer, settings.Trust.ClientId);
            var established = await bff.CompleteAuthorizationCallbackAsync(callback, flow.State, authorizations, Sessions,
                async (input, cancel) =>
                {
                    if (current.ExchangeStarted || input.RedirectUri != settings.Callback || input.Nonce != current.Nonce || input.ProofKind != "oidc")
                        throw new InvalidOperationException();
                    current = current with { ExchangeStarted = true };
                    await flows.ReplaceAsync(flow.State, current, cancel);
                    return new(await provider.Exchange(input.Code, input.CodeVerifier, settings.Callback, input.Nonce, policy!, null, cancel));
                }, binding, 1800, ct, async (input, cancel) =>
                {
                    var proof = await provider.Verify(input.ProofToken, current.Nonce, policy!, cancel);
                    var enrolled = await bff.EnrollExternalMemberAsync(proof.Subject, settings.Version, input.IdempotencyKey, cancel);
                    if (enrolled.ApplicationId != settings.Application || enrolled.ProviderNamespace != settings.Namespace ||
                        enrolled.ApplicationConfigVersion != settings.Version || enrolled.PublishableKey != settings.Publishable ||
                        string.IsNullOrWhiteSpace(enrolled.AccountHolderId) ||
                        current.SubjectDigest != null && (current.SubjectDigest != proof.Digest || current.MemberId != enrolled.AccountHolderId))
                        throw new InvalidOperationException();
                    current = current with { SubjectDigest = proof.Digest, MemberId = enrolled.AccountHolderId };
                    await flows.ReplaceAsync(flow.State, current, CancellationToken.None);
                    return enrolled;
                });
            if (current.SubjectDigest == null || current.MemberId != established.Session.Material.AccountHolderId)
                throw new InvalidOperationException();
            await Sessions.RunExclusiveAsync(established.Reference, async inner =>
            {
                var stored = await Sessions.GetAsync(established.Reference, inner) ?? throw new InvalidOperationException();
                if (stored.Material.AccountHolderId != current.MemberId || stored.ApplicationData with { SubjectDigest = null } != binding ||
                    stored.ApplicationData.SubjectDigest is { } previous && previous != current.SubjectDigest)
                    throw new InvalidOperationException();
                await Sessions.ReplaceAsync(established.Reference, stored with
                { ApplicationData = binding with { SubjectDigest = current.SubjectDigest } }, inner);
                return true;
            }, ct);
            await flows.DeleteAsync(flow.State, ct);
            context.Response.Headers.Append("Set-Cookie", MemberBrowserSecurity.SerializeClearedMemberSessionCookie(flow.CookieName));
            context.Response.Headers.Append("Set-Cookie", MemberBrowserSecurity.SerializeMemberSessionCookie(Cookie, established.Reference, 1800));
            return true;
        }, token);
    }

    public async Task<ResolvedMemberResources<MemberBinding>?> Resolve(string reference, CancellationToken token)
    {
        var result = await bff.ResolveResourcesAsync(reference, Sessions, cancellationToken: token);
        if (result == null) return null;
        var binding = result.Session.ApplicationData;
        if (binding.SubjectDigest == null || binding.Issuer != settings.Trust.Issuer || binding.ClientId != settings.Trust.ClientId)
        {
            result.Dispose();
            throw new InvalidOperationException();
        }
        return result;
    }
}
