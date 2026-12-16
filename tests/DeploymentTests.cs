using System.Text.Json;
using TokenIssuer.Domain;
using TokenIssuer.Infrastructure;
using XKOVA.SDK.Models;

internal static class DeploymentTests
{
    public static void Run(Action<bool, string> check)
    {
        var chain = Guid.NewGuid().ToString("D");
        var id = Guid.NewGuid().ToString("D");
        var token = "ctk_" + new string('a', 22);
        var safe = "0x" + new string('1', 40);
        SafeQueue Queue(bool truncated, bool gap) => new()
        {
            SafeAddress = safe,
            ChainId = chain,
            OnChainSafeNonce = 0,
            ConsumedSafeNonceFloor = 0,
            NextSafeNonce = gap ? 1 : 0,
            Truncated = truncated,
            Operations = [],
            Transfers = [],
            UnreservedSafeNonces = gap ? [0] : []
        };
        Product.RequireClearQueue(Queue(false, false));
        foreach (var truncated in new[] { true, false })
        {
            var refused = false;
            try { Product.RequireClearQueue(Queue(truncated, !truncated)); }
            catch (WalletError) { refused = true; }
            check(refused, truncated ? "truncated queue blocks deployment" : "unreserved nonce blocks deployment");
        }
        var body = Deployment.Request(new() { Name = "Example", Symbol = "EX", ChainId = chain, AdminSafeAddress = safe, Decimals = 6, AccessControl = "allowlist" });
        var request = body.Json.GetProperty("request_body");
        check(request.GetProperty("decimals").GetInt32() == 6 && request.GetProperty("chain_id").GetString() == chain &&
              request.GetProperty("adminSafeAddress").GetString() == safe && request.GetProperty("accessControl").GetString() == "allowlist",
              "reservation uses exact deployment body");
        WorkforceRequestReceipt Receipt(string state = "reserved", string outcome = "unresolved", string? selected = null, string? requestId = null,
            string? target = null, string? fingerprint = null, string? status = null, int version = 1) => new()
            {
                RequestId = requestId ?? id,
                ChainId = chain,
                Operation = Deployment.Name,
                RequestKind = "creation",
                TargetResourceId = target,
                ReservedResourceId = new(JsonSerializer.SerializeToElement(selected ?? token)),
                OperationId = null,
                State = state,
                Outcome = outcome,
                Approval = fingerprint == null ? null : new()
                {
                    ApprovalRequestId = "areq_" + new string('b', 22),
                    Fingerprint = fingerprint,
                    Version = version,
                    RequirementVersion = 1,
                    State = status ?? "pending"
                },
                ResultReference = null,
                AssignmentRequired = true
            };
        var saved = Deployment.Inspect(Receipt(), chain, null);
        check(saved.CanSubmit && saved.PhaseAfterRead("Unknown") == "Unknown", "uncertain deploy remains blocked");
        void Refuse(WorkforceRequestReceipt row, Deployment expected, string reason)
        {
            try { Deployment.Inspect(row, chain, expected); } catch (WalletError) { check(true, reason); return; }
            throw new Exception(reason);
        }
        Refuse(Receipt(selected: "ctk_" + new string('c', 22)), saved, "different reserved token");
        Refuse(Receipt(requestId: Guid.NewGuid().ToString("D")), saved, "different request");
        Refuse(Receipt(target: "vlt_" + new string('a', 22)), saved, "creation with mutation target");
        Refuse(Receipt("committed", "unresolved"), saved, "inconsistent commitment");
        Refuse(Receipt("held", "no_effect"), saved, "missing approval pin");
        var held = Deployment.Inspect(Receipt("held", "no_effect", fingerprint: "one"), chain, saved);
        check(!held.CanSubmit && held.PhaseAfterRead("Unknown") == "Held", "governance pending");
        Refuse(Receipt("held", "no_effect", fingerprint: "two", status: "ready"), held, "changed approval fingerprint");
        Refuse(Receipt(), held, "regressed approval");
        var ready = Deployment.Inspect(Receipt("held", "no_effect", fingerprint: "one", status: "ready", version: 2), chain, held);
        check(ready != held && ready.PhaseAfterRead("Unknown") == "Review", "ready version requires new review");
        var accepted = Deployment.Inspect(Receipt("committed", "accepted", fingerprint: "one", status: "ready", version: 2), chain, ready);
        check(!accepted.CanSubmit && accepted.PhaseAfterRead("Unknown") == "Accepted", "acceptance is not settlement");
    }
}
