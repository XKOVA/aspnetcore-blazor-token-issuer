using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Nethereum.ABI.EIP712;
using TokenIssuer.Domain;
using TokenIssuer.Infrastructure;
using XKOVA.SDK.Models;

namespace TokenIssuer.Holder;

public sealed record Forwarder(string Address, string Name, string Version);
public sealed record Transfer(string Token, string Contract, string Sender, string Recipient, string Units, int Decimals, Forwarder Forwarder);

/// <summary>Accept only a zero-value Fuji ERC-20 transfer through the configured forwarder.
/// Validate every signed field before exposing the operation to the hosted signing window.</summary>
public static class TransferReview
{
    private static WalletError Invalid() => new("The transfer no longer matches the reviewed address, amount, network or deadline.");
    private static readonly (string Name, string Type)[] Fields = [("from","address"),("to","address"),("value","uint256"),
        ("gas","uint256"),("nonce","uint256"),("deadline","uint48"),("data","bytes")];
    private static readonly (string Name, string Type)[] Domain = [("name", "string"), ("version", "string"), ("chainId", "uint256"), ("verifyingContract", "address")];
    public static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    public static BigInteger Integer(string? value)
    {
        if (value is not { Length: > 0 and <= 78 } || !BigInteger.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            number.ToString(CultureInfo.InvariantCulture) != value || number >= BigInteger.One << 256) throw Invalid();
        return number;
    }

    public static string Calldata(Transfer intent)
    {
        var amount = Integer(intent.Units);
        if (amount <= 0 || Same(intent.Sender, intent.Recipient) || Same(intent.Contract, intent.Recipient)) throw Invalid();
        var address = SafeReview.Address(intent.Recipient)[2..].ToLowerInvariant().PadLeft(64, '0');
        // BigInteger hex formatting may add a sign nibble for high unsigned values.
        return "0xa9059cbb" + address + amount.ToString("x", CultureInfo.InvariantCulture).TrimStart('0').PadLeft(64, '0');
    }

    public static string Verify(Transfer intent, ForwardRequestEip712TypedData typed, DateTimeOffset built)
    {
        var domain = typed.Domain;
        var msg = typed.Message;
        var deadline = Integer(msg.Deadline);
        var timestamp = built.ToUnixTimeSeconds();
        if (typed.PrimaryType != "ForwardRequest" || !typed.Types.ForwardRequest.IsSet ||
            !typed.Types.ForwardRequest.Value.Select(v => (v.Name.Value, v.Type.Value)).SequenceEqual(Fields) ||
            typed.Types.EIP712Domain.IsSet && !typed.Types.EIP712Domain.Value.Select(v => (v.Name.Value, v.Type.Value)).SequenceEqual(Domain) ||
            typed.Types.AdditionalProperties?.Count > 0 || domain.AdditionalProperties?.Count > 0 || msg.AdditionalProperties?.Count > 0 ||
            domain.Name != intent.Forwarder.Name || domain.Version != intent.Forwarder.Version ||
            domain.ChainId != 43113 || !Same(domain.VerifyingContract, intent.Forwarder.Address) ||
            !Same(msg.From, intent.Sender) || !Same(msg.To, intent.Contract) || msg.Value != "0" || Integer(msg.Gas) <= 0 ||
            deadline <= timestamp || deadline > timestamp + 3600 || deadline >= BigInteger.One << 48 || !Same(msg.Data, Calldata(intent))) throw Invalid();
        var obj = new
        {
            primaryType = "ForwardRequest",
            types = new { EIP712Domain = Domain.Select(f => new { name = f.Name, type = f.Type }), ForwardRequest = Fields.Select(f => new { name = f.Name, type = f.Type }) },
            domain = new { name = domain.Name, version = domain.Version, chainId = 43113, verifyingContract = domain.VerifyingContract },
            message = new { from = msg.From, to = msg.To, value = 0, gas = Integer(msg.Gas), nonce = Integer(msg.Nonce), deadline, data = msg.Data }
        };
        var json = new JsonSerializerOptions();
        json.Converters.Add(new XKOVABigIntegerConverter());
        return "0x" + Convert.ToHexStringLower(Eip712TypedDataEncoder.Current.EncodeAndHashTypedData(JsonSerializer.Serialize(obj, json)));
    }
}
