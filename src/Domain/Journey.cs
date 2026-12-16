using System.Numerics;
namespace TokenIssuer.Domain;

public sealed class Journey
{
    public static readonly string[] Actors = ["Administrator", "Owner A", "Owner B", "Alice", "Bob", "Viewer"];
    public const string Label = "Asset Tokenization", Title = "From Deployment to Mint",
        Intro = "Deploy a governed test token, authorize its holders and verify a transfer between two wallets.",
        Teaching = "The admin Safe governs issuance. Only Alice can transfer from her own balance. A token read must confirm the access registry before minting.",
        DefaultAmount = "10";
    private BigInteger supply, alice, bob, units;
    private int nonce = 1;
    private bool deployed, attached, listed, paused, submitted, blocked;
    private string? operation, receipt;
    private readonly HashSet<string> owners = [];
    private string Text(BigInteger n) => Amounts.Text(n, 6);
    public View View(string version, string? actor)
    {
        var steps = new List<Step>();
        var admin = actor == "Administrator";
        var holder = operation == "Transfer";
        var idle = operation == null && !blocked;
        var showAmount = false;
        if (admin && idle)
        {
            if (!deployed) steps.Add(new("deploy", "Deploy Token"));
            else if (!attached) steps.Add(new("attach", "Attach Access Registry"));
            else if (!listed) steps.Add(new("allow", "Allow Alice and Bob"));
            else if (paused) steps.Add(new("resume", "Resume Token"));
            else { steps.Add(new("mint", "Mint to Alice")); steps.Add(new("pause", "Pause Token", true)); showAmount = true; }
            steps.Add(new("block", "Simulate Blocked Nonce", true));
        }
        if (actor == "Alice" && idle && listed && !paused && alice > 0)
        { steps.Add(new("transfer", "Review Transfer to Bob")); showAmount = true; }
        if (blocked && admin) steps.Add(new("clear", "Cancel Earlier Operation"));
        if (operation != null && !submitted)
        {
            if (holder && actor == "Alice") steps.Add(new("sign", "Simulate Holder Signature"));
            if (!holder && actor is "Owner A" or "Owner B" && !owners.Contains(actor!))
                steps.Add(new("sign", "Simulate Owner Signature"));
        }
        if (submitted) steps.Add(new("read", "Check Confirmation"));
        var status = blocked ? "Nonce Blocked" : submitted ? "Awaiting Confirmation" : operation != null ? "Awaiting Signature" :
            !deployed ? "Ready to Deploy" : !attached ? "Registry Required" : !listed ? "Allowlist Required" : paused ? "Paused" : "Active";
        var hint = blocked ? "Resolve the earlier operation before using this Safe." : submitted ? "Read the confirmed transaction to apply the change." :
            operation != null ? holder ? "Alice must sign her exact transfer." : "Switch to each Safe owner to review and approve this change." :
            !listed ? "The administrator starts each operation. The Safe has two independent owners." :
            paused ? "Transfers and minting are paused." : "Mint to Alice as administrator. Switch to Alice to pay Bob.";
        return new(version, actor, "Harbor Credit", Text(supply), "HBR", status, $"Alice · {Text(alice)} HBR   /   Bob · {Text(bob)} HBR", hint,
            operation == null ? null : operation + (operation is "Mint" or "Transfer" ? $" {Text(units)} HBR to {(holder ? "Bob" : "Alice")}" : ""),
            nonce, owners.Count, owners.Count == 0 ? "None" : string.Join(", ", owners),
            blocked ? $"Previous operation at {nonce}" : operation != null && !holder ? $"{operation} at {nonce}" : "No waiting Safe operations.", showAmount, steps.ToArray(), receipt);
    }
    public void Apply(string actor, Command input, DateTimeOffset now)
    {
        if (!View("", actor).Actions.Any(s => s.Id == input.Action)) throw new WalletError("This role cannot perform that operation in the current token state.", 403);
        switch (input.Action)
        {
            case "block": blocked = true; return;
            case "clear": blocked = false; return;
            case "sign":
                if (operation == "Transfer") submitted = true;
                else { owners.Add(actor); submitted = owners.Count == 2; }
                return;
            case "read":
                switch (operation)
                {
                    case "Deploy": deployed = true; break;
                    case "Attach": attached = true; break;
                    case "Allow": listed = true; break;
                    case "Mint": supply += units; alice += units; break;
                    case "Pause": paused = true; break;
                    case "Resume": paused = false; break;
                    case "Transfer":
                        if (!listed || paused || units > alice) throw new WalletError("Transfer no longer permitted.");
                        alice -= units; bob += units; break;
                }
                receipt = $"{operation} confirmed at {now:u}. Supply {Text(supply)} HBR, Alice {Text(alice)}, Bob {Text(bob)}.";
                if (operation != "Transfer") nonce++;
                operation = null; owners.Clear(); submitted = false; return;
            case "mint":
            case "transfer":
                var amount = Amounts.Units(input.Amount, 6);
                if (input.Action == "mint" && supply + amount > Amounts.Units("1000000", 6)) throw new WalletError("The supply cap is one million HBR.");
                if (input.Action == "transfer" && amount > alice) throw new WalletError("Alice has insufficient funds.");
                units = amount; break;
        }
        receipt = null;
        operation = char.ToUpperInvariant(input.Action[0]) + input.Action[1..];
    }
}
