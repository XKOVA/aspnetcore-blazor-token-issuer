using System.Text.Json;
using System.Text.RegularExpressions;
using TokenIssuer.Domain;
using XKOVA.SDK;
using XKOVA.SDK.Models;
using Bound = XKOVA.SDK.WorkforceBff.ResolvedWorkforceResources<TokenIssuer.Infrastructure.StaffBinding>;

namespace TokenIssuer.Infrastructure;

/// <summary>Only the ERC-20 creation operation uses the workforce request ledger in this app.
/// Preserve correlation across receipt reads and never infer settlement from a committed request.</summary>
public sealed record Deployment(string Id, string Chain, string? Token, string? Operation, string? Approval, string? Fingerprint,
    string? Requirement, string? Version, string? ApprovalState, string State)
{
    public const string Name = "tokenization.erc20.deploy";
    private static WalletError Mismatch() => new("The deployment receipt changed. Keep this request and verify its identity.");
    private static bool Matches(string? id, string prefix) => id != null && Regex.IsMatch(id, @"\A" + prefix + @"_[a-zA-Z0-9]{22}\z");
    public static Deployment Inspect(WorkforceRequestReceipt row, string chain, Deployment? saved)
    {
        var approval = row.Approval;
        var token = row.ReservedResourceId?.Json.GetString();
        var result = row.ResultReference;
        if (!Guid.TryParseExact(row.RequestId, "D", out _) || row.ChainId != chain || row.Operation != Name ||
            row.RequestKind != "creation" || row.TargetResourceId != null ||
            (row.State, row.Outcome) is not (("reserved", "unresolved") or ("held", "no_effect") or ("committed", "accepted")) ||
            token != null && !Matches(token, "ctk") || row.OperationId != null && !Matches(row.OperationId, "tkop") ||
            result != null && (result.ResourceKind != "customer_token" || token == null || result.Id.Json.GetString() != token) ||
            row.State == "committed" && token == null ||
            row.State == "held" && approval == null ||
            approval != null && (!Matches(approval.ApprovalRequestId, "areq") || string.IsNullOrWhiteSpace(approval.Fingerprint))) throw Mismatch();
        var current = new Deployment(row.RequestId, chain, token, row.OperationId, approval?.ApprovalRequestId, approval?.Fingerprint,
            approval?.RequirementVersion.ToString(), approval?.Version.ToString(), approval?.State, row.State);
        if (saved != null && (saved.Id != current.Id || saved.Chain != chain || saved.Token != null && saved.Token != token ||
            saved.Operation != null && saved.Operation != row.OperationId ||
            saved.Approval != null && (saved.Approval != current.Approval || saved.Fingerprint != current.Fingerprint ||
            saved.Requirement != current.Requirement) || saved.State == "held" && current.State == "reserved" || saved.State == "committed" && current.State != "committed")) throw Mismatch();
        return current;
    }

    public string PhaseAfterRead(string previous) =>
        State == "committed" ? "Accepted" : previous == "Unknown" && State == "reserved" ? "Unknown" : CanSubmit ? "Review" : "Held";

    public static WorkforceRequestRequest Request(DeployErc20Request deployment)
    {
        var json = new JsonSerializerOptions();
        json.Converters.Add(new XKOVABigIntegerConverter());
        var body = new WorkforceRequestRequestVariant3 { Operation = Name, RequestBody = deployment };
        return new(JsonSerializer.SerializeToElement(body, json));
    }

    public bool CanSubmit => State == "reserved" || State == "held" && ApprovalState == "ready";
    public string Summary => State switch
    {
        "committed" => "Request accepted. Assign token access and verify deployment and registry status separately.",
        "held" => $"Governance · {Approval} · {ApprovalState} · version {Version}",
        _ => "Request reserved. Review the exact deployment before submitting."
    };
}

public sealed partial class Product
{
    public string? AssignedToken => tokenId;
    private DeployErc20Request Body() => new()
    {
        ChainId = chainId,
        Name = "Harbor Credit",
        Symbol = "HBR",
        Decimals = 6,
        AdminSafeAddress = admin,
        AccessControl = "allowlist"
    };
    public async Task CheckDeployment(Bound bound, CancellationToken ct)
    {
        var session = bound.Session.Material.Session;
        if (!session.ActionAuthorizationEnabled || !session.CreationOperations.Contains(Deployment.Name) ||
            !string.IsNullOrEmpty(tokenId)) throw Changed();
        var walletId = StaffSettings.Read("XKOVA_CONTROL_WALLET");
        if (!session.ResourceGrants.TreasuryWalletIds.Contains(walletId)) throw Changed();
        var wallet = await bound.Resources.Treasury.GetTreasuryWalletAsync(walletId, ct);
        if (wallet == null || wallet.Id != walletId || wallet.TenantId != session.TenantId || wallet.ChainId != chainId ||
            !Network(wallet.Chain) || wallet.State != "active" || !Same(wallet.Address, admin)) throw Changed();
        // Only consult the tenant queue reader after the staff session proves access to this Safe.
        RequireClearQueue(await Queue(admin, chainId, ct));
    }

    internal static void RequireClearQueue(SafeQueue queue)
    {
        if (queue.Truncated || queue.UnreservedSafeNonces.Count > 0 ||
            queue.Operations.Any(o => o.Blocking && !o.Stale) || queue.Transfers.Any(t => t.Blocking && !t.Stale))
            throw new WalletError("Check the assigned admin Safe and resolve earlier queue entries before deployment.");
    }

    public async Task<Deployment> Reserve(Bound bound, string key, CancellationToken ct)
    {
        var reply = await bound.Resources.Requests.ReserveAsync(Deployment.Request(Body()), new() { IdempotencyKey = key }, ct);
        return Deployment.Inspect(reply ?? throw Changed(), chainId, null);
    }

    public async Task<Deployment> Status(Bound bound, Deployment saved, CancellationToken ct) =>
        Deployment.Inspect(await bound.Resources.Requests.ReceiptAsync(saved.Id, ct) ?? throw Changed(), chainId, saved);
}
