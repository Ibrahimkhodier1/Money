using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml;
using ZatcaConnector.Core;
using ZatcaConnector.Core.Crypto;
using ZatcaConnector.Core.Fatoora;
using ZatcaConnector.Core.Models;
using ZatcaConnector.Core.Validation;
using ZatcaConnector.Core.Xml;

// Self-test runner. Fixtures are the public sample invoices, test certificate and test key that ship with
// ZATCA's official e-invoicing SDK, so every crypto step is checked against ZATCA's own output.
// Usage: dotnet run --project tests/ZatcaConnector.Tests [outputDirForGeneratedXml]

var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
var outDir = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "generated");
Directory.CreateDirectory(outDir);

int passed = 0, failed = 0;
void Test(string name, Action body)
{
    try { body(); passed++; Console.WriteLine($"  PASS  {name}"); }
    catch (Exception ex) { failed++; Console.WriteLine($"  FAIL  {name}\n        {ex.GetType().Name}: {ex.Message}"); }
}
void Assert(bool cond, string msg) { if (!cond) throw new Exception(msg); }
void Eq<T>(T expected, T actual, string what) { if (!Equals(expected, actual)) throw new Exception($"{what}: expected '{expected}', got '{actual}'"); }

XmlNamespaceManager Ns(XmlDocument d)
{
    var ns = new XmlNamespaceManager(d.NameTable);
    ns.AddNamespace("ext", "urn:oasis:names:specification:ubl:schema:xsd:CommonExtensionComponents-2");
    ns.AddNamespace("cac", "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2");
    ns.AddNamespace("cbc", "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2");
    ns.AddNamespace("ds", "http://www.w3.org/2000/09/xmldsig#");
    ns.AddNamespace("xades", "http://uri.etsi.org/01903/v1.3.2#");
    return ns;
}
XmlDocument Load(string xml) { var d = new XmlDocument { PreserveWhitespace = true }; d.LoadXml(xml); return d; }

string Between(string s, string open, string close)
{
    var a = s.IndexOf(open, StringComparison.Ordinal); var b = s.IndexOf(close, a, StringComparison.Ordinal);
    return s[a..(b + close.Length)];
}

/// Independent verification of a signed invoice (the same checks ZATCA performs on the crypto).
void VerifySigned(string xml, bool simplified)
{
    var d = Load(xml); var ns = Ns(d);
    var hash = InvoiceHasher.ComputeHash(xml);
    Eq(hash, d.SelectSingleNode("//ds:Reference[@Id='invoiceSignedData']/ds:DigestValue", ns)!.InnerText, "invoice digest");

    var sp = Between(xml, "<xades:SignedProperties", "</xades:SignedProperties>");
    Eq(InvoiceHasher.HexDigestBase64(InvoiceSigner.SignedPropertiesForDigest(sp)),
       d.SelectSingleNode("//ds:Reference[@URI='#xadesSignedProperties']/ds:DigestValue", ns)!.InnerText, "signed properties digest");

    var certB64 = d.SelectSingleNode("//ds:X509Certificate", ns)!.InnerText;
    Eq(InvoiceHasher.HexDigestBase64(certB64), d.SelectSingleNode("//xades:CertDigest/ds:DigestValue", ns)!.InnerText, "certificate digest");

    using var cert = new X509Certificate2(Convert.FromBase64String(certB64));
    var sig = Convert.FromBase64String(d.SelectSingleNode("//ds:SignatureValue", ns)!.InnerText);
    Assert(cert.GetECDsaPublicKey()!.VerifyData(Convert.FromBase64String(hash), sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence),
        "ECDSA signature does not verify with the certificate");

    var qr = QrCode.Decode(d.SelectSingleNode("//cac:AdditionalDocumentReference[cbc:ID='QR']//cbc:EmbeddedDocumentBinaryObject", ns)!.InnerText);
    Eq(simplified ? 9 : 8, qr.Count, "QR tag count");
    Eq(hash, Encoding.UTF8.GetString(qr[6]), "QR tag 6 (hash)");
    Eq(Convert.ToBase64String(sig), Encoding.UTF8.GetString(qr[7]), "QR tag 7 (signature)");
    Eq(d.SelectSingleNode("//cac:LegalMonetaryTotal/cbc:TaxInclusiveAmount", ns)!.InnerText, Encoding.UTF8.GetString(qr[4]), "QR tag 4 (total)");
    Assert(qr[8].AsSpan().SequenceEqual(cert.PublicKey.ExportSubjectPublicKeyInfo()), "QR tag 8 (public key) mismatch");
}

