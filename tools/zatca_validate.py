"""
Offline ZATCA validation for generated invoices, using the rule files that ship with ZATCA's official SDK:
UBL 2.1 XSD + EN 16931 schematron + ZATCA (KSA) schematron.

Setup:
  1. Download the e-invoicing SDK from ZATCA's developer portal and unzip it.
  2. pip install lxml saxonche
Usage:
  python tools/zatca_validate.py --sdk-data /path/to/zatca-einvoicing-sdk/Data invoice1.xml invoice2.xml
"""
import argparse, glob, os, sys
from lxml import etree
from saxonche import PySaxonProcessor


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--sdk-data", required=True, help="Path to the SDK's Data folder")
    ap.add_argument("files", nargs="+")
    a = ap.parse_args()

    xsd = os.path.join(a.sdk_data, "Schemas", "xsds", "UBL2.1", "xsd", "maindoc", "UBL-Invoice-2.1.xsd")
    rules_dir = os.path.join(a.sdk_data, "Rules", "schematrons")
    rules = sorted(glob.glob(os.path.join(rules_dir, "*.xsl")))
    if not os.path.exists(xsd) or not rules:
        sys.exit(f"Could not find the XSD or schematron files under {a.sdk_data}")

    schema = etree.XMLSchema(etree.parse(xsd))
    proc = PySaxonProcessor(license=False)
    xslt = proc.new_xslt30_processor()
    compiled = {os.path.basename(r): xslt.compile_stylesheet(stylesheet_file=r) for r in rules}
    ns = {"svrl": "http://purl.oclc.org/dsdl/svrl"}

    rc = 0
    for path in a.files:
        errors, warnings = [], []
        doc = etree.parse(path)
        if not schema.validate(doc):
            errors += [f"XSD: {e.message} (line {e.line})" for e in schema.error_log]
        node = proc.parse_xml(xml_file_name=path)
        for name, ex in compiled.items():
            root = etree.fromstring(ex.transform_to_string(xdm_node=node).encode())
            for fa in root.findall(".//svrl:failed-assert", ns):
                flag = (fa.get("flag") or "error").lower()
                text = " ".join("".join(fa.find("svrl:text", ns).itertext()).split())
                (warnings if flag == "warning" else errors).append(f"{fa.get('id') or ''} [{flag}] {text[:220]}")
        print(f"{'PASS' if not errors else 'FAIL'}  {path}  errors={len(errors)} warnings={len(warnings)}")
        for x in errors: print("   E", x)
        for x in warnings: print("   W", x)
        rc |= bool(errors)
    sys.exit(rc)


if __name__ == "__main__":
    main()
