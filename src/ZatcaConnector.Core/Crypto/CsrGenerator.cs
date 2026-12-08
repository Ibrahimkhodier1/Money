using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using ZatcaConnector.Core.Fatoora;
using ZatcaConnector.Core.Models;

namespace ZatcaConnector.Core.Crypto;

public sealed record CsrResult(string PrivateKeyPkcs8Base64, string CsrPem, string CsrBase64ForZatca, string CommonName);

/// <summary>
/// Generates the EGS key pair (secp256k1) and the CSR in the format ZATCA's Fatoora onboarding API expects:
/// subject C/OU/O/CN, certificate-template extension, and a SubjectAltName directoryName carrying
/// SN (solution|model|serial), UID (VAT number), title (invoice types), registeredAddress and businessCategory.
/// </summary>
public static class CsrGenerator
{
    private const string OidTemplateName = "1.3.6.1.4.1.311.20.2";
    private const string OidSurname = "2.5.4.4";
    private const string OidUid = "0.9.2342.19200300.100.1.1";
    private const string OidTitle = "2.5.4.12";
    private const string OidRegisteredAddress = "2.5.4.26";
    private const string OidBusinessCategory = "2.5.4.15";

    public static CsrResult Generate(SellerInfo seller, EgsUnitInfo egs, ZatcaEnvironment environment)
    {
        using var key = ECDsa.Create(ECCurve.CreateFromFriendlyName("secp256k1"));

        var commonName = $"{Sanitize(egs.SolutionName)}-{egs.DeviceSerial.Replace("-", "")[..Math.Min(8, egs.DeviceSerial.Replace("-", "").Length)]}-{seller.VatNumber}";

        // X500DistinguishedNameBuilder encodes in reverse order of the Add calls.
        // Encoded (DER) order wanted: C, OU, O, CN — as in ZATCA's CSR configuration.
        var subject = new X500DistinguishedNameBuilder();
        subject.AddCommonName(commonName);
        subject.AddOrganizationName(seller.RegistrationName);
        subject.AddOrganizationalUnitName(egs.BranchName);
        subject.AddCountryOrRegion("SA");

        var req = new CertificateRequest(subject.Build(), key, HashAlgorithmName.SHA256);

        // Certificate template name (PrintableString).
        var tmpl = new AsnWriter(AsnEncodingRules.DER);
        tmpl.WriteCharacterString(UniversalTagNumber.PrintableString, ZatcaEndpoints.CertificateTemplate(environment));
        req.CertificateExtensions.Add(new X509Extension(OidTemplateName, tmpl.Encode(), critical: false));

        // SubjectAltName → directoryName.
        // Encoded order wanted: SN, UID, title, registeredAddress, businessCategory (as in ZATCA-issued certificates).
        var dir = new X500DistinguishedNameBuilder();
        dir.Add(OidBusinessCategory, string.IsNullOrWhiteSpace(egs.Industry) ? "General" : egs.Industry, UniversalTagNumber.UTF8String);
        dir.Add(OidRegisteredAddress, string.IsNullOrWhiteSpace(egs.LocationAddress) ? $"{seller.Address.BuildingNumber} {seller.Address.Street}, {seller.Address.City}" : egs.LocationAddress, UniversalTagNumber.UTF8String);
        dir.Add(OidTitle, egs.InvoiceTypes, UniversalTagNumber.UTF8String);
        dir.Add(OidUid, seller.VatNumber, UniversalTagNumber.UTF8String);
        dir.Add(OidSurname, $"1-{egs.SolutionName}|2-{egs.ModelOrVersion}|3-{egs.DeviceSerial}", UniversalTagNumber.UTF8String);

        var san = new AsnWriter(AsnEncodingRules.DER);
        using (san.PushSequence())
        using (san.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 4, isConstructed: true)))
            san.WriteEncodedValue(dir.Build().RawData);
        req.CertificateExtensions.Add(new X509Extension("2.5.29.17", san.Encode(), critical: false));

        var der = req.CreateSigningRequest();
        var pem = PemEncoding.WriteString("CERTIFICATE REQUEST", der) + "\n";
        return new CsrResult(
            Convert.ToBase64String(key.ExportPkcs8PrivateKey()),
            pem,
            Convert.ToBase64String(Encoding.UTF8.GetBytes(pem)),
            commonName);
    }

    private static string Sanitize(string s) => new(s.Where(char.IsLetterOrDigit).ToArray());
}