Console.WriteLine("ZATCA Connector self-tests\n");
Console.WriteLine("1) Against ZATCA's official SDK samples");

foreach (var sample in new[] { "Simplified_Invoice.xml", "Standard_Invoice.xml" })
{
    var xml = File.ReadAllText(Path.Combine(fixtures, sample));
    Test($"{sample}: invoice hash, signed-properties digest, cert digest, signature and QR all match", () =>
        VerifySigned(xml, simplified: sample.StartsWith("Simplified")));
}

var sdkCert = File.ReadAllText(Path.Combine(fixtures, "cert.pem"));
var sdkKey = File.ReadAllText(Path.Combine(fixtures, "ec-secp256k1-priv-key.pem"));
SigningCredentials SdkCreds() => new(sdkCert, SigningCredentials.LoadPrivateKey(sdkKey));

Test("SDK certificate: hash, issuer and serial match the SDK-signed sample", () =>
{
    using var c = SdkCreds();
    var d = Load(File.ReadAllText(Path.Combine(fixtures, "Simplified_Invoice.xml"))); var ns = Ns(d);
    Eq(d.SelectSingleNode("//xades:CertDigest/ds:DigestValue", ns)!.InnerText, c.CertificateHash, "cert hash");
    Eq(d.SelectSingleNode("//ds:X509IssuerName", ns)!.InnerText, c.IssuerName, "issuer");
    Eq(d.SelectSingleNode("//ds:X509SerialNumber", ns)!.InnerText, c.SerialNumber, "serial");
    Assert(c.KeyMatchesCertificate(), "SDK key should match SDK certificate");
});

Test("QR builder reproduces the SDK sample QR byte-for-byte", () =>
{
    using var c = SdkCreds();
    var d = Load(File.ReadAllText(Path.Combine(fixtures, "Simplified_Invoice.xml"))); var ns = Ns(d);
    var expected = d.SelectSingleNode("//cac:AdditionalDocumentReference[cbc:ID='QR']//cbc:EmbeddedDocumentBinaryObject", ns)!.InnerText;
    var name = d.SelectSingleNode("//cac:AccountingSupplierParty//cbc:RegistrationName", ns)!.InnerText;
    var qr = QrCode.Build(new QrCode.Fields(name, "399999999900003", "2022-08-17T17:41:08", "231.15", "30.15",
        "z5F9qsS6oWyDhehD8u8S0DaxV+2CUiUz9Y+UsR61JgQ=",
        d.SelectSingleNode("//ds:SignatureValue", ns)!.InnerText, c.PublicKeyDer, c.CertificateSignature));
    Eq(expected, qr, "QR");
});

Test("Certificate input formats: PEM, raw Base64 and binarySecurityToken all normalize the same", () =>
{
    var raw = SigningCredentials.NormalizeCertificate(sdkCert);
    var token = Convert.ToBase64String(Encoding.ASCII.GetBytes(raw));
    Eq(raw, SigningCredentials.NormalizeCertificate(raw), "raw");
    Eq(raw, SigningCredentials.NormalizeCertificate(token), "token");
});

Console.WriteLine("\n2) Generating and signing our own documents");

var seller = new SellerInfo
{
    RegistrationName = "شركة توريد التكنولوجيا بأقصى سرعة المحدودة | Maximum Speed Tech Supply LTD",
    VatNumber = "399999999900003", IdScheme = "CRN", IdValue = "1010010000",
    Address = new Address { Street = "الامير سلطان | Prince Sultan", BuildingNumber = "2322", District = "المربع | Al-Murabba", City = "الرياض | Riyadh", PostalCode = "23333" }
};
var buyer = new BuyerInfo
{
    Name = "Fatoora Samples LTD & Co <test>", VatNumber = "399999999800003",
    Address = new Address { Street = "Salah Al-Din", BuildingNumber = "1111", District = "Al-Murooj", City = "Riyadh", PostalCode = "12222" }
};
List<InvoiceLineInput> SampleLines() =>
[
    new() { Name = "كتاب", Quantity = 33, UnitPrice = 3m },
    new() { Name = "قلم", Quantity = 3, UnitPrice = 34m },
];

Test("Calculator reproduces SDK sample totals (201.00 / 30.15 / 231.15)", () =>
{
    var c = InvoiceCalculator.Calculate(new InvoiceInput { Lines = SampleLines() });
    Eq(201.00m, c.TaxExclusiveTotal, "net"); Eq(30.15m, c.VatTotal, "vat"); Eq(231.15m, c.TaxInclusiveTotal, "gross");
    Eq(14.85m, c.Lines[0].VatAmount, "line 1 vat"); Eq(15.30m, c.Lines[1].VatAmount, "line 2 vat");
});

