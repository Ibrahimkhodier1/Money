using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using ZatcaConnector.Core.Crypto;

namespace ZatcaConnector.Api.Mock;

/// <summary>
/// A local stand-in for ZATCA's Fatoora API, for demos and automated tests without internet access.
/// It issues real certificates for your CSRs from a throw-away test CA and verifies every document's
/// hash, signature and QR code. Enable with Connector:EnableMockZatca=true. NEVER enable in production.
///
/// Test switches: an invoice number containing "SIMULATE-OUTAGE" returns HTTP 503 (until the 2nd retry);
/// one containing "SIMULATE-REJECT" returns HTTP 400.
/// </summary>
public static class MockZatca
{
    private static readonly Lazy<X509Certificate2> Ca = new(CreateCa);
    private static readonly ConcurrentDictionary<string, string> CsrByRequest = new();
    private static readonly ConcurrentDictionary<string, int> OutageHits = new();

    public static void MapMockZatca(this WebApplication app)
    {
        var g = app.MapGroup("/mock-zatca");

        g.MapPost("/compliance", async (HttpRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.Headers["OTP"])) return Results.BadRequest(new { errors = new[] { "OTP header missing" } });
            var body = await JsonDocument.ParseAsync(req.Body);
            var csrPem = Encoding.UTF8.GetString(Convert.FromBase64String(body.RootElement.GetProperty("csr").GetString()!));
            var id = RandomNumberGenerator.GetInt32(100000000, 999999999).ToString();
            CsrByRequest[id] = csrPem;
            return Results.Ok(Issue(csrPem, id, "ISSUED"));
        });

        g.MapPost("/production/csids", async (HttpRequest req) =>
        {
            if (!req.Headers.Authorization.ToString().StartsWith("Basic ")) return Results.Unauthorized();
            var body = await JsonDocument.ParseAsync(req.Body);
            var id = body.RootElement.GetProperty("compliance_request_id").GetString() ?? "";
            return CsrByRequest.TryGetValue(id, out var csr)
                ? Results.Ok(Issue(csr, RandomNumberGenerator.GetInt32(100000000, 999999999).ToString(), "ISSUED"))
                : Results.BadRequest(new { errors = new[] { "Unknown compliance_request_id" } });
        });

        g.MapPost("/compliance/invoices", (HttpRequest req) => Check(req, "compliance"));
        g.MapPost("/invoices/clearance/single", (HttpRequest req) => Check(req, "clearance"));
        g.MapPost("/invoices/reporting/single", (HttpRequest req) => Check(req, "reporting"));
    }

    private static object Issue(string csrPem, string requestId, string disposition)
    {
        var csr = CertificateRequest.LoadSigningRequestPem(csrPem, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
        var serial = RandomNumberGenerator.GetBytes(16); serial[0] &= 0x7F;
        using var cert = csr.Create(Ca.Value, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(1), serial);
        var certB64 = Convert.ToBase64String(cert.RawData);
        return new
        {
            requestID = requestId,
            dispositionMessage = disposition,
            binarySecurityToken = Convert.ToBase64String(Encoding.ASCII.GetBytes(certB64)),
            secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)),
            errors = (object?)null
        };
    }

    private static async Task<IResult> Check(HttpRequest req, string mode)
    {
        if (!req.Headers.Authorization.ToString().StartsWith("Basic ")) return Results.Unauthorized();
        var body = await JsonDocument.ParseAsync(req.Body);
        var hash = body.RootElement.GetProperty("invoiceHash").GetString();
        var uuid = body.RootElement.GetProperty("uuid").GetString();
        var xml = Encoding.UTF8.GetString(Convert.FromBase64String(body.RootElement.GetProperty("invoice").GetString()!));

        if (xml.Contains("SIMULATE-OUTAGE") && OutageHits.AddOrUpdate(hash!, 1, (_, n) => n + 1) <= 2)
            return Results.StatusCode(503);

        var errors = InvoiceVerifier.Verify(xml);
        if (InvoiceHasher.ComputeHash(xml) != hash) errors.Add("invoiceHash in the request does not match the document.");
        if (!xml.Contains($"<cbc:UUID>{uuid}</cbc:UUID>")) errors.Add("uuid in the request does not match the document.");
        if (xml.Contains("SIMULATE-REJECT")) errors.Add("Simulated rejection.");

        var standard = xml.Contains("name=\"0100000\"");
        var ok = errors.Count == 0;
        var payload = new Dictionary<string, object?>
        {
            ["validationResults"] = new
            {
                infoMessages = new[] { new { type = "INFO", code = "XSD_ZATCA_VALID", category = "XSD validation", message = "Complied with UBL 2.1 standards in line with ZATCA specifications", status = "PASS" } },
                warningMessages = Array.Empty<object>(),
                errorMessages = errors.Select(e => new { type = "ERROR", code = "MOCK", category = "mock", message = e, status = "ERROR" }).ToArray(),
                status = ok ? "PASS" : "ERROR"
            }
        };
        if (mode == "clearance" || (mode == "compliance" && standard))
        {
            payload["clearanceStatus"] = ok ? "CLEARED" : "NOT_CLEARED";
            payload["clearedInvoice"] = ok ? Convert.ToBase64String(Encoding.UTF8.GetBytes(xml)) : null;
        }
        else payload["reportingStatus"] = ok ? "REPORTED" : "NOT_REPORTED";

        return Results.Json(payload, statusCode: ok ? 200 : 400);
    }

    private static X509Certificate2 CreateCa()
    {
        var key = ECDsa.Create(ECCurve.CreateFromFriendlyName("secp256k1"));
        var req = new CertificateRequest("CN=MOCK-ZATCA-CA, DC=mock, DC=local", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
    }
}
