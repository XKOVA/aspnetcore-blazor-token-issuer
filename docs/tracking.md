# Token Issuer Status

Maintainers own [TI-01 through TI-04](implementation-plan.md). Local validation is in progress.

The preview covers token governance, duplicate owner refusal, nonce blocking and holder transfers. Twelve deployment cases exercise reservation identity, approval versions and uncertain outcomes. The separate holder tests check forwarder digests, calldata, expiry, transaction identity and relay ambiguity. SQL Server and Entra Local results below apply to staff. The holder process requires separate verification.

Live acceptance is pending for staff assignments, deployment, registry attachment, allowlisting, pause and resume, mint refusal for a reader, authorized mint and a holder transfer with confirmed receipts.

See [compatibility evidence](compatibility.md) for the tested revision and outstanding checks.

The preview guide is available from the header. The local Chromium suite passed three guide cases on a separate preview server, including both viewport sizes, keyboard navigation, current-work recovery, missing controls and focus inside the receipt. Navigation leaves application actions to the user. See [the tour tests](../tests/browser/guide.spec.mjs). This evidence covers synthetic preview only.

The [optional webhook handler](webhooks.md) verifies signed raw bytes and records encrypted deliveries. Synthetic checks cover malformed deliveries and delayed acknowledgement. Qualify resource reads with a real sandbox observer key before enabling this feature for a live test.
