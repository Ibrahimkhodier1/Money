using System.Text.Json.Serialization;

namespace ZatcaConnector.Core.Fatoora;

/// <summary>
/// Sandbox = ZATCA developer portal (free, no taxpayer account; OTP is a fixed test value).
/// Simulation = Fatoora simulation portal (real taxpayer OTP, test results).
/// Production = live Fatoora.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ZatcaEnvironment { Sandbox, Simulation, Production }

public static class ZatcaEndpoints
{
    public static string BaseUrl(ZatcaEnvironment env) => env switch
    {
        ZatcaEnvironment.Sandbox => "https://gw-fatoora.zatca.gov.sa/e-invoicing/developer-portal",
        ZatcaEnvironment.Simulation => "https://gw-fatoora.zatca.gov.sa/e-invoicing/simulation",
        ZatcaEnvironment.Production => "https://gw-fatoora.zatca.gov.sa/e-invoicing/core",
        _ => throw new ArgumentOutOfRangeException(nameof(env))
    };

    public static string CertificateTemplate(ZatcaEnvironment env) => env switch
    {
        ZatcaEnvironment.Sandbox => "TSTZATCA-Code-Signing",
        ZatcaEnvironment.Simulation => "PREZATCA-Code-Signing",
        ZatcaEnvironment.Production => "ZATCA-Code-Signing",
        _ => throw new ArgumentOutOfRangeException(nameof(env))
    };

    public const string Compliance = "/compliance";
    public const string ComplianceInvoices = "/compliance/invoices";
    public const string ProductionCsids = "/production/csids";
    public const string Clearance = "/invoices/clearance/single";
    public const string Reporting = "/invoices/reporting/single";
}
