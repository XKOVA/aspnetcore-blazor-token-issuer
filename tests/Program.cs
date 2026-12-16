using TokenIssuer.Domain;
var count = 0;
void Check(bool ok, string name) { if (!ok) throw new Exception(name); Console.WriteLine("PASS " + name); count++; }
void Refuse(Action action, string reason) { try { action(); } catch (WalletError) { Check(true, reason); return; } throw new Exception(reason); }
var app = new PreviewSession(TimeProvider.System);
View Send(string action, string? actor = null, string? amount = null) => app.Apply(new(action, app.Read().Version, actor, amount));
void Govern(string action, string? amount = null)
{
    Send(action, amount: amount);
    Refuse(() => Send("sign"), "administrator cannot sign " + action);
    Send("switch", "Owner A"); Send("sign");
    Refuse(() => Send("sign"), "no duplicate owner " + action);
    Send("switch", "Owner B"); Check(Send("sign").Receipt == null, "signing leaves " + action + " pending");
    Send("read"); Send("switch", "Administrator");
}
Send("login"); Send("block");
Refuse(() => Send("deploy"), "nonce hold"); Send("clear"); Govern("deploy");
Refuse(() => Send("mint", amount: "10"), "attachment required"); Govern("attach");
Refuse(() => Send("mint", amount: "10"), "allowlist required"); Govern("allow");
Refuse(() => Send("mint", amount: "1000001"), "supply cap");
Govern("mint", "35.25"); Govern("pause");
Refuse(() => Send("mint", amount: "1"), "pause blocks mint");
Send("switch", "Alice"); Refuse(() => Send("transfer", amount: "1"), "pause blocks transfer");
Send("switch", "Administrator"); Govern("resume");
Send("switch", "Viewer"); Refuse(() => Send("mint", amount: "1"), "viewer cannot mint");
Send("switch", "Alice"); Refuse(() => Send("transfer", amount: "90"), "balance checked");
Send("transfer", amount: "4"); Send("switch", "Owner A"); Refuse(() => Send("sign"), "staff cannot spend holder funds");
Send("switch", "Alice"); Send("sign"); var confirmed = Send("read");
Check(confirmed.Amount == "35.25" && confirmed.Summary.Contains("31.25") && confirmed.Summary.Contains("Bob · 4"), "holder transfer preserves supply");
SafeTests.Run(Check);
TransferTests.Run(Check);
DeploymentTests.Run(Check);
await ProviderTests.Run(Check);
await EventTests.Run(Check);
if (Environment.GetEnvironmentVariable("ISSUER_TEST_SQLSERVER") is { Length: > 0 } database) await SqlServer.Run(database, Check);
Console.WriteLine($"{count} checks passed");
