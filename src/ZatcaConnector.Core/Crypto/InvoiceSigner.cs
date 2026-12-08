using System.Reflection;
using System.Security;
using System.Security.Cryptography;
using ZatcaConnector.Core.Xml;

namespace ZatcaConnector.Core.Crypto;

public sealed record SignedInvoice(string Xml, string InvoiceHash, string SignatureValue, string QrCode);

/// <summary>
/// Signs a UBL invoice (XAdES enveloped signature, ECDSA secp256k1 / SHA-256) and generates the QR code,
/// following the byte-level format produced by ZATCA's official SDK.
/// </summary>
public static class InvoiceSigner
{
    private const string NsXades = "xmlns:xades=\"http://uri.etsi.org/01903/v1.3.2#\"";
    private const string NsDs = "xmlns:ds=\"http://www.w3.org/2000/09/xmldsig#\"";

    private static readonly Lazy<string> Template = new(() =>
    {
        using var s = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("ZatcaConnector.Core.Templates.UblExtensions.xml")
            ?? throw new InvalidOperationException("UblExtensions template not embedded.");
        using var r = new StreamReader(s);
        return r.ReadToEnd().Replace("\r\n", "\n");
    });

    /// <param name="unsignedXml">Output of <see cref="UblInvoiceBuilder.Build"/> (contains placeholders).</param>
    /// <param name="qrSellerName">Seller registration name.</param>
    /// <param name="qrTimestamp">IssueDate + "T" + IssueTime, e.g. 2026-12-06T14:30:00.</param>
    public static SignedInvoice Sign(string unsignedXml, SigningCredentials creds, bool isSimplified,
        string qrSellerName, string qrVatNumber, string qrTimestamp, string qrTotalWithVat, string qrVatTotal,
        DateTime signingTimeLocal)
    {
        var xml = unsignedXml.Replace("\r\n", "\n");
        if (!xml.Contains(UblInvoiceBuilder.ExtensionsPlaceholder) || !xml.Contains(UblInvoiceBuilder.QrPlaceholder))
            throw new ArgumentException("Invoice XML does not contain the signing placeholders.");

        // 1. Invoice hash (extensions, signature and QR are excluded, so placeholders don't matter).
        var invoiceHash = InvoiceHasher.ComputeHash(xml);

        // 2. Digital signature: ECDSA-SHA256 over the raw hash bytes, DER encoded.
        var signature = Convert.ToBase64String(creds.PrivateKey.SignData(
            Convert.FromBase64String(invoiceHash), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

        // 3. Signed properties and their digest.
        var ext = Template.Value
            .Replace("{{SIGNING_TIME}}", signingTimeLocal.ToString("yyyy-MM-dd'T'HH:mm:ss"))
            .Replace("{{CERTIFICATE_HASH}}", creds.CertificateHash)
            .Replace("{{ISSUER_NAME}}", SecurityElement.Escape(creds.IssuerName))
            .Replace("{{SERIAL_NUMBER}}", creds.SerialNumber);
        var spHash = InvoiceHasher.HexDigestBase64(SignedPropertiesForDigest(ExtractSignedProperties(ext)));

        ext = ext
            .Replace("{{INVOICE_HASH}}", invoiceHash)
            .Replace("{{SIGNED_PROPERTIES_HASH}}", spHash)
            .Replace("{{SIGNATURE_VALUE}}", signature)
            .Replace("{{CERTIFICATE}}", creds.CertificateBase64);

        // 4. QR code.
        var qr = QrCode.Build(new QrCode.Fields(qrSellerName, qrVatNumber, qrTimestamp, qrTotalWithVat, qrVatTotal,
            invoiceHash, signature, creds.PublicKeyDer, isSimplified ? creds.CertificateSignature : null));

        var signed = xml
            .Replace(UblInvoiceBuilder.ExtensionsPlaceholder, ext)
            .Replace(UblInvoiceBuilder.QrPlaceholder, qr);

        // 5. Self-check: the final document must hash to the same value.
        var check = InvoiceHasher.ComputeHash(signed);
        if (check != invoiceHash)
            throw new InvalidOperationException("Internal error: signed invoice hash changed after assembling the signature.");

        return new SignedInvoice(signed, invoiceHash, signature, qr);
    }

    internal static string ExtractSignedProperties(string extensionsXml)
    {
        const string open = "<xades:SignedProperties";
        const string close = "</xades:SignedProperties>";
        var a = extensionsXml.IndexOf(open, StringComparison.Ordinal);
        var b = extensionsXml.IndexOf(close, StringComparison.Ordinal);
        if (a < 0 || b < 0) throw new InvalidOperationException("SignedProperties not found in template.");
        return extensionsXml[a..(b + close.Length)];
    }

    /// <summary>
    /// The form ZATCA digests: the SignedProperties text exactly as it appears in the document,
    /// with the xades namespace declared on the root and the ds namespace declared on each ds element.
    /// </summary>
    public static string SignedPropertiesForDigest(string signedPropertiesInDocument) =>
        signedPropertiesInDocument
            .Replace("<xades:SignedProperties Id=", $"<xades:SignedProperties {NsXades} Id=")
            .Replace("<ds:DigestMethod Algorithm", $"<ds:DigestMethod {NsDs} Algorithm")
            .Replace("<ds:DigestValue>", $"<ds:DigestValue {NsDs}>")
            .Replace("<ds:X509IssuerName>", $"<ds:X509IssuerName {NsDs}>")
            .Replace("<ds:X509SerialNumber>", $"<ds:X509SerialNumber {NsDs}>");
}
