#!/usr/bin/env bash
# End-to-end test against the built-in mock ZATCA.
# 1) In one terminal:  ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/ZatcaConnector.Api
# 2) In another:       bash scripts/e2e-mock.sh
# Needs curl and jq.
set -euo pipefail
BASE="${BASE:-http://localhost:5080}"
ADMIN="${ADMIN_KEY:-dev-admin-key-change-me}"
OUT="${OUT:-./e2e-output}"
mkdir -p "$OUT"
pass=0; fail=0
check() { if [ "$2" = "$3" ]; then echo "  PASS  $1"; pass=$((pass+1)); else echo "  FAIL  $1 (expected '$3', got '$2')"; fail=$((fail+1)); fi; }
post() { curl -s -o /tmp/zc_body -w "%{http_code}" -X POST "$BASE$1" -H "Content-Type: application/json" "${@:3}" -d "$2"; }

echo "1) Create a client account (tenant)"
code=$(post /admin/tenants '{
  "name": "Maximum Speed Tech Supply",
  "environment": "Sandbox",
  "seller": {
    "registrationName": "شركة توريد التكنولوجيا بأقصى سرعة المحدودة | Maximum Speed Tech Supply LTD",
    "vatNumber": "399999999900003", "idScheme": "CRN", "idValue": "1010010000",
    "address": { "street": "Prince Sultan", "buildingNumber": "2322", "district": "Al-Murabba", "city": "Riyadh", "postalCode": "23333" }
  },
  "egs": { "branchName": "Riyadh Branch", "industry": "Retail", "invoiceTypes": "1100" }
}' -H "X-Admin-Key: $ADMIN")
check "create tenant → 201" "$code" "201"
KEY=$(jq -r .apiKey /tmp/zc_body)
H=(-H "X-Api-Key: $KEY")

echo "2) Onboard (CSR → compliance CSID → 6 compliance checks → production CSID)"
code=$(post /api/onboarding '{"otp":"123345"}' "${H[@]}")
check "onboarding → 200" "$code" "200"
check "onboarding status Active" "$(jq -r .status /tmp/zc_body)" "Active"
check "6 compliance checks passed" "$(jq '[.steps[] | select(.step=="compliance-check" and .ok)] | length' /tmp/zc_body)" "6"

echo "3) Issue documents"
code=$(post /api/invoices '{
  "invoiceNumber": "SIM-0001", "category": "Simplified", "paymentMeansCode": "48",
  "lines": [ { "name": "Haircut", "quantity": 1, "unitPrice": 120, "unitDiscount": 20 },
             { "name": "Hair oil", "quantity": 2, "unitPrice": 35.5 } ]
}' "${H[@]}")
check "simplified invoice → 201" "$code" "201"
check "simplified status Reported" "$(jq -r .status /tmp/zc_body)" "Reported"
check "VAT total 25.65" "$(jq -r .vatTotal /tmp/zc_body)" "25.65"
SIM=$(jq -r .id /tmp/zc_body)

code=$(post /api/invoices '{
  "invoiceNumber": "STD-0001", "category": "Standard", "paymentMeansCode": "42",
  "buyer": { "name": "Fatoora Samples LTD", "vatNumber": "399999999800003",
             "address": { "street": "Salah Al-Din", "buildingNumber": "1111", "district": "Al-Murooj", "city": "Riyadh", "postalCode": "12222" } },
  "lines": [ { "name": "Consulting (hours)", "quantity": 10, "unitPrice": 450 } ]
}' "${H[@]}")
check "standard invoice → 201" "$code" "201"
check "standard status Cleared" "$(jq -r .status /tmp/zc_body)" "Cleared"
STD=$(jq -r .id /tmp/zc_body)

code=$(post /api/invoices '{
  "invoiceNumber": "SIM-CN-0001", "category": "Simplified", "kind": "CreditNote",
  "billingReference": "SIM-0001", "reason": "Customer returned the hair oil",
  "lines": [ { "name": "Hair oil", "quantity": 1, "unitPrice": 35.5 } ]
}' "${H[@]}")
check "credit note → 201" "$code" "201"
check "credit note ICV is 3" "$(jq -r .icv /tmp/zc_body)" "3"

echo "4) Safety checks"
code=$(post /api/invoices '{"invoiceNumber":"SIM-0001","lines":[{"name":"x","quantity":1,"unitPrice":1}]}' "${H[@]}")
check "duplicate invoice number → 409" "$code" "409"
code=$(post /api/invoices '{"invoiceNumber":"STD-BAD","category":"Standard","lines":[{"name":"x","quantity":1,"unitPrice":1}]}' "${H[@]}")
check "standard invoice without buyer → 400" "$code" "400"
code=$(curl -s -o /dev/null -w "%{http_code}" "$BASE/api/me" -H "X-Api-Key: wrong")
check "wrong API key → 401" "$code" "401"
code=$(post /api/invoices '{"invoiceNumber":"SIM-SIMULATE-REJECT-1","lines":[{"name":"x","quantity":1,"unitPrice":10}]}' "${H[@]}")
check "rejected by ZATCA → 422" "$code" "422"

echo "5) ZATCA outage → queued and retried automatically"
code=$(post /api/invoices '{"invoiceNumber":"SIM-SIMULATE-OUTAGE-1","lines":[{"name":"x","quantity":1,"unitPrice":10}]}' "${H[@]}")
check "outage → 202 Pending" "$code" "202"
OUTAGE=$(jq -r .id /tmp/zc_body)
for i in $(seq 1 30); do
  st=$(curl -s "$BASE/api/invoices/$OUTAGE" "${H[@]}" | jq -r .status)
  [ "$st" = "Reported" ] && break; sleep 5
done
check "background retry reported it" "$st" "Reported"

echo "6) Download and verify XML"
for id in $SIM $STD; do
  curl -s "$BASE/api/invoices/$id/xml" "${H[@]}" > "$OUT/$id.xml"
  check "verify $id" "$(curl -s "$BASE/api/invoices/$id/verify" "${H[@]}" | jq -r .valid)" "true"
done
echo "   XML saved in $OUT"

echo
echo "$pass passed, $fail failed"
[ "$fail" = 0 ]
