using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZatcaConnector.Core.Fatoora;

public sealed record CsidResponse(string RequestId, string BinarySecurityToken, string Secret, string? DispositionMessage);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SubmissionOutcome
{
    /// <summary>Cleared / reported with no warnings (HTTP 200).</summary>
    Accepted,
    /// <summary>Cleared / reported but ZATCA returned warnings (HTTP 202). Fix the warnings going forward.</summary>
    AcceptedWithWarnings,
    /// <summary>ZATCA rejected the document (HTTP 400). It must not be given to the customer; issue a corrected one.</summary>
    Rejected,
    /// <summary>Authentication / certificate problem (HTTP 401/403).</summary>
    AuthFailure,
    /// <summary>Network error, timeout or ZATCA server error. Safe to retry.</summary>
    TransientFailure,
}

public sealed record ZatcaMessage(string? Type, string? Code, string? Category, string? Message);

public sealed record SubmissionResult(
    SubmissionOutcome Outcome,
    int HttpStatus,
    string? Status,                 // CLEARED / NOT_CLEARED / REPORTED / NOT_REPORTED / PASS...
    string? ClearedInvoiceBase64,   // standard invoices: the XML stamped by ZATCA
    IReadOnlyList<ZatcaMessage> Warnings,
    IReadOnlyList<ZatcaMessage> Errors,
    string RawResponse);

public sealed class FatooraException(string message, int httpStatus, string body) : Exception(message)
{
    public int HttpStatus { get; } = httpStatus;
    public string Body { get; } = body;
}

/// <summary>Thin client for ZATCA's Fatoora e-invoicing APIs (v2).</summary>
public sealed class FatooraClient(HttpClient http, ZatcaEnvironment environment, string? baseUrlOverride = null)
{
    private readonly string _base = (baseUrlOverride ?? ZatcaEndpoints.BaseUrl(environment)).TrimEnd('/');

    public ZatcaEnvironment Environment => environment;

    /// <summary>Step 1 of onboarding: send the CSR with the OTP from the Fatoora portal; get a compliance CSID.</summary>
    public async Task<CsidResponse> RequestComplianceCsidAsync(string csrBase64, string otp, CancellationToken ct = default)
    {
        using var req = NewRequest(HttpMethod.Post, ZatcaEndpoints.Compliance, new { csr = csrBase64 });
        req.Headers.Add("OTP", otp);
        return await SendCsidAsync(req, ct);
    }

    /// <summary>Step 2: submit test documents signed with the compliance CSID.</summary>
    public Task<SubmissionResult> CheckComplianceAsync(string token, string secret, string invoiceHash, string uuid, string xml, CancellationToken ct = default)
    {
        var req = NewRequest(HttpMethod.Post, ZatcaEndpoints.ComplianceInvoices, Body(invoiceHash, uuid, xml));
        Authorize(req, token, secret);
        return SendSubmissionAsync(req, ct);
    }

    /// <summary>Step 3: exchange the compliance CSID for a production CSID once all compliance checks pass.</summary>
    public async Task<CsidResponse> RequestProductionCsidAsync(string complianceToken, string complianceSecret, string complianceRequestId, CancellationToken ct = default)
    {
        using var req = NewRequest(HttpMethod.Post, ZatcaEndpoints.ProductionCsids, new { compliance_request_id = complianceRequestId });
        Authorize(req, complianceToken, complianceSecret);
        return await SendCsidAsync(req, ct);
    }

    /// <summary>Renew an expiring production CSID with a new CSR and OTP.</summary>
    public async Task<CsidResponse> RenewProductionCsidAsync(string token, string secret, string csrBase64, string otp, CancellationToken ct = default)
    {
        using var req = NewRequest(HttpMethod.Patch, ZatcaEndpoints.ProductionCsids, new { csr = csrBase64 });
        req.Headers.Add("OTP", otp);
        Authorize(req, token, secret);
        return await SendCsidAsync(req, ct);
    }

    /// <summary>Standard (B2B) invoices: real-time clearance before the invoice is sent to the buyer.</summary>
    public Task<SubmissionResult> ClearAsync(string token, string secret, string invoiceHash, string uuid, string xml, CancellationToken ct = default)
    {
        var req = NewRequest(HttpMethod.Post, ZatcaEndpoints.Clearance, Body(invoiceHash, uuid, xml));
        req.Headers.Add("Clearance-Status", "1");
        Authorize(req, token, secret);
        return SendSubmissionAsync(req, ct);
    }

