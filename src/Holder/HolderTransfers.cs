using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using TokenIssuer.Domain;
using TokenIssuer.Infrastructure;
using XKOVA.SDK;
using XKOVA.SDK.MemberBff;
using XKOVA.SDK.Models;
using XKOVA.SDK.Resources;
using static XKOVA.SDK.MemberBff.MemberBrowserSecurity;
using static TokenIssuer.Holder.TransferReview;

namespace TokenIssuer.Holder;

public sealed record HolderView(string Version, string From, string Balance, string Phase, string? Review, string? Message, string? Resource, Step[] Actions);
public sealed record Pending(Transfer Intent, string BuildKey, string RelayKey, DateTimeOffset Created, string Phase,
    string? Operation = null, DateTimeOffset? Built = null, string? Digest = null, string? Deadline = null, string? Transaction = null,
    string? HostedId = null);
public sealed record HolderState(string Version, Pending? Pending);

/// <summary>One outstanding transfer per verified member. A build, launch or relay timeout never triggers an automatic retry.</summary>
public sealed class HolderTransfers(HolderSettings settings)
{
    private readonly RecordStore<HolderState> store = new(settings.Vault, "holder-transfer", s =>
        s.Pending == null ? DateTimeOffset.UtcNow.AddDays(30) : DateTimeOffset.MaxValue);
    private static WalletError Invalid() => new("The wallet, token or transfer changed. Check the original operation before continuing.");
    private static bool Fuji(ChainDescriptor chain) => chain.Kind == "evm" && chain.Ref == "43113" && chain.IsTestnet;
    private static bool Hash(string? value) => value != null && Regex.IsMatch(value, @"\A0x[0-9a-fA-F]{64}\z");
    private async Task<JsonElement> Read(TokenizationResource api, string contract, string address, string method, string[] args, CancellationToken ct)
    {
        var response = await api.ReadTokenizationContractAsync(settings.TokenId, new() { Contract = contract, Function = method, Args = JsonSerializer.Serialize(args) }, ct);
        if (response == null || response.CustomerTokenId != settings.TokenId || response.Contract != contract ||
            response.Function != method || !Same(response.Address, address)) throw Invalid();
        return response.Result;
    }

    private async Task Allowed(TokenizationResource api, CustomerToken token, Transfer intent, CancellationToken ct)
    {
        var data = Calldata(intent);
        var registry = SafeReview.Address(token.AccessRegistryProxyAddress);
        if (token.Status != "active" || token.AccessControl != "allowlist" || !token.AccessRegistryAttachment.IsSet ||
            token.AccessRegistryAttachment.Value.State != "attached" ||
            (await Read(api, "token", intent.Contract, "paused", [], ct)).ValueKind != JsonValueKind.False) throw Invalid();
        foreach (var participant in new[] { intent.Sender, intent.Recipient })
            if ((await Read(api, "access_registry", registry, "hasAccess", [participant, intent.Sender, data], ct)).ValueKind != JsonValueKind.True)
                throw new WalletError("Both wallets must be permitted for this transfer.");
    }

    public static Pending Reconcile(Pending saved, TokenizationOperation operation)
    {
        var intent = saved.Intent;
        if (operation.CustomerTokenId != intent.Token || operation.Id != saved.Operation ||
            operation.Kind != "gasless_relay" || !Fuji(operation.Chain) || !Same(operation.From, intent.Sender) ||
            !Same(operation.To, intent.Recipient) || operation.Amount != intent.Units || saved.Built == null ||
            !Hash(saved.Digest) || operation.Status == "pending_sign" && operation.ForwardRequestTypedData == null ||
            operation.ForwardRequestTypedData is { } typed && Verify(intent, typed, saved.Built.Value) != saved.Digest ||
            saved.Transaction != null && !Same(operation.TxHash, saved.Transaction) ||
            (operation.TxHash != null || operation.Status == "confirmed") && !Hash(operation.TxHash)) throw Invalid();
        return saved with
        {
            Transaction = operation.TxHash,
            Phase = operation.Status switch
            {
                "pending_sign" when saved.Phase == "Built" => "Ready to Sign",
                "pending_sign" when saved.Phase is "Ready to Sign" or "Signing" or "Signed" or "Launch Unknown" or "Relay Unknown" => saved.Phase,
                "submission_pending" or "relayed" => "Awaiting Confirmation",
                "confirmed" => "Confirmed",
                "failed" or "reverted" => "Failed",
                _ => throw Invalid()
            }
        };
    }

