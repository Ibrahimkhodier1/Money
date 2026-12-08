using System.Text.Json.Serialization;
using ZatcaConnector.Core.Fatoora;
using ZatcaConnector.Core.Models;
using ZatcaConnector.Core.Xml;

namespace ZatcaConnector.Api.Storage;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OnboardingStatus { NotStarted, Active, Failed }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InvoiceStatus
{
    /// <summary>Signed and stored, waiting to be accepted by ZATCA (will be retried automatically).</summary>
    Pending,
    Cleared,
    ClearedWithWarnings,
    Reported,
    ReportedWithWarnings,
    /// <summary>ZATCA rejected it. Do not hand it to the customer; issue a corrected document.</summary>
    Rejected,
    /// <summary>Authentication / certificate problem. Fix the certificate, then retry.</summary>
    Failed,
}

/// <summary>One client business (taxpayer) with one EGS unit.</summary>
public sealed class TenantRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
    public string ApiKeyHash { get; set; } = "";
    public string ApiKeyHint { get; set; } = "";
    public ZatcaEnvironment Environment { get; set; } = ZatcaEnvironment.Sandbox;
    public SellerInfo Seller { get; set; } = new();
    public EgsUnitInfo Egs { get; set; } = new();

    public OnboardingStatus OnboardingStatus { get; set; } = OnboardingStatus.NotStarted;
    public string? OnboardingError { get; set; }
    public DateTime? OnboardedAtUtc { get; set; }
    public DateTime? CertificateExpiresUtc { get; set; }
    public List<string> OnboardingLog { get; set; } = new();

    // Secrets, always encrypted with ASP.NET Core Data Protection.
    public string? EncryptedPrivateKey { get; set; }
    public string? EncryptedProductionToken { get; set; }
    public string? EncryptedProductionSecret { get; set; }

    // Invoice chain (per EGS unit).
    public long LastIcv { get; set; }
    public string LastInvoiceHash { get; set; } = ChainInfo.InitialPih;
}

public sealed class InvoiceRecord
{
    public string Id { get; set; } = "";
    public string TenantId { get; set; } = "";
    public string InvoiceNumber { get; set; } = "";
    public string Uuid { get; set; } = "";
    public long Icv { get; set; }
    public InvoiceKind Kind { get; set; }
    public InvoiceCategory Category { get; set; }
    public DateOnly IssueDate { get; set; }
    public TimeOnly IssueTime { get; set; }
    public DateTime CreatedAtUtc { get; set; }

    public decimal TotalExcludingVat { get; set; }
    public decimal VatTotal { get; set; }
    public decimal TotalIncludingVat { get; set; }

    public string InvoiceHash { get; set; } = "";
    public string QrCode { get; set; } = "";

    public InvoiceStatus Status { get; set; } = InvoiceStatus.Pending;
    public string? ZatcaStatus { get; set; }
    public int? LastHttpStatus { get; set; }
    public int Attempts { get; set; }
    public DateTime? LastAttemptUtc { get; set; }
    public DateTime? NextAttemptUtc { get; set; }
    public List<string> Warnings { get; set; } = new();
    public List<string> Errors { get; set; } = new();
}
