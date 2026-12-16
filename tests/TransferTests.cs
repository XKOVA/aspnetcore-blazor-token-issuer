using System.Text.Json;
using TokenIssuer.Domain;
using TokenIssuer.Holder;
using XKOVA.SDK.Models;

internal static class TransferTests
{
    public static void Run(Action<bool, string> check)
    {
        const string vector = """{"primaryType":"ForwardRequest","types":{"ForwardRequest":[{"name":"from","type":"address"},{"name":"to","type":"address"},{"name":"value","type":"uint256"},{"name":"gas","type":"uint256"},{"name":"nonce","type":"uint256"},{"name":"deadline","type":"uint48"},{"name":"data","type":"bytes"}]},"domain":{"name":"Synthetic","version":"1","chainId":43113,"verifyingContract":"0x4444444444444444444444444444444444444444"},"message":{"from":"0x1111111111111111111111111111111111111111","to":"0x2222222222222222222222222222222222222222","value":"0","gas":"120000","nonce":"14","deadline":"1900000300","data":"0xa9059cbb0000000000000000000000003333333333333333333333333333333333333333000000000000000000000000000000000000000000000004e200000000002be2"}}""";
        const string digest = "0x2c7604b2c705311f99c61bb0f4dc47da2884c6675a5bcf944c6f0d76d3bf16e6";
        var setup = new Forwarder("0x4444444444444444444444444444444444444444", "Synthetic", "1");
        var intent = new Transfer("example-token", "0x2222222222222222222222222222222222222222", "0x1111111111111111111111111111111111111111",
            "0x3333333333333333333333333333333333333333", "90071992547409931234", 6, setup);
        var time = DateTimeOffset.FromUnixTimeSeconds(1900000000);
        var json = new JsonSerializerOptions();
        json.Converters.Add(new XKOVABigIntegerConverter());
        ForwardRequestEip712TypedData Parse(string text) => JsonSerializer.Deserialize<ForwardRequestEip712TypedData>(text, json)!;
        var typed = Parse(vector);
        check(TransferReview.Calldata(intent) == typed.Message.Data, "viem ERC-20 calldata match");
        check(TransferReview.Verify(intent, typed, time) == digest, "viem forwarder digest match");
        void Reject(Action action, string name)
        {
            try { action(); } catch (WalletError) { check(true, name); return; }
            throw new Exception("Accepted " + name);
        }
        Reject(() => TransferReview.Verify(intent with { Recipient = intent.Sender }, typed, time), "self transfer");
        Reject(() => TransferReview.Verify(intent with { Units = "90071992547409931235" }, typed, time), "base unit drift");
        Reject(() => TransferReview.Verify(intent with { Forwarder = setup with { Version = "2" } }, typed, time), "untrusted forwarder");
        Reject(() => TransferReview.Verify(intent, typed, time.AddMinutes(5)), "expired deadline");
        Reject(() => TransferReview.Verify(intent, typed, time.AddHours(-1)), "unbounded deadline");
        Reject(() => TransferReview.Verify(intent, Parse(vector.Replace("43113", "43114")), time), "wrong network");
        Reject(() => TransferReview.Verify(intent, Parse(vector.Replace("a9059cbb", "a9059cba")), time), "unexpected method");
        Reject(() => TransferReview.Verify(intent, Parse(vector.Replace("120000", "0")), time), "zero gas");
        Reject(() => TransferReview.Integer("01"), "noncanonical units");
        var pending = new Pending(intent, "build", "relay", time, "Built", "operation", time, digest, "1900000300");
        TokenizationOperation Response(string status, string? tx, ForwardRequestEip712TypedData? signed) => new()
        {
            Id = "operation",
            CustomerTokenId = intent.Token,
            Kind = "gasless_relay",
            Status = status,
            To = intent.Recipient,
            Chain = new() { Ref = "43113", Kind = "evm", Name = "Fuji", IsTestnet = true, NativeSymbol = "AVAX" },
            From = intent.Sender,
            Amount = intent.Units,
            ForwardRequestTypedData = signed,
            TxHash = tx,
            Role = null,
            Account = null,
            Addresses = null,
            AccessRegistryProxyAddress = null,
            SafeTxHash = null,
            Threshold = 0,
            Signatures = [],
            ThresholdMet = false,
            TypedData = null,
            AuthorityId = null,
            AmountCapRaw = null,
            FunctionName = null,
            ModuleTypedData = null,
            ModuleTxHash = null,
            RawContract = null,
            RawFunction = null,
            RawArgs = null,
            FailureReasonCode = null,
            FailureReasonDetail = null,
            FailureRetryable = false,
            CreatedAt = "",
            UpdatedAt = ""
        };
        check(HolderTransfers.Reconcile(pending, Response("pending_sign", null, typed)).Phase == "Ready to Sign", "exact operation");
        Reject(() => HolderTransfers.Reconcile(pending, Response("pending_sign", null, null)), "missing signable");
        Reject(() => HolderTransfers.Reconcile(pending, Response("pending_sign", null, Parse(vector.Replace("\"14\"", "\"15\"")))), "changed forwarder nonce");
        Reject(() => HolderTransfers.Reconcile(pending, Response("confirmed", null, null)), "confirmation without hash");
        var unknown = pending with { Phase = "Relay Unknown" };
        check(HolderTransfers.Reconcile(unknown, Response("pending_sign", null, typed)).Phase == "Relay Unknown", "relay replay blocked");
        var tx = "0x" + new string('f', 64);
        var relayed = HolderTransfers.Reconcile(unknown, Response("relayed", tx, null));
        check(relayed.Phase == "Awaiting Confirmation", "submitted only");
        Reject(() => HolderTransfers.Reconcile(relayed, Response("confirmed", digest, null)), "transaction replacement");
        check(HolderTransfers.Reconcile(relayed, Response("confirmed", tx, null)).Phase == "Confirmed", "bound on-chain confirmation");
    }
}
