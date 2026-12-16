using System.Text.Json;
using System.Globalization;
using XKOVA.SDK;
using XKOVA.SDK.Models;
using XKOVA.SDK.WorkforceBff;
using TokenIssuer.Domain;
using Bound = XKOVA.SDK.WorkforceBff.ResolvedWorkforceResources<TokenIssuer.Infrastructure.StaffBinding>;
namespace TokenIssuer.Infrastructure;

public sealed partial class Product
{
    private readonly string admin = SafeReview.Address(StaffSettings.Read("XKOVA_ADMIN_SAFE"));
    private readonly string chainId = StaffSettings.Read("XKOVA_CHAIN_ID");
    private readonly string? tokenId = Environment.GetEnvironmentVariable("XKOVA_TOKEN_ID");
    private async Task<CustomerToken> Token(Bound bound, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tokenId) || !bound.Session.Material.Session.ResourceGrants.CustomerTokenIds.Contains(tokenId)) throw Changed();
        var token = await bound.Resources.Tokenization.GetCustomerTokenAsync(tokenId, ct);
        if (token == null || token.Id != tokenId || token.Standard != "erc20" || token.ChainId != chainId || !Network(token.Chain) ||
            !token.AdminSafeAddress.IsSet || !Same(token.AdminSafeAddress.Value, admin)) throw Changed();
        return token;
    }

    private async Task<List<TokenizationOperation>> Operations(Bound bound, CancellationToken ct)
    {
        var operations = await bound.Resources.Tokenization.ListTokenizationOperationsAsync(tokenId!, ct);
        if (operations == null || operations.Data.Any(o => o.CustomerTokenId != tokenId || !Network(o.Chain))) throw Changed();
        return operations.Data;
    }

    public async Task<(string[] Items, Step[] Actions)> Read(Bound bound, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(tokenId))
            return (["Deploy an allowlisted test token, assign staff access and configure the returned token ID."],
                bound.Session.Material.Session.CreationOperations.Contains("tokenization.erc20.deploy") ? [new("deploy", "Review Deployment")] : []);
        var token = await Token(bound, ct);
        var items = new List<string> { $"{token.Symbol} · {token.Id} · {token.Status} · {token.TokenProxyAddress}" };
        if (token.AccessRegistryAttachment.IsSet)
            items.Add($"Registry · {token.AccessRegistryAttachment.Value.State} · {token.AccessRegistryAttachment.Value.OperationId}");
        QueueItems(items, await Queue(admin, chainId, ct));
        items.AddRange((await Operations(bound, ct)).Select(o => $"{o.Kind} · {o.Id} · {o.Status} · {o.Signatures.Count}/{o.Threshold} · {o.TxHash}"));
        return (items.ToArray(), [new("allow","Review Allowlist"),new("mint","Review Mint"),new("sign","Review Signature"),
            new("cancel","Review Cancellation",true),new("pause","Review Pause",true),new("resume","Review Resume",true),new("provision","Set Up Staff Wallet",true)]);
    }

    private static string Units(string? amount, CustomerToken token) => Amounts.Units(amount, (int)(token.Decimals ?? throw Changed())).ToString(CultureInfo.InvariantCulture);
    private async Task<(Command Review, WorkforceWalletSigningRequest? Signing)> Prepare(Bound bound, Command input, CancellationToken ct)
    {
        if (input.Action == "deploy" && string.IsNullOrEmpty(tokenId) && bound.Session.Material.Session.CreationOperations.Contains("tokenization.erc20.deploy"))
        {
            await CheckDeployment(bound, ct);
            return (new("deploy", input.Version, Target: admin, Detail: "Harbor Credit · HBR · 6 decimals · allowlist · " + chainId), null);
        }
        var token = await Token(bound, ct);
        var detail = $"{token.Id} · {token.Symbol} · {token.TokenProxyAddress} · {token.Decimals} decimals · {admin}";
        if (input.Action is "sign" or "cancel")
        {
            var id = Identity(input);
            var op = await bound.Resources.Tokenization.GetTokenizationOperationAsync(token.Id, id, cancellationToken: ct);
            if (op == null || op.Id != id || op.CustomerTokenId != token.Id || !Network(op.Chain) || op.Status != "pending_sign" ||
                op.TypedData == null || op.SafeTxHash == null || op.Kind is not ("mint" or "set_policy" or "pause" or "unpause" or "access_list_add")) throw Changed();
            var nonce = op.TypedData.Message.Nonce;
            var queue = await Queue(admin, chainId, ct);
            if (queue.Truncated || !queue.Operations.Any(o => o.OperationId == id && o.CustomerTokenId == token.Id &&
                o.SafeNonce.ToString(CultureInfo.InvariantCulture) == nonce && !o.Stale && !o.Submitted)) throw Changed();
            var review = new Command(input.Action, input.Version, Amount: op.Amount == null ? null : op.Amount + " base units",
                Target: op.To ?? op.AccessRegistryProxyAddress ?? string.Join(", ", op.Addresses ?? []), Reference: id,
                Digest: op.SafeTxHash, Nonce: nonce, Detail: detail + " · " + op.Kind + " · threshold " + op.Threshold);
            if (input.Action == "cancel") return (review, null);
            var owner = await Owner(bound, ct);
            if (owner == null || op.Signatures.Any(s => Same(s.Signer, owner))) throw Changed();
            return (review, SafeReview.Signing(id, token.Id, op.TypedData, admin, chain, nonce, op.SafeTxHash));
        }
        if (!token.AccessRegistryAttachment.IsSet || token.AccessRegistryAttachment.Value.State != "attached" ||
            token.AccessControl != "allowlist" || (await Operations(bound, ct)).Any(o => o.Status != "cancelled" && !Lifecycles.IsTerminal("TokenizationOperationStatus", o.Status))) throw Changed();
        if ((input.Action == "pause" && token.Status == "active") || (input.Action == "resume" && token.Status == "paused"))
            return (new(input.Action, input.Version, Detail: detail), null);
        if (token.Status != "active" || input.Action is not ("allow" or "mint")) throw Changed();
        var amount = input.Action == "mint" ? Amounts.Text(Amounts.Units(input.Amount, (int)(token.Decimals ?? throw Changed())), (int)token.Decimals) : null;
        return (new(input.Action, input.Version, Amount: amount, Target: SafeReview.Address(input.Target), Detail: detail), null);
    }

    private async Task<Outcome> Dispatch(Bound bound, Bound writer, Command input, XKOVAMutationOptions options, CancellationToken ct)
    {
        var api = writer.Resources.Tokenization;
        if (input.Action == "deploy")
        {
            var deployment = await api.DeployCustomerErc20Async(Body(), options: options, cancellationToken: ct) ?? throw Changed();
            return new("Deployment · " + deployment.Status + " · " + deployment.OperationId, deployment.CustomerTokenId, Operation: deployment.OperationId);
        }
        var token = await Token(bound, ct);
        if (input.Action == "cancel")
        {
            var stopped = await api.CancelTokenizationOperationAsync(token.Id, Identity(input), options: options, cancellationToken: ct);
            if (stopped == null || stopped.Id != input.Reference || stopped.CustomerTokenId != token.Id) throw Changed();
            return new("Cancellation · " + stopped.Status, stopped.Id);
        }
        var result = input.Action switch
        {
            "allow" => await api.AccessListAddCustomerTokenAsync(token.Id, new() { Addresses = [input.Target!] }, options: options, cancellationToken: ct),
            "mint" => await api.MintCustomerTokenAsync(token.Id, new() { To = input.Target!, Amount = Units(input.Amount, token) }, options: options, cancellationToken: ct),
            "pause" => await api.PauseCustomerTokenAsync(token.Id, options: options, cancellationToken: ct),
            "resume" => await api.UnpauseCustomerTokenAsync(token.Id, options: options, cancellationToken: ct),
            _ => throw Changed()
        };
        if (result == null) throw Changed();
        return new("Operation · " + result.Status + ". Check the queue before signing.", result.OperationId);
    }
}