var generated = new List<string>();
string pih = ChainInfo.InitialPih;
long icv = 1;
var fixedNow = new DateTime(2026, 12, 6, 14, 30, 0);
var cases = new (string File, InvoiceInput Input)[]
{
    ("simplified-invoice.xml", new InvoiceInput { InvoiceNumber = "SIM-1001", Category = InvoiceCategory.Simplified, Lines = SampleLines() }),
    ("simplified-credit-note.xml", new InvoiceInput { InvoiceNumber = "SIM-CN-1", Category = InvoiceCategory.Simplified, Kind = InvoiceKind.CreditNote, BillingReference = "SIM-1001", Reason = "Returned items", Lines = SampleLines() }),
    ("simplified-debit-note.xml", new InvoiceInput { InvoiceNumber = "SIM-DN-1", Category = InvoiceCategory.Simplified, Kind = InvoiceKind.DebitNote, BillingReference = "SIM-1001", Reason = "Price adjustment", Lines = SampleLines() }),
    ("standard-invoice.xml", new InvoiceInput { InvoiceNumber = "STD-1001", Category = InvoiceCategory.Standard, Buyer = buyer, PaymentMeansCode = "42", Lines = SampleLines() }),
    ("standard-credit-note.xml", new InvoiceInput { InvoiceNumber = "STD-CN-1", Category = InvoiceCategory.Standard, Kind = InvoiceKind.CreditNote, Buyer = buyer, BillingReference = "STD-1001", Reason = "Returned items", Lines = SampleLines() }),
    ("standard-debit-note.xml", new InvoiceInput { InvoiceNumber = "STD-DN-1", Category = InvoiceCategory.Standard, Kind = InvoiceKind.DebitNote, Buyer = buyer, BillingReference = "STD-1001", Reason = "Price adjustment", Lines = SampleLines() }),
    ("simplified-discount-mixed-vat.xml", new InvoiceInput { InvoiceNumber = "SIM-1002", Category = InvoiceCategory.Simplified, PaymentMeansCode = "48",
        Buyer = new BuyerInfo { Name = "Walk-in customer" },
        Lines = [ new() { Name = "Haircut", Quantity = 1, UnitPrice = 120m, UnitDiscount = 20m },
                  new() { Name = "Export service", Quantity = 1, UnitPrice = 80m, VatCategory = "Z", VatRate = 0, ExemptionReasonCode = "VATEX-SA-32", ExemptionReason = "Export of goods" } ] }),
};

foreach (var (file, input) in cases)
{
    Test($"{file}: builds, signs and verifies; chain links to previous", () =>
    {
        using var creds = SdkCreds();
        var p = InvoiceEngine.Prepare(input, seller, creds, icv, pih, fixedNow);
        VerifySigned(p.Signed.Xml, input.Category == InvoiceCategory.Simplified);
        var d = Load(p.Signed.Xml); var ns = Ns(d);
        Eq(pih, d.SelectSingleNode("//cac:AdditionalDocumentReference[cbc:ID='PIH']//cbc:EmbeddedDocumentBinaryObject", ns)!.InnerText, "PIH");
        Eq(icv.ToString(), d.SelectSingleNode("//cac:AdditionalDocumentReference[cbc:ID='ICV']/cbc:UUID", ns)!.InnerText, "ICV");
        var code = d.SelectSingleNode("//cbc:InvoiceTypeCode", ns)!;
        Eq(input.Kind switch { InvoiceKind.CreditNote => "381", InvoiceKind.DebitNote => "383", _ => "388" }, code.InnerText, "type code");
        Eq(input.Category == InvoiceCategory.Standard ? "0100000" : "0200000", code.Attributes!["name"]!.Value, "sub type");
        Assert(!p.Signed.Xml.Contains('\r'), "XML must be LF-only");
        File.WriteAllText(Path.Combine(outDir, file), p.Signed.Xml, new UTF8Encoding(false));
        generated.Add(file);
        pih = p.Signed.InvoiceHash; icv++;
    });
}

Console.WriteLine("\n3) Validation, CSR and compliance set");

