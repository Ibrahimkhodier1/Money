# ZATCA Connector (.NET 8)

A self-hosted API that connects any POS, ERP or billing app to ZATCA's **Fatoora** e-invoicing platform (Saudi Arabia, Phase 2 / Integration phase).

A client system sends a simple JSON invoice. The connector:

- builds the UBL 2.1 XML
- calculates VAT and totals
- signs the document (XAdES, ECDSA secp256k1)
- generates the QR code
- keeps the invoice chain (ICV + previous-invoice hash)
- **clears** standard (B2B) documents or **reports** simplified (B2C) documents with ZATCA
- retries automatically when ZATCA is unreachable

It also runs the full **onboarding** flow for each client business: CSR → compliance CSID → compliance checks → production CSID.

**Zero third-party packages.** Only the .NET 8 SDK and ASP.NET Core shared framework, which keeps the code easy to security-review.

---

## What has been verified

| Check | How | Result |
|---|---|---|
| Invoice hash, signed-properties digest, certificate digest, ECDSA signature, QR | Reproduced against the **signed sample invoices in ZATCA's official SDK** | ✅ byte-for-byte match |
| Generated invoices, credit notes, debit notes (standard + simplified, discounts, zero-rated lines) | Validated with ZATCA SDK's **UBL 2.1 XSD + EN 16931 rules + ZATCA KSA rules** | ✅ 0 errors, 0 warnings |
| CSR format | Parsed with OpenSSL / .NET; subject, template extension and SAN fields in ZATCA's order | ✅ |
| Full API flow: onboarding, clearance, reporting, rejections, outage + automatic retry, restart persistence, chain continuity | `scripts/e2e-mock.sh` against the built-in mock ZATCA | ✅ 19/19 |
| Live ZATCA sandbox | **Not yet run.** The build environment could not reach ZATCA's servers | ⏳ your first step (below) |

---

## Project layout

```
src/ZatcaConnector.Core     Engine: models, VAT calculator, UBL builder, hashing, signing, QR, CSR, Fatoora client
src/ZatcaConnector.Api      Multi-client REST API: onboarding, invoices, storage, encryption, retry worker, mock ZATCA
tests/ZatcaConnector.Tests  Self-test runner (checks the engine against ZATCA SDK samples)
scripts/e2e-mock.sh         End-to-end API test against the mock
tools/zatca_validate.py     Offline validation with ZATCA's own XSD/schematron files
requests.http               Ready-made example requests
```

---

## Quick start (local, no ZATCA needed)

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download).

```bash
# 1. Engine self-tests (checks the crypto against ZATCA's official samples)
dotnet run --project tests/ZatcaConnector.Tests

# 2. Start the API with the built-in mock ZATCA (Development settings)
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/ZatcaConnector.Api
#   Windows PowerShell:  $env:ASPNETCORE_ENVIRONMENT="Development"; dotnet run --project src/ZatcaConnector.Api

# 3. In another terminal: full end-to-end test (needs curl + jq; on Windows use Git Bash or WSL)
bash scripts/e2e-mock.sh
```

Development settings (`appsettings.Development.json`):

- admin key: `dev-admin-key-change-me`
- mock ZATCA: enabled at `/mock-zatca`
- address: `http://localhost:5080`

---

## Step 1 for you: test against ZATCA's real sandbox

ZATCA's developer portal sandbox is free and needs no taxpayer account.

1. Start the API **without** the mock. Use any environment other than Development, and set an admin key:
   ```bash
   export Connector__AdminApiKey="a-long-random-secret"
   dotnet run --project src/ZatcaConnector.Api --urls http://localhost:5080
   ```
2. Create a client with `"environment": "Sandbox"` (see `requests.http`). Save the returned `apiKey`.
3. Onboard: `POST /api/onboarding` with the developer portal's test OTP. The portal documents a fixed value, commonly `123345`.
   - The response lists every step, including the 6 compliance checks with ZATCA's messages.
   - Sandbox may return a shared test certificate that doesn't match your key. The connector allows this **in Sandbox only** and notes it in the steps.
4. Issue invoices with `POST /api/invoices`, then check the status, warnings and errors in the response.

If ZATCA reports a rule error, the error code (for example `BR-KSA-xx`) is in the `errors` array. Send it to me and I'll fix the generator.

## Going live for a real client

1. **Simulation.** Create the client with `"environment": "Simulation"`. The taxpayer logs in to the Fatoora simulation portal and generates an OTP (valid about 1 hour). Call `POST /api/onboarding` with that OTP, then issue test invoices.
2. **Production.** Same steps with `"environment": "Production"` and an OTP from the live Fatoora portal.
3. **Renewal.** When the certificate nears expiry (`certificateExpiresUtc` in `/api/me`), run onboarding again with a new OTP. The invoice chain continues.

---

## API reference

