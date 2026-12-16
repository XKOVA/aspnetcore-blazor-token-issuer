using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using XKOVA.SDK.MemberBff;

using TokenIssuer.Infrastructure;
namespace TokenIssuer.Holder;

public sealed record MemberBinding(string Issuer, string ClientId, string? SubjectDigest = null);
public sealed class Sessions(Vault vault) : RecordStore<StoredMemberSession<MemberBinding>>(vault, "sessions", r => r.ApplicationExpiresAt), IMemberSessionStore<MemberBinding>;
public sealed class Authorizations(Vault vault) : RecordStore<MemberAuthorization<MemberBinding>>(vault, "authorizations", r => r.ExpiresAt), IMemberAuthorizationStore<MemberBinding>;
public static class MemberRecords
{
    /// <summary>Only known SDK variants may be deserialized from an authenticated row.</summary>
    public static JsonSerializerOptions Options()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type == typeof(MemberAuthorization<MemberBinding>))
                info.PolymorphismOptions = Pair<PendingMemberAuthorization<MemberBinding>, CompletedMemberAuthorization<MemberBinding>>();
        });
        return new() { TypeInfoResolver = resolver };
    }
    private static JsonPolymorphismOptions Pair<TFirst, TSecond>() =>
        new() { DerivedTypes = { new(typeof(TFirst), 1), new(typeof(TSecond), 2) } };
}