Test("Validator rejects a standard invoice without buyer and with bad VAT", () =>
{
    var errs = InvoiceValidator.Validate(new InvoiceInput { InvoiceNumber = "X", Category = InvoiceCategory.Standard, Lines = SampleLines() });
    Assert(errs.Any(e => e.Contains("buyer is required")), "missing buyer not caught");
    errs = InvoiceValidator.Validate(new InvoiceInput { InvoiceNumber = "X", Buyer = new BuyerInfo { VatNumber = "123" }, Lines = SampleLines() });
    Assert(errs.Any(e => e.Contains("buyer.vatNumber")), "bad VAT not caught");
    errs = InvoiceValidator.Validate(new InvoiceInput { InvoiceNumber = "X", Kind = InvoiceKind.CreditNote, Lines = SampleLines() });
    Assert(errs.Count(e => e.Contains("required for credit/debit")) == 2, "note fields not enforced");
    errs = InvoiceValidator.Validate(new InvoiceInput { InvoiceNumber = "X", Lines = [new() { Name = "x", Quantity = 1, UnitPrice = 1, VatCategory = "E", VatRate = 0 }] });
    Assert(errs.Any(e => e.Contains("exemptionReasonCode")), "exemption reason not enforced");
    Assert(InvoiceValidator.ValidateSeller(seller).Count == 0, "valid seller rejected");
});

Test("Engine refuses invalid input before signing (no chain number consumed)", () =>
{
    using var creds = SdkCreds();
    try { InvoiceEngine.Prepare(new InvoiceInput { InvoiceNumber = "" }, seller, creds, 1, ChainInfo.InitialPih); throw new Exception("no exception"); }
    catch (InvoiceValidationException ex) { Assert(ex.Errors.Count >= 2, "expected errors"); }
});

foreach (var env in Enum.GetValues<ZatcaEnvironment>())
{
    Test($"CSR ({env}): valid signature, subject, template extension and SAN directoryName", () =>
    {
        var egs = new EgsUnitInfo { BranchName = "Riyadh Branch", Industry = "Retail", DeviceSerial = "ed22f1d8-e6a2-1118-9b58-d9a8f11e445f" };
        var r = CsrGenerator.Generate(seller, egs, env);
        var req = CertificateRequest.LoadSigningRequestPem(r.CsrPem, HashAlgorithmName.SHA256,
            CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);   // throws if the CSR signature is invalid
        Assert(req.SubjectName.Name.Contains("CN=" + r.CommonName), "CN missing");
        Assert(req.SubjectName.Name.Contains("C=SA"), "country missing");
        var tmpl = req.CertificateExtensions.First(e => e.Oid!.Value == "1.3.6.1.4.1.311.20.2");
        Assert(Encoding.ASCII.GetString(tmpl.RawData).EndsWith(ZatcaEndpoints.CertificateTemplate(env)), "template name wrong");
        var san = req.CertificateExtensions.First(e => e.Oid!.Value == "2.5.29.17");
        var sanText = Encoding.UTF8.GetString(san.RawData);
        foreach (var part in new[] { "399999999900003", "1100", "Retail", "3-ed22f1d8-e6a2-1118-9b58-d9a8f11e445f" })
            Assert(sanText.Contains(part), $"SAN missing {part}");
        var key = SigningCredentials.LoadPrivateKey(r.PrivateKeyPkcs8Base64);
        Assert(key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(req.PublicKey.ExportSubjectPublicKeyInfo()), "key/CSR mismatch");
        Eq(r.CsrPem, Encoding.UTF8.GetString(Convert.FromBase64String(r.CsrBase64ForZatca)), "base64 CSR");
        if (env == ZatcaEnvironment.Sandbox) File.WriteAllText(Path.Combine(outDir, "sample.csr"), r.CsrPem);
    });
}

Test("Compliance set for invoice types 1100 = 6 documents, 1000 = 3, 0100 = 3", () =>
{
    Eq(6, ComplianceSamples.For("1100").Count(), "1100");
    Eq(3, ComplianceSamples.For("1000").Count(), "1000");
    Eq(3, ComplianceSamples.For("0100").Count(), "0100");
    using var creds = SdkCreds();
    long n = 1; var h = ChainInfo.InitialPih;
    foreach (var doc in ComplianceSamples.For("1100"))
    {
        var p = InvoiceEngine.Prepare(doc, seller, creds, n++, h, fixedNow);
        VerifySigned(p.Signed.Xml, doc.Category == InvoiceCategory.Simplified);
        h = p.Signed.InvoiceHash;
    }
});

Console.WriteLine($"\n{passed} passed, {failed} failed. Generated XML: {outDir}");
return failed == 0 ? 0 : 1;
