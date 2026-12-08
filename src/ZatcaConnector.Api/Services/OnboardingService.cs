using ZatcaConnector.Api.Storage;
using ZatcaConnector.Core;
using ZatcaConnector.Core.Crypto;
using ZatcaConnector.Core.Fatoora;
using ZatcaConnector.Core.Models;
using ZatcaConnector.Core.Validation;
using ZatcaConnector.Core.Xml;

namespace ZatcaConnector.Api.Services;

public sealed class ConnectorOptions
{
    public string DataDirectory { get; set; } = "data";
    /// <summary>Required for /admin endpoints. Set via environment variable Connector__AdminApiKey.</summary>
    public string? AdminApiKey { get; set; }
    /// <summary>Testing only: send all Fatoora calls to this URL instead of ZATCA (e.g. the built-in mock).</summary>
    public string? FatooraBaseUrlOverride { get; set; }
    /// <summary>Testing only: expose a fake ZATCA at /mock-zatca. Never enable in production.</summary>
    public bool EnableMockZatca { get; set; }
    public int RetryIntervalSeconds { get; set; } = 60;
}

public sealed class FatooraFactory(IHttpClientFactory http, Microsoft.Extensions.Options.IOptions<ConnectorOptions> opts)
{
    public FatooraClient For(ZatcaEnvironment env) => new(http.CreateClient("fatoora"), env, opts.Value.FatooraBaseUrlOverride);
}

public sealed record OnboardingStep(string Step, bool Ok, string Detail);
public sealed record OnboardingResult(bool Success, OnboardingStatus Status, IReadOnlyList<OnboardingStep> Steps, DateTime? CertificateExpiresUtc);

