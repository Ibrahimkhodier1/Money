using System.Text.Json.Serialization;

namespace ZatcaConnector.Core.Models;

/// <summary>Invoice (388), credit note (381) or debit note (383).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InvoiceKind { Invoice, CreditNote, DebitNote }

/// <summary>Standard = B2B tax invoice (cleared by ZATCA). Simplified = B2C invoice (reported to ZATCA).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InvoiceCategory { Standard, Simplified }

public sealed class Address
{
    public string Street { get; init; } = "";
    /// <summary>4 digits.</summary>
    public string BuildingNumber { get; init; } = "";
    /// <summary>Optional 4-digit additional number (PlotIdentification).</summary>
    public string? AdditionalNumber { get; init; }
    public string District { get; init; } = "";
    public string City { get; init; } = "";
    /// <summary>5 digits for Saudi addresses.</summary>
    public string PostalCode { get; init; } = "";
    public string CountryCode { get; init; } = "SA";
}

public sealed class SellerInfo
{
    public string RegistrationName { get; init; } = "";
    /// <summary>15 digits, starts and ends with 3.</summary>
    public string VatNumber { get; init; } = "";
    /// <summary>CRN, MOM, MLS, 700, SAG or OTH.</summary>
    public string IdScheme { get; init; } = "CRN";
    public string IdValue { get; init; } = "";
    public Address Address { get; init; } = new();
}

public sealed class BuyerInfo
{
    public string? Name { get; init; }
    public string? VatNumber { get; init; }
    /// <summary>Optional other ID scheme (CRN, NAT, IQA, PAS, TIN, 700, MOM, MLS, SAG, GCC, OTH).</summary>
    public string? IdScheme { get; init; }
    public string? IdValue { get; init; }
    public Address? Address { get; init; }
}

public sealed class InvoiceLineInput
{
    public string Name { get; init; } = "";
    public decimal Quantity { get; init; }
    /// <summary>Unit price before VAT and before discount.</summary>
    public decimal UnitPrice { get; init; }
    /// <summary>Optional discount per unit (before VAT).</summary>
    public decimal UnitDiscount { get; init; }
    /// <summary>S = standard rate, Z = zero rated, E = exempt, O = out of scope.</summary>
    public string VatCategory { get; init; } = "S";
    public decimal VatRate { get; init; } = 15m;
    /// <summary>Required for Z, E and O, e.g. VATEX-SA-29.</summary>
    public string? ExemptionReasonCode { get; init; }
    public string? ExemptionReason { get; init; }
    public string UnitCode { get; init; } = "PCE";
}

public sealed class InvoiceInput
{
    /// <summary>Your own invoice number (e.g. INV-1001).</summary>
    public string InvoiceNumber { get; init; } = "";
    public InvoiceKind Kind { get; init; } = InvoiceKind.Invoice;
    public InvoiceCategory Category { get; init; } = InvoiceCategory.Simplified;
    /// <summary>Optional. Defaults to "now" in Riyadh time.</summary>
    public DateOnly? IssueDate { get; init; }
    public TimeOnly? IssueTime { get; init; }
    /// <summary>Supply / delivery date. Required by ZATCA for standard invoices (defaults to issue date).</summary>
    public DateOnly? SupplyDate { get; init; }
    /// <summary>10 cash, 30 credit, 42 bank transfer, 48 card, 1 not defined.</summary>
    public string PaymentMeansCode { get; init; } = "10";
    /// <summary>Original invoice number. Required for credit and debit notes.</summary>
    public string? BillingReference { get; init; }
    /// <summary>Reason for issuing a credit or debit note. Required for notes.</summary>
    public string? Reason { get; init; }
    public string? Note { get; init; }
    public BuyerInfo? Buyer { get; init; }
    public List<InvoiceLineInput> Lines { get; init; } = new();
}

/// <summary>Identity of the e-invoice generation solution (EGS) unit, used for the CSR.</summary>
public sealed class EgsUnitInfo
{
    /// <summary>Unique device / solution serial, e.g. a GUID.</summary>
    public string DeviceSerial { get; init; } = Guid.NewGuid().ToString();
    /// <summary>Solution provider name (goes in the CSR serial number field).</summary>
    public string SolutionName { get; init; } = "ZatcaConnector";
    public string ModelOrVersion { get; init; } = "1.0";
    /// <summary>Branch or unit name (CSR OU).</summary>
    public string BranchName { get; init; } = "Main Branch";
    /// <summary>4 flags: standard, simplified, future use, future use. "1100" = both, "1000" = standard only, "0100" = simplified only.</summary>
    public string InvoiceTypes { get; init; } = "1100";
    /// <summary>Short location / address text for the CSR.</summary>
    public string LocationAddress { get; init; } = "";
    /// <summary>Industry / business category, e.g. "Retail".</summary>
    public string Industry { get; init; } = "";
}
