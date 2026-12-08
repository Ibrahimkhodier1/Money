using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml;

namespace ZatcaConnector.Core.Crypto;

/// <summary>
/// Independently checks a signed invoice the way ZATCA checks the cryptography:
/// invoice digest, signed-properties digest, certificate digest, ECDSA signature and QR code.
/// Returns an empty list when everything is consistent.
/// </summary>
public static class InvoiceVerifier
{
    public static List<string> Verify(string xml)
    {
        var errors = new List<string>();
        try
        {
            var d = InvoiceHasher.LoadPreservingWhitespace(xml);
            var ns = new XmlNamespaceManager(d.NameTable);
            ns.AddNamespace("cac", "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2");
            ns.AddNamespace("cbc", "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2");
            ns.AddNamespace("ds", "http://www.w3.org/2000/09/xmldsig#");
            ns.AddNamespace("xades", "http://uri.etsi.org/01903/v1.3.2#");
            string? Get(string xp) => d.SelectSingleNode(xp, ns)?.InnerText.Trim();

            var hash = InvoiceHasher.ComputeHash(xml);
            if (Get("//ds:Reference[@Id='invoiceSignedData']/ds:DigestValue") != hash) errors.Add("Invoice digest does not match the document.");

            var a = xml.IndexOf("<xades:SignedProperties", StringComparison.Ordinal);
            var b = xml.IndexOf("</xades:SignedProperties>", StringComparison.Ordinal);
            if (a < 0 || b < 0) errors.Add("SignedProperties missing.");
            else
            {
                var sp = xml[a..(b + "</xades:SignedProperties>".Length)].Replace("\r\n", "\n");
                if (Get("//ds:Reference[@URI='#xadesSignedProperties']/ds:DigestValue") != InvoiceHasher.HexDigestBase64(InvoiceSigner.SignedPropertiesForDigest(sp)))
                    errors.Add("Signed-properties digest is wrong.");
            }

            var certB64 = Get("//ds:X509Certificate") ?? "";
            if (Get("//xades:CertDigest/ds:DigestValue") != InvoiceHasher.HexDigestBase64(certB64)) errors.Add("Certificate digest is wrong.");

            using var cert = new X509Certificate2(Convert.FromBase64String(certB64));
            var sig = Convert.FromBase64String(Get("//ds:SignatureValue") ?? "");
            using var pub = cert.GetECDsaPublicKey();
            if (pub == null || !pub.VerifyData(Convert.FromBase64String(hash), sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                errors.Add("Digital signature does not verify against the certificate.");

            var qrText = Get("//cac:AdditionalDocumentReference[cbc:ID='QR']//cbc:EmbeddedDocumentBinaryObject");
            if (string.IsNullOrEmpty(qrText)) errors.Add("QR code missing.");
            else
            {
                var qr = QrCode.Decode(qrText);
                if (!qr.TryGetValue(6, out var h) || Encoding.UTF8.GetString(h) != hash) errors.Add("QR tag 6 (hash) does not match.");
                if (!qr.TryGetValue(7, out var s) || Encoding.UTF8.GetString(s) != Convert.ToBase64String(sig)) errors.Add("QR tag 7 (signature) does not match.");
                if (!qr.TryGetValue(4, out var t) || Encoding.UTF8.GetString(t) != Get("//cac:LegalMonetaryTotal/cbc:TaxInclusiveAmount")) errors.Add("QR tag 4 (total) does not match.");
            }
        }
        catch (Exception ex) when (ex is XmlException or FormatException or CryptographicException)
        {
            errors.Add("Could not read the signed invoice: " + ex.Message);
        }
        return errors;
    }
}