/// <summary>
/// Full ZATCA onboarding for one EGS unit:
/// key + CSR → compliance CSID (with OTP) → compliance checks (sample invoice/credit/debit per supported type)
/// → production CSID. Secrets are encrypted before they are stored.
/// </summary>
public sealed class OnboardingService(IConnectorStore store, Secrets secrets, FatooraFactory fatoora, ILogger<OnboardingService> log)
{
    public async Task<OnboardingResult> OnboardAsync(TenantRecord tenant, string otp, CancellationToken ct)
    {
        var steps = new List<OnboardingStep>();
        void Step(string name, bool ok, string detail)
        {
            steps.Add(new OnboardingStep(name, ok, detail));
            tenant.OnboardingLog.Add($"{DateTime.UtcNow:u} {(ok ? "OK " : "ERR")} {name}: {detail}");
            if (tenant.OnboardingLog.Count > 100) tenant.OnboardingLog.RemoveRange(0, tenant.OnboardingLog.Count - 100);
        }

        OnboardingResult Fail(string error)
        {
            tenant.OnboardingStatus = tenant.EncryptedProductionToken != null ? OnboardingStatus.Active : OnboardingStatus.Failed;
            tenant.OnboardingError = error;
            store.SaveTenant(tenant);
            return new OnboardingResult(false, tenant.OnboardingStatus, steps, tenant.CertificateExpiresUtc);
        }

        var sellerErrors = InvoiceValidator.ValidateSeller(tenant.Seller);
        if (sellerErrors.Count > 0)
        {
            Step("validate-seller", false, string.Join(" ", sellerErrors));
            return Fail("Seller details are invalid.");
        }

        var client = fatoora.For(tenant.Environment);
        try
        {
            // 1. Key pair + CSR
            var csr = CsrGenerator.Generate(tenant.Seller, tenant.Egs, tenant.Environment);
            Step("generate-csr", true, $"CN={csr.CommonName}, template={ZatcaEndpoints.CertificateTemplate(tenant.Environment)}");

            // 2. Compliance CSID
            var compliance = await client.RequestComplianceCsidAsync(csr.CsrBase64ForZatca, otp, ct);
            Step("compliance-csid", true, $"requestID={compliance.RequestId}");

            using var complianceCreds = new SigningCredentials(compliance.BinarySecurityToken, SigningCredentials.LoadPrivateKey(csr.PrivateKeyPkcs8Base64));
            if (!complianceCreds.KeyMatchesCertificate())
            {
                if (tenant.Environment != ZatcaEnvironment.Sandbox)
                {
                    Step("check-certificate", false, "The certificate returned by ZATCA does not match the generated key.");
                    return Fail("Certificate/key mismatch.");
                }
                Step("check-certificate", true, "Sandbox returned a shared test certificate that does not match our key (expected on the developer portal).");
            }

            // 3. Compliance checks
            long icv = 1;
            var pih = ChainInfo.InitialPih;
            foreach (var doc in ComplianceSamples.For(tenant.Egs.InvoiceTypes))
            {
                var p = InvoiceEngine.Prepare(doc, tenant.Seller, complianceCreds, icv++, pih);
                pih = p.Signed.InvoiceHash;
                var r = await client.CheckComplianceAsync(compliance.BinarySecurityToken, compliance.Secret, p.Signed.InvoiceHash, p.Uuid, p.Signed.Xml, ct);
                var ok = r.Outcome is SubmissionOutcome.Accepted or SubmissionOutcome.AcceptedWithWarnings;
                var detail = $"{doc.Category} {doc.Kind}: HTTP {r.HttpStatus} {r.Status}" +
                             (r.Errors.Count > 0 ? " | errors: " + string.Join("; ", r.Errors.Select(e => $"{e.Code} {e.Message}")) : "") +
                             (r.Warnings.Count > 0 ? " | warnings: " + string.Join("; ", r.Warnings.Select(e => $"{e.Code} {e.Message}")) : "");
                Step("compliance-check", ok, detail);
                if (!ok) return Fail($"Compliance check failed for {doc.Category} {doc.Kind}.");
            }

            // 4. Production CSID
            var production = await client.RequestProductionCsidAsync(compliance.BinarySecurityToken, compliance.Secret, compliance.RequestId, ct);
            using var prodCreds = new SigningCredentials(production.BinarySecurityToken, SigningCredentials.LoadPrivateKey(csr.PrivateKeyPkcs8Base64));
            if (!prodCreds.KeyMatchesCertificate() && tenant.Environment != ZatcaEnvironment.Sandbox)
            {
                Step("production-csid", false, "Production certificate does not match the generated key.");
                return Fail("Certificate/key mismatch.");
            }
            Step("production-csid", true, $"requestID={production.RequestId}, expires {prodCreds.Certificate.NotAfter:yyyy-MM-dd}");

            tenant.EncryptedPrivateKey = secrets.Protect(csr.PrivateKeyPkcs8Base64);
            tenant.EncryptedProductionToken = secrets.Protect(production.BinarySecurityToken);
            tenant.EncryptedProductionSecret = secrets.Protect(production.Secret);
            tenant.CertificateExpiresUtc = prodCreds.Certificate.NotAfter.ToUniversalTime();
            tenant.OnboardingStatus = OnboardingStatus.Active;
            tenant.OnboardingError = null;
            tenant.OnboardedAtUtc = DateTime.UtcNow;
            if (tenant.LastIcv == 0) tenant.LastInvoiceHash = ChainInfo.InitialPih;
            secrets.Forget(tenant.Id);
            store.SaveTenant(tenant);
            log.LogInformation("Tenant {Tenant} onboarded on {Env}", tenant.Id, tenant.Environment);
            return new OnboardingResult(true, tenant.OnboardingStatus, steps, tenant.CertificateExpiresUtc);
        }
        catch (FatooraException ex)
        {
            Step("zatca-call", false, ex.Message);
            log.LogWarning(ex, "Onboarding failed for {Tenant}", tenant.Id);
            return Fail(ex.Message);
        }
        catch (InvoiceValidationException ex)
        {
            Step("compliance-sample", false, string.Join(" ", ex.Errors));
            return Fail("Could not build compliance samples.");
        }
        catch (HttpRequestException ex)
        {
            Step("network", false, ex.Message);
            return Fail("Could not reach ZATCA: " + ex.Message);
        }
    }
}