    /// <summary>Simplified (B2C) invoices: report within 24 hours of issuing.</summary>
    public Task<SubmissionResult> ReportAsync(string token, string secret, string invoiceHash, string uuid, string xml, CancellationToken ct = default)
    {
        var req = NewRequest(HttpMethod.Post, ZatcaEndpoints.Reporting, Body(invoiceHash, uuid, xml));
        req.Headers.Add("Clearance-Status", "0");
        Authorize(req, token, secret);
        return SendSubmissionAsync(req, ct);
    }

    private static object Body(string hash, string uuid, string xml) =>
        new { invoiceHash = hash, uuid, invoice = Convert.ToBase64String(Encoding.UTF8.GetBytes(xml)) };

    private HttpRequestMessage NewRequest(HttpMethod method, string path, object body)
    {
        var req = new HttpRequestMessage(method, _base + path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Add("Accept-Version", "V2");
        req.Headers.Add("Accept-Language", "en");
        return req;
    }

    private static void Authorize(HttpRequestMessage req, string token, string secret) =>
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{token}:{secret}")));

    private async Task<CsidResponse> SendCsidAsync(HttpRequestMessage req, CancellationToken ct)
    {
        using var res = await http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new FatooraException($"ZATCA returned {(int)res.StatusCode} for {req.RequestUri?.AbsolutePath}: {Truncate(body)}", (int)res.StatusCode, body);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var token = Str(root, "binarySecurityToken") ?? throw new FatooraException("Response has no binarySecurityToken.", (int)res.StatusCode, body);
        var secret = Str(root, "secret") ?? throw new FatooraException("Response has no secret.", (int)res.StatusCode, body);
        return new CsidResponse(Str(root, "requestID") ?? "", token, secret, Str(root, "dispositionMessage"));
    }

    private async Task<SubmissionResult> SendSubmissionAsync(HttpRequestMessage req, CancellationToken ct)
    {
        using (req)
        {
            HttpResponseMessage res;
            try { res = await http.SendAsync(req, ct); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                return new SubmissionResult(SubmissionOutcome.TransientFailure, 0, null, null, [], [new ZatcaMessage("ERROR", "NETWORK", "connection", ex.Message)], "");
            }
            using (res)
            {
                var body = await res.Content.ReadAsStringAsync(ct);
                var code = (int)res.StatusCode;
                var warnings = new List<ZatcaMessage>();
                var errors = new List<ZatcaMessage>();
                string? status = null, cleared = null;
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    status = Str(root, "clearanceStatus") ?? Str(root, "reportingStatus");
                    cleared = Str(root, "clearedInvoice");
                    if (root.TryGetProperty("validationResults", out var vr))
                    {
                        status ??= Str(vr, "status");
                        warnings.AddRange(Messages(vr, "warningMessages"));
                        errors.AddRange(Messages(vr, "errorMessages"));
                    }
                }
                catch (JsonException) { /* non-JSON body (e.g. gateway error) */ }

                var outcome = res.StatusCode switch
                {
                    HttpStatusCode.OK => warnings.Count > 0 ? SubmissionOutcome.AcceptedWithWarnings : SubmissionOutcome.Accepted,
                    HttpStatusCode.Accepted => SubmissionOutcome.AcceptedWithWarnings,
                    HttpStatusCode.BadRequest => SubmissionOutcome.Rejected,
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => SubmissionOutcome.AuthFailure,
                    _ when code >= 500 || code == 429 || code == 408 => SubmissionOutcome.TransientFailure,
                    _ => SubmissionOutcome.Rejected,
                };
                if (outcome == SubmissionOutcome.Rejected && errors.Count == 0)
                    errors.Add(new ZatcaMessage("ERROR", code.ToString(), "http", Truncate(body)));
                return new SubmissionResult(outcome, code, status, cleared, warnings, errors, body);
            }
        }
    }

    private static IEnumerable<ZatcaMessage> Messages(JsonElement vr, string name)
    {
        if (!vr.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) yield break;
        foreach (var m in arr.EnumerateArray())
            yield return new ZatcaMessage(Str(m, "type"), Str(m, "code"), Str(m, "category"), Str(m, "message"));
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Null => null, _ => v.ToString() }
            : null;

    private static string Truncate(string s) => s.Length > 600 ? s[..600] + "…" : s;
}
