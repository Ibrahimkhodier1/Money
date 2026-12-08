using System.Collections.Concurrent;
using System.Text;
using System.Xml;
using ZatcaConnector.Api.Storage;
using ZatcaConnector.Core;
using ZatcaConnector.Core.Fatoora;
using ZatcaConnector.Core.Models;

namespace ZatcaConnector.Api.Services;

public sealed class ConflictException(string message, string? existingId = null) : Exception(message)
{
    public string? ExistingId { get; } = existingId;
}

/// <summary>
/// Issues documents for a tenant: sign (inside a per-tenant lock so the ICV/PIH chain never forks),
/// persist, then clear (standard) or report (simplified) with ZATCA. Transient failures are retried
/// by <see cref="RetryWorker"/>.
/// </summary>
public sealed class InvoiceService(IConnectorStore store, Secrets secrets, FatooraFactory fatoora, ILogger<InvoiceService> log)
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();

    public async Task<InvoiceRecord> IssueAsync(TenantRecord tenant, InvoiceInput input, CancellationToken ct)
    {
        if (tenant.OnboardingStatus != OnboardingStatus.Active)
            throw new ConflictException("This account has not completed ZATCA onboarding yet. Call POST /api/onboarding first.");

        InvoiceRecord record;
        var gate = Locks.GetOrAdd(tenant.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var existing = store.FindInvoiceByNumber(tenant.Id, input.InvoiceNumber);
            if (existing != null)
                throw new ConflictException($"Invoice number '{input.InvoiceNumber}' was already issued.", existing.Id);

            var creds = secrets.CredentialsFor(tenant);
            var icv = tenant.LastIcv + 1;
            var prepared = InvoiceEngine.Prepare(input, tenant.Seller, creds, icv, tenant.LastInvoiceHash); // validates first

            record = new InvoiceRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                TenantId = tenant.Id,
                InvoiceNumber = input.InvoiceNumber,
                Uuid = prepared.Uuid,
                Icv = icv,
                Kind = input.Kind,
                Category = input.Category,
                IssueDate = prepared.IssueDate,
                IssueTime = prepared.IssueTime,
                CreatedAtUtc = DateTime.UtcNow,
                TotalExcludingVat = prepared.Totals.TaxExclusiveTotal,
                VatTotal = prepared.Totals.VatTotal,
                TotalIncludingVat = prepared.Totals.TaxInclusiveTotal,
                InvoiceHash = prepared.Signed.InvoiceHash,
                QrCode = prepared.Signed.QrCode,
                Status = InvoiceStatus.Pending,
            };

            // Persist the document and advance the chain before talking to ZATCA, so nothing is lost on a crash.
            store.SaveInvoiceXml(tenant.Id, record.Id, "signed", prepared.Signed.Xml);
            store.SaveInvoice(record);
            tenant.LastIcv = icv;
            tenant.LastInvoiceHash = prepared.Signed.InvoiceHash;
            store.SaveTenant(tenant);
        }
        finally
        {
            gate.Release();
        }

        await SubmitAsync(tenant, record, ct);
        return record;
    }

    private static readonly ConcurrentDictionary<string, byte> InFlight = new();

    public async Task SubmitAsync(TenantRecord tenant, InvoiceRecord record, CancellationToken ct)
    {
        if (!InFlight.TryAdd(record.Id, 0)) return; // already being submitted (API retry vs background worker)
        try { await SubmitCoreAsync(tenant, record, ct); }
        finally { InFlight.TryRemove(record.Id, out _); }
    }

    private async Task SubmitCoreAsync(TenantRecord tenant, InvoiceRecord record, CancellationToken ct)
    {
        var xml = store.ReadInvoiceXml(tenant.Id, record.Id, "signed")
                  ?? throw new InvalidOperationException($"Signed XML for invoice {record.Id} is missing.");
        var token = secrets.Unprotect(tenant.EncryptedProductionToken!);
        var secret = secrets.Unprotect(tenant.EncryptedProductionSecret!);
        var client = fatoora.For(tenant.Environment);

        SubmissionResult result;
        var cleared = false;
        if (record.Category == InvoiceCategory.Standard)
        {
            result = await client.ClearAsync(token, secret, record.InvoiceHash, record.Uuid, xml, ct);
            cleared = true;
            if (result.HttpStatus == 303)
            {
                // ZATCA has switched clearance off for this taxpayer: report instead.
                result = await client.ReportAsync(token, secret, record.InvoiceHash, record.Uuid, xml, ct);
                cleared = false;
            }
        }
        else
        {
            result = await client.ReportAsync(token, secret, record.InvoiceHash, record.Uuid, xml, ct);
        }

        record.Attempts++;
        record.LastAttemptUtc = DateTime.UtcNow;
        record.LastHttpStatus = result.HttpStatus;
        record.ZatcaStatus = result.Status;
        record.Warnings = result.Warnings.Select(Format).ToList();
        record.Errors = result.Errors.Select(Format).ToList();
        record.NextAttemptUtc = null;

        switch (result.Outcome)
        {
            case SubmissionOutcome.Accepted:
            case SubmissionOutcome.AcceptedWithWarnings:
                var warn = result.Outcome == SubmissionOutcome.AcceptedWithWarnings;
                record.Status = cleared
                    ? (warn ? InvoiceStatus.ClearedWithWarnings : InvoiceStatus.Cleared)
                    : (warn ? InvoiceStatus.ReportedWithWarnings : InvoiceStatus.Reported);
                if (cleared && result.ClearedInvoiceBase64 != null)
                {
                    var clearedXml = Encoding.UTF8.GetString(Convert.FromBase64String(result.ClearedInvoiceBase64));
                    store.SaveInvoiceXml(tenant.Id, record.Id, "cleared", clearedXml);
                    record.QrCode = ReadQr(clearedXml) ?? record.QrCode;
                }
                break;
            case SubmissionOutcome.Rejected:
                record.Status = InvoiceStatus.Rejected;
                break;
            case SubmissionOutcome.AuthFailure:
                record.Status = InvoiceStatus.Failed;
                break;
            default:
                record.Status = InvoiceStatus.Pending;
                var delay = TimeSpan.FromSeconds(Math.Min(3600, 30 * Math.Pow(2, Math.Min(record.Attempts - 1, 7))));
                record.NextAttemptUtc = DateTime.UtcNow + delay;
                break;
        }
        store.SaveInvoice(record);
        log.LogInformation("Invoice {Number} ({Tenant}) → {Status} (HTTP {Http})", record.InvoiceNumber, tenant.Id, record.Status, result.HttpStatus);
    }

    private static string Format(ZatcaMessage m) => $"{m.Code}: {m.Message}".Trim(' ', ':');

    private static string? ReadQr(string xml)
    {
        try
        {
            var d = new XmlDocument { XmlResolver = null };
            d.LoadXml(xml);
            var ns = new XmlNamespaceManager(d.NameTable);
            ns.AddNamespace("cac", "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2");
            ns.AddNamespace("cbc", "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2");
            return d.SelectSingleNode("//cac:AdditionalDocumentReference[cbc:ID='QR']//cbc:EmbeddedDocumentBinaryObject", ns)?.InnerText.Trim();
        }
        catch (XmlException) { return null; }
    }
}

/// <summary>Retries documents that could not reach ZATCA (network errors, timeouts, ZATCA outages).</summary>
public sealed class RetryWorker(IConnectorStore store, InvoiceService invoices,
    Microsoft.Extensions.Options.IOptions<ConnectorOptions> opts, ILogger<RetryWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(10, opts.Value.RetryIntervalSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var tenant in store.Tenants().Where(t => t.OnboardingStatus == OnboardingStatus.Active))
                foreach (var inv in store.Invoices(tenant.Id)
                             .Where(i => i.Status == InvoiceStatus.Pending && (i.NextAttemptUtc ?? DateTime.MinValue) <= DateTime.UtcNow)
                             .OrderBy(i => i.Icv).ToList())
                {
                    if (inv.Category == InvoiceCategory.Simplified && DateTime.UtcNow - inv.CreatedAtUtc > TimeSpan.FromHours(20))
                        log.LogWarning("Invoice {Number} ({Tenant}) is close to the 24-hour reporting limit", inv.InvoiceNumber, tenant.Id);
                    await invoices.SubmitAsync(tenant, inv, stoppingToken);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogError(ex, "Retry cycle failed");
            }
            await Task.Delay(interval, stoppingToken);
        }
    }
}