    public Task<(HolderView View, string? Next)> Run(XKOVAMemberResources member, Command? input, CancellationToken token) =>
        store.RunExclusiveAsync<(HolderView, string?)>(member.AccountHolderId, async ct =>
        {
            var owner = member.AccountHolderId;
            var old = await store.GetAsync(owner, ct);
            if (input != null && (old == null || old.Version != input.Version)) throw Invalid();
            var version = old?.Version ?? GenerateOperationAttemptId();
            var work = old?.Pending;
            async Task Save(Pending? next)
            {
                var row = new HolderState(GenerateOperationAttemptId(), next);
                if (old == null) await store.PutAsync(owner, row, CancellationToken.None);
                else await store.ReplaceAsync(owner, row, CancellationToken.None);
                old = row; version = row.Version; work = next;
            }
            if (old == null) await Save(null);
            using var relay = XKOVAClient.ForTenant(settings.Api with { ApiKey = settings.RelayKey, TenantOnly = true });
            var api = relay.Tokenization;
            var asset = await api.GetCustomerTokenAsync(settings.TokenId, ct);
            if (asset == null || asset.Id != settings.TokenId || asset.Standard != "erc20" || asset.ChainId != settings.ChainId ||
                !Fuji(asset.Chain) || !Same(asset.TokenProxyAddress, settings.TokenAddress) || asset.Decimals == null ||
                asset.Decimals < 0 || asset.Decimals > 18) throw Invalid();
            var decimals = (int)asset.Decimals;
            var readiness = await member.Self.WalletReadinessAsync(ct) ?? throw Invalid();
            if (readiness.Wallets.Any(w => w.AccountHolderId != owner || w.TenantId != settings.Tenant)) throw Invalid();
            var selected = readiness.Wallets.Where(w => w.State == "active" && w.CustodyModel == "non_custodial" &&
                w.ChainId == asset.ChainId && Fuji(w.Chain)).ToArray();
            if (selected.Length != 1 || !readiness.Chains.Any(c => c.WalletId == selected[0].Id && Fuji(c.Chain) && c.Ready))
                return (new(version, "Wallet unavailable", "", "Waiting for Wallet", null, "Register a single member wallet and wait for Fuji readiness.", work?.Operation, []), null);
            var from = SafeReview.Address(selected[0].Address);
            var balance = Integer((await Read(api, "token", settings.TokenAddress, "balanceOf", [from], ct)).GetString());
            if (work != null && (work.Intent.Token != asset.Id || work.Intent.Contract != settings.TokenAddress ||
                work.Intent.Sender != from || work.Intent.Decimals != decimals || work.Intent.Forwarder != settings.Forwarder)) throw Invalid();
            string? next = null;
            var now = DateTimeOffset.UtcNow;
            async Task Check(Transfer intent)
            {
                if (Integer(intent.Units) > balance) throw new WalletError("The holder balance is insufficient.");
                await Allowed(api, asset, intent, ct);
            }
            async Task<Pending> Current(Pending saved) => Reconcile(saved, await api.GetTokenizationOperationAsync(asset.Id,
                saved.Operation!, cancellationToken: ct) ?? throw Invalid());
            if (input?.Action == "review" && work == null)
            {
                var units = Amounts.Units(input.Amount, decimals).ToString(CultureInfo.InvariantCulture);
                var intent = new Transfer(asset.Id, settings.TokenAddress, from, SafeReview.Address(input.Target), units, decimals, settings.Forwarder);
                await Check(intent);
                await Save(new(intent, GenerateOperationAttemptId(), GenerateOperationAttemptId(), now, "Review"));
            }
            else if (input?.Action == "close" && work?.Phase is "Review" or "Confirmed" or "Failed") await Save(null);
            else if (input?.Action == "build" && work?.Phase == "Review")
            {
                var reviewed = work;
                if (reviewed.Created.AddMinutes(10) <= now) throw Invalid();
                await Check(reviewed.Intent);
                await Save(reviewed with { Phase = "Build Unknown" });
                var build = await api.BuildCustomerTokenGaslessTransferRequestAsync(asset.Id, new()
                {
                    From = from,
                    To = reviewed.Intent.Recipient,
                    Amount = reviewed.Intent.Units
                }, options: new() { IdempotencyKey = reviewed.BuildKey }, cancellationToken: ct) ?? throw Invalid();
                if (!Regex.IsMatch(build.OperationId, @"\Atkop_[A-Za-z0-9]{22}\z")) throw Invalid();
                await Save(reviewed with { Phase = "Build Unknown", Operation = build.OperationId, Built = now });
                var digest = Verify(reviewed.Intent, build.ForwardRequestTypedData, now);
                var signedData = work! with { Phase = "Built", Digest = digest, Deadline = build.ForwardRequestTypedData.Message.Deadline };
                await Save(signedData);
                await Save(await Current(signedData));
            }
            else if (input?.Action is "sign" or "relay" && work != null)
            {
                var current = await Current(work);
                if (current.Phase != work.Phase || Integer(current.Deadline) <= now.ToUnixTimeSeconds() || current.Created.AddMinutes(10) <= now) throw Invalid();
                await Check(current.Intent);
                if (input.Action == "sign" && current.Phase == "Ready to Sign")
                {
                    await Save(current with { Phase = "Launch Unknown" });
                    var launch = await member.Self.BeginHostedTokenTransferAsync(current.Operation!, settings.Origin, ct) ?? throw Invalid();
                    var url = new Uri(launch.LaunchUrl);
                    if (url.GetLeftPart(UriPartial.Authority) != "https://sign.xkova.com" || url.UserInfo != "" || DateTimeOffset.Parse(launch.ExpiresAt) <= DateTimeOffset.UtcNow) throw Invalid();
                    await Save(current with { Phase = "Signing", HostedId = launch.HostedActionId });
                    next = url.AbsoluteUri;
                }
                else if (input.Action == "relay" && current.Phase == "Signed")
                {
                    var held = await member.Self.HostedTokenTransferStatusAsync(current.Operation!, settings.Origin, ct);
                    if (held?.Status != "signed" || string.IsNullOrWhiteSpace(held.HostedActionId) || held.HostedActionId != current.HostedId) throw Invalid();
                    await Save(current with { Phase = "Relay Unknown" });
                    var sent = await api.RelayHostedCustomerTokenTransferAsync(asset.Id, new() { OperationId = current.Operation! },
                        options: new() { IdempotencyKey = current.RelayKey }, cancellationToken: ct) ?? throw Invalid();
                    await Save(Reconcile(current with { Phase = "Relay Unknown" }, sent));
                }
                else throw Invalid();
            }
            else if (input != null) throw Invalid();
            else if (work?.Digest != null && work.Phase is not ("Confirmed" or "Failed"))
            {
                var current = await Current(work);
                if (current.Phase is "Signing" or "Launch Unknown")
                {
                    var held = await member.Self.HostedTokenTransferStatusAsync(current.Operation!, settings.Origin, ct);
                    if (held?.Status == "signed" && !string.IsNullOrWhiteSpace(held.HostedActionId) && (current.HostedId == null || current.HostedId == held.HostedActionId))
                        current = current with { Phase = "Signed", HostedId = held.HostedActionId };
                }
                if (current != work) await Save(current);
            }
            Step[] actions = work?.Phase switch
            {
                null => [new("review", "Review Transfer")],
                "Review" => [new("build", "Build Reviewed Transfer"), new("close", "Discard", true)],
                "Ready to Sign" => [new("sign", "Sign With Holder Wallet")],
                "Signed" => [new("relay", "Relay Signed Transfer")],
                "Confirmed" or "Failed" => [new("close", "Close Receipt")],
                _ => []
            };
            var review = work == null ? null : $"Fuji · {asset.Symbol} · {asset.TokenProxyAddress} · {Amounts.Text(Integer(work.Intent.Units), decimals)} from {from} to {work.Intent.Recipient} · {work.Digest}";
            var message = work?.Phase.EndsWith("Unknown", StringComparison.Ordinal) == true ? "Reconcile the saved operation. Do not submit another transfer." : work?.Transaction;
            return (new(version, from, Amounts.Text(balance, decimals) + " " + asset.Symbol, work?.Phase ?? "Ready", review, message, work?.Operation, actions), next);
        }, token);
}
