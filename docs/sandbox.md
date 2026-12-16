# Workforce Sandbox Setup

The preview uses synthetic identities. Run these steps only with a dedicated sandbox workspace, a test directory and disposable test assets. Live compatibility is pending.

1. In [XKOVA Console](https://console.xkova.com/), choose your sandbox workspace. Register a dedicated workforce application with the `token` and `treasury` product scopes, bound to a sandbox key that carries `workforce_auth`, `token` and `treasury`. Deployment checks the token scope on the key, and staff read the assigned control Safe through the treasury scope. Use the exact origin `https://localhost:7446` and login return `https://localhost:7446/login/return`. Enable fresh action authorization. Assign staff individually. Keep the workspace operator separate from the staff who can approve or execute actions.
2. Register a single-tenant **Web** application in [Microsoft Entra](https://entra.microsoft.com/). Register that login return and `https://localhost:7446/action/return`. Match the v2.0 tenant issuer and application GUID to the workforce trust. Configure the ID token to include auth_time. Require the methods and authentication context set by your workforce policy. If Entra cannot provide them, stop at the failed verification. Never relax the policy to complete a test.
3. In the [customer API reference](https://docs.xkova.com/), compare authorization for every operation you enable with the Console key preview. Use a sandbox credential for the registered application and a separate tenant queue reader limited to treasury.read. Do not substitute an owner key. Resolve pending approvals in the Console. Resource assignments and the signed-in human determine staff authority.
4. Use a dedicated SQL Server database with encrypted transport. The startup identity needs permission for the initial migration in dbo and application locks. Use a distinct, stable random vault key per installation. Protect the database backup and key separately. Losing either can strand uncertain work. Never clear the database to retry a transfer.

## Server Configuration

For deployment, give the issuing staff member `tokenize_admin` and `treasury_viewer` in Team and in the application's narrowed admission. Assign the exact control wallet and delegate ERC-20 deployment. The app checks that wallet through the staff session before using the separate read-only tenant key to check the Safe queue. An incomplete queue or unreserved nonce blocks deployment. The queue key grants no staff signing authority. The control wallet is a treasury vault, so each of its owners who signs token operations also needs `treasury_signer` (or `treasury_admin`) in Team, alongside their token role, and both the control wallet and the token in their admission's assigned resources. XKOVA refuses to start hosted signing for an owner without it.

| Variable | Source and purpose | Sensitivity |
| --- | --- | --- |
| `ISSUER_MODE` | Set to `sandbox` only after configuration | Mode |
| `ISSUER_DATABASE` | SQL Server connection string for this installation | Secret |
| `ISSUER_VAULT_KEY` | Base64 of 32 cryptographically random bytes | Secret |
| `ENTRA_TENANT_ID`, `ENTRA_CLIENT_ID` | Directory and application GUIDs | Registration IDs |
| `ENTRA_CLIENT_SECRET` | Web application credential | Secret |
| `XKOVA_APPLICATION`, `XKOVA_WORKSPACE` | Workforce application and sandbox workspace IDs | Internal IDs |
| `XKOVA_WORKFORCE_KEY` | Registered workforce selector | Server only |
| `XKOVA_API_KEY`, `XKOVA_QUEUE_API_KEY` | Dedicated sandbox application and queue keys | Secrets |
| `XKOVA_CHAIN_REF` | Numeric EVM test chain reference from the supported network catalog | Network |
| `XKOVA_CONTROL_WALLET` | Active treasury wallet ID assigned to the deploying staff member and bound to the same admin Safe | Internal ID |
| `XKOVA_ADMIN_SAFE` | Verified admin Safe address for the selected test chain | Address |
| `XKOVA_CHAIN_ID` | Matching XKOVA test chain UUID | Catalog ID |
| `XKOVA_TOKEN_ID` | Assigned customer ERC-20 ID. Omit only for initial deployment. | Internal ID |

Delegate creation only to the issuing staff. Review deployment of Harbor Credit (HBR, six decimals, allowlist). Reserve the deployment and inspect the exact request. For a governance hold, use Check Request Receipt until approval is ready, then review the current version. An unresolved dispatch must stay blocked. After acceptance, save the returned token ID, assign it to authorized staff, set the token ID and restart. Sign in as the original deploying staff member, refresh the accepted request, and close it after the newly assigned token read succeeds. Compare its admin Safe against the configured address. Review the pending registry attachment by operation ID with both assigned owners. Check the attachment state before adding an address or minting. Check each returned operation and transaction hash through confirmation. A separate token viewer should have just token.read and the token resource scope. For the separate holder process, see below.

## Run the Member Holder Separately

The holder process uses the same project with `ISSUER_MODE=holder` and defaults to port 7447. Use a separate environment and browser profile from the workforce process. Cookies on localhost do not isolate ports. Do not export staff credentials into this process. This mode requires an already provisioned, active non-custodial wallet on Fuji and an assigned ERC-20 with confirmed access registry. Use distinct test holders.

1. Register a second single-tenant Microsoft Entra web application for members. Use the web redirect `https://localhost:7447/login/return` and require the authentication timestamp. Configure the v2 tenant issuer, application audience, RS256 signing keys and nonce checks in a dedicated member OIDC registration in the sandbox. Register the exact origin `https://localhost:7447` and login return with purpose `authorization_result`.
2. Use the member registration's `ENTRA_TENANT_ID`, `ENTRA_CLIENT_ID`, `ENTRA_CLIENT_SECRET`, `XKOVA_WORKSPACE` and `XKOVA_APPLICATION`. Provide its tenant ID as `XKOVA_TENANT_ID`, its publishable key as `XKOVA_PUBLISHABLE_KEY`, its namespace as `XKOVA_PROVIDER_NAMESPACE` and its current numeric configuration version as `XKOVA_CONFIG_VERSION`. Keep the client secret private. Verify that startup reads the registered trust before opening login.
3. Set `XKOVA_API_KEY` to the dedicated member runtime key and `XKOVA_RELAY_KEY` to a distinct tenant key restricted to token reads, contract reads, gasless transfer build, hosted relay and operation reads for this test token. Check authorization in the API reference and preview the effective permission set in Console. Both keys are server secrets.
4. Provide `XKOVA_TOKEN_ID`, `XKOVA_CHAIN_ID` and the verified Fuji ERC-20 proxy as `XKOVA_TOKEN_ADDRESS`. Pin the approved forwarder deployment with `XKOVA_FORWARDER_ADDRESS`, `XKOVA_FORWARDER_NAME` and `XKOVA_FORWARDER_VERSION`. Obtain them from verified deployment information before building any operation. Do not infer these values from a proposed transaction.
5. Use an independent SQL Server database and key in `HOLDER_DATABASE` and `HOLDER_VAULT_KEY`. Both are server secrets. Keep the encryption key stable for recovery. Use the same build and run commands as the README.

Sign in as the holder. Check both addresses against the registry and review the displayed amount before building. Compare the hosted signing request with the saved digest and review. Refresh after signing and explicitly relay the same operation once. Only a confirmed operation with its transaction hash can finish the transfer. If a build or relay outcome is unknown, preserve the saved work. An unknown build without an operation reference needs manual reconciliation.

See [signed webhook setup and retention](webhooks.md) for optional read-only event processing.