Every client call needs the header `X-Api-Key`. Admin calls need `X-Admin-Key`.

| Method | Path | Purpose |
|---|---|---|
| POST | `/admin/tenants` | Create a client business (returns its API key once) |
| GET | `/admin/tenants`, `/admin/tenants/{id}` | List clients / onboarding log |
| POST | `/admin/tenants/{id}/rotate-key` | Issue a new API key |
| GET | `/api/me` | Client status, certificate expiry, invoice count |
| POST | `/api/onboarding` `{ "otp": "…" }` | Run full ZATCA onboarding |
| POST | `/api/invoices` | Issue an invoice, credit note or debit note |
| POST | `/api/invoices/validate` | Check input and see totals without issuing |
| GET | `/api/invoices?status=Pending&take=50` | List documents |
| GET | `/api/invoices/{id}` | Status, QR, totals, ZATCA messages |
| GET | `/api/invoices/{id}/xml` | Final XML (ZATCA-stamped for standard invoices) |
| GET | `/api/invoices/{id}/verify` | Re-check the signature and QR |
| POST | `/api/invoices/{id}/retry` | Retry a Pending/Failed document now |
| GET | `/health` | Liveness |

### Invoice fields (`POST /api/invoices`)

| Field | Notes |
|---|---|
| `invoiceNumber` | Your number. Must be unique per client; a duplicate returns 409, so retries are safe |
| `category` | `Simplified` (B2C, reported) or `Standard` (B2B, cleared) |
| `kind` | `Invoice` (default), `CreditNote` or `DebitNote`. Notes need `billingReference` and `reason` |
| `issueDate`, `issueTime` | Optional; default is now, Riyadh time |
| `supplyDate` | Optional; defaults to issue date for standard invoices |
| `paymentMeansCode` | `10` cash, `30` credit, `42` bank transfer, `48` card, `1` other |
| `buyer` | Required for Standard: `name`, `vatNumber` (or `idScheme` + `idValue`), full `address` |
| `lines[]` | `name`, `quantity`, `unitPrice` (before VAT), optional `unitDiscount`, `vatCategory` (`S`/`Z`/`E`/`O`), `vatRate` (default 15) |
| Zero-rated / exempt lines | Also need `exemptionReasonCode` (e.g. `VATEX-SA-32`) and `exemptionReason` |

### Document status and what the POS should do

| Status | HTTP | Meaning / action |
|---|---|---|
| `Reported` / `ReportedWithWarnings` | 201 | B2C done. Print the `qrCode` on the receipt. Fix any warnings going forward |
| `Cleared` / `ClearedWithWarnings` | 201 | B2B done. Send the buyer the XML from `/xml` (ZATCA-stamped) |
| `Pending` | 202 | ZATCA unreachable; retried automatically. B2C receipts can still be printed (reporting window is 24h); **B2B must wait for Cleared** |
| `Rejected` | 422 | ZATCA refused it. Don't hand it out; fix the data and issue a new document |
| `Failed` | 502 | Certificate/authentication problem; re-onboard, then retry |

---

## Security and operations checklist (before real clients)

- **HTTPS.** Run behind a reverse proxy (Nginx, IIS, Caddy, Azure App Service) with TLS. Never expose plain HTTP.
- **Admin key.** Set `Connector__AdminApiKey` from a secret store. Never commit it.
- **Encryption keys.** Private keys and ZATCA secrets are encrypted with ASP.NET Data Protection.
  - Windows: the key ring is DPAPI-protected.
  - Linux/Docker: protect it with a certificate or a cloud key vault.
  - Back up the `dp-keys` folder; losing it means re-onboarding every client.
- **Backups.** The `data` folder holds the invoice chain and every document. ZATCA requires retention (6 years), so back it up daily.
- **Mock off.** `EnableMockZatca` must be `false` outside development. It is in `appsettings.json`.
- **Scale.** File storage suits a single server. Move to a database (EF Core + SQL Server/PostgreSQL) behind `IConnectorStore` before running several instances.

---

## Not built yet (roadmap)

1. Database storage (EF Core) and an admin dashboard
2. PDF/A-3 invoice with the XML embedded, for sending B2B invoices to buyers
3. Document-level discounts/charges, non-SAR currencies, prepayment/advance invoices
4. Special invoice flags (third-party, nominal, export, summary, self-billed)
5. Several EGS units (branches/devices) per client
6. Certificate-expiry reminders, rate limiting, OpenAPI/Swagger page
7. Webhooks to tell the POS when a Pending document is accepted

## Notes

- Test fixtures in `tests/ZatcaConnector.Tests/Fixtures` are the public sample invoices, test certificate and test key distributed with ZATCA's SDK. They're for verification only.
- Clients can use any compliant solution; ZATCA's solution-provider directory listing is optional. To be listed, apply through ZATCA's qualification program once the product is stable.
