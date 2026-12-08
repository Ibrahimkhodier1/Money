using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// Test 1, fully automatic: runs the engine self-tests, starts the API with the built-in mock ZATCA
// on a fresh data folder, runs every end-to-end API check, stops the API and writes test1-results.txt.
// Usage (from the repo root): dotnet run --project tests/ZatcaConnector.E2E

var root = FindRepoRoot();
var log = new StringBuilder();
int passed = 0, failed = 0;

void Say(string s, ConsoleColor? c = null)
{
    if (c != null) Console.ForegroundColor = c.Value;
    Console.WriteLine(s);
    Console.ResetColor();
    log.AppendLine(s);
}
void Check(string name, bool ok, string? detail = null)
{
    if (ok) { passed++; Say($"  PASS  {name}", ConsoleColor.Green); }
    else { failed++; Say($"  FAIL  {name}{(detail != null ? "  →  " + detail : "")}", ConsoleColor.Red); }
}

Say($"ZATCA Connector — Test 1   ({DateTime.Now:yyyy-MM-dd HH:mm:ss}, {Environment.OSVersion}, .NET {Environment.Version})\n", ConsoleColor.Cyan);

// ── Step 1: engine self-tests ──────────────────────────────────────────────
Say("STEP 1/3  Engine self-tests (checked against ZATCA's official SDK samples)", ConsoleColor.Cyan);
var (code1, out1) = Run("dotnet", "run -c Release --project tests/ZatcaConnector.Tests", root, echo: true);
var summary = out1.Split('\n').LastOrDefault(l => l.Contains("passed,")) ?? "(no summary)";
Check($"Self-tests: {summary.Trim()}", code1 == 0);

// ── Step 2: build + start API with mock ZATCA ───────────────────────────────
Say("\nSTEP 2/3  Build the API and start it with the mock ZATCA", ConsoleColor.Cyan);
var (codeB, outB) = Run("dotnet", "build -c Release src/ZatcaConnector.Api", root, echo: false);
Check("API builds", codeB == 0, codeB == 0 ? null : Tail(outB));
if (codeB != 0) return Finish();

var Base = $"http://localhost:{FreePort()}";
const string AdminKey = "dev-admin-key-change-me";
var dataDir = Path.Combine(Path.GetTempPath(), "zatca-connector-test1-" + DateTime.Now.ToString("yyyyMMddHHmmss"));
var dll = Directory.GetFiles(Path.Combine(root, "src", "ZatcaConnector.Api", "bin", "Release"), "ZatcaConnector.Api.dll", SearchOption.AllDirectories).First();

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
var psi = new ProcessStartInfo("dotnet", $"\"{dll}\" --urls {Base}")
{
    WorkingDirectory = Path.GetDirectoryName(dll)!,
    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
};
psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
psi.Environment["Connector__DataDirectory"] = dataDir;
psi.Environment["Connector__RetryIntervalSeconds"] = "10";
psi.Environment["Connector__FatooraBaseUrlOverride"] = Base + "/mock-zatca";
var apiLog = new StringBuilder();
using var api = Process.Start(psi)!;
api.OutputDataReceived += (_, e) => { if (e.Data != null) lock (apiLog) apiLog.AppendLine(e.Data); };
api.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (apiLog) apiLog.AppendLine(e.Data); };
api.BeginOutputReadLine(); api.BeginErrorReadLine();

var started = false;
for (var i = 0; i < 60 && !started && !api.HasExited; i++) { await Task.Delay(1000); started = await Up(http, Base); }
Check("API started on " + Base, started, started ? null : Tail(apiLog.ToString()));

try
{
    if (started) await EndToEnd(http);
}
catch (Exception ex)
{
    Check("End-to-end run", false, ex.Message);
}
finally
{
    try { if (!api.HasExited) api.Kill(entireProcessTree: true); } catch { }
}
return Finish();

// ── Step 3: end-to-end checks ───────────────────────────────────────────────
async Task EndToEnd(HttpClient h)
{
    Say("\nSTEP 3/3  End-to-end API checks", ConsoleColor.Cyan);

    Say(" 1) Create a client account");
    var (c, j) = await Call(h, "POST", "/admin/tenants", new
    {
        name = "Maximum Speed Tech Supply",
        environment = "Sandbox",
        seller = new
        {
            registrationName = "شركة توريد التكنولوجيا بأقصى سرعة المحدودة | Maximum Speed Tech Supply LTD",
            vatNumber = "399999999900003", idScheme = "CRN", idValue = "1010010000",
            address = new { street = "Prince Sultan", buildingNumber = "2322", district = "Al-Murabba", city = "Riyadh", postalCode = "23333" }
        },
        egs = new { branchName = "Riyadh Branch", industry = "Retail", invoiceTypes = "1100" }
    }, admin: true);
    Check("create tenant → 201", c == 201, $"{c} {j}");
    var key = j?["apiKey"]?.GetValue<string>() ?? "";

    Say(" 2) Onboard with ZATCA (CSR → compliance certificate → 6 compliance checks → production certificate)");
    (c, j) = await Call(h, "POST", "/api/onboarding", new { otp = "123345" }, apiKey: key);
    Check("onboarding → 200", c == 200, $"{c} {j}");
    Check("status Active", S(j, "status") == "Active");
    var compliance = j?["steps"]?.AsArray().Count(s => S(s, "step") == "compliance-check" && s?["ok"]?.GetValue<bool>() == true) ?? 0;
    Check("6 compliance checks passed", compliance == 6, compliance.ToString());

    Say(" 3) Issue documents");
    (c, j) = await Call(h, "POST", "/api/invoices", new
    {
        invoiceNumber = "SIM-0001", category = "Simplified", paymentMeansCode = "48",
        lines = new object[] { new { name = "Haircut", quantity = 1, unitPrice = 120, unitDiscount = 20 }, new { name = "Hair oil", quantity = 2, unitPrice = 35.5 } }
    }, apiKey: key);
    Check("B2C invoice → 201 Reported", c == 201 && S(j, "status") == "Reported", $"{c} {S(j, "status")}");
    Check("VAT total = 25.65", j?["vatTotal"]?.ToString() == "25.65", j?["vatTotal"]?.ToString());
    var simId = S(j, "id");

    (c, j) = await Call(h, "POST", "/api/invoices", new
    {
        invoiceNumber = "STD-0001", category = "Standard", paymentMeansCode = "42",
        buyer = new
        {
            name = "Fatoora Samples LTD", vatNumber = "399999999800003",
            address = new { street = "Salah Al-Din", buildingNumber = "1111", district = "Al-Murooj", city = "Riyadh", postalCode = "12222" }
        },
        lines = new object[] { new { name = "Consulting (hours)", quantity = 10, unitPrice = 450 } }
    }, apiKey: key);
    Check("B2B invoice → 201 Cleared", c == 201 && S(j, "status") == "Cleared", $"{c} {S(j, "status")}");
    var stdId = S(j, "id");

    (c, j) = await Call(h, "POST", "/api/invoices", new
    {
        invoiceNumber = "SIM-CN-0001", category = "Simplified", kind = "CreditNote",
        billingReference = "SIM-0001", reason = "Customer returned the hair oil",
        lines = new object[] { new { name = "Hair oil", quantity = 1, unitPrice = 35.5 } }
    }, apiKey: key);
    Check("credit note → 201, chain number 3", c == 201 && j?["icv"]?.ToString() == "3", $"{c} icv={j?["icv"]}");

    Say(" 4) Safety checks");
    (c, _) = await Call(h, "POST", "/api/invoices", new { invoiceNumber = "SIM-0001", lines = new object[] { new { name = "x", quantity = 1, unitPrice = 1 } } }, apiKey: key);
    Check("duplicate invoice number → 409", c == 409, c.ToString());
    (c, _) = await Call(h, "POST", "/api/invoices", new { invoiceNumber = "STD-BAD", category = "Standard", lines = new object[] { new { name = "x", quantity = 1, unitPrice = 1 } } }, apiKey: key);
    Check("B2B invoice without buyer → 400", c == 400, c.ToString());
    (c, _) = await Call(h, "GET", "/api/me", null, apiKey: "wrong-key");
    Check("wrong API key → 401", c == 401, c.ToString());
    (c, _) = await Call(h, "POST", "/api/invoices", new { invoiceNumber = "SIM-SIMULATE-REJECT-1", lines = new object[] { new { name = "x", quantity = 1, unitPrice = 10 } } }, apiKey: key);
    Check("rejected by ZATCA → 422", c == 422, c.ToString());

    Say(" 5) ZATCA outage → queued, then retried automatically (takes up to ~1 minute)");
    (c, j) = await Call(h, "POST", "/api/invoices", new { invoiceNumber = "SIM-SIMULATE-OUTAGE-1", lines = new object[] { new { name = "x", quantity = 1, unitPrice = 10 } } }, apiKey: key);
    Check("outage → 202 Pending", c == 202, c.ToString());
    var outageId = S(j, "id");
    string? st = null;
    for (var i = 0; i < 24 && st != "Reported"; i++)
    {
        await Task.Delay(5000);
        (_, j) = await Call(h, "GET", $"/api/invoices/{outageId}", null, apiKey: key);
        st = S(j, "status");
    }
    Check("background retry reported it", st == "Reported", st);

    Say(" 6) Download and verify the signed XML");
    var outDir = Path.Combine(root, "test1-output");
    Directory.CreateDirectory(outDir);
    foreach (var (id, file) in new[] { (simId, "b2c-invoice.xml"), (stdId, "b2b-invoice-cleared.xml") })
    {
        var req = new HttpRequestMessage(HttpMethod.Get, $"{Base}/api/invoices/{id}/xml");
        req.Headers.Add("X-Api-Key", key);
        var res = await h.SendAsync(req);
        await File.WriteAllTextAsync(Path.Combine(outDir, file), await res.Content.ReadAsStringAsync(), new UTF8Encoding(false));
        (c, j) = await Call(h, "GET", $"/api/invoices/{id}/verify", null, apiKey: key);
        Check($"{file}: signature + QR verify", j?["valid"]?.GetValue<bool>() == true, j?.ToJsonString());
    }
    Say($"   Sample XML saved in {outDir}");
}

int Finish()
{
    Say($"\nRESULT: {passed} passed, {failed} failed", failed == 0 ? ConsoleColor.Green : ConsoleColor.Red);
    if (failed > 0) Say("Send me test1-results.txt (or a screenshot) and I'll fix it.");
    var file = Path.Combine(root, "test1-results.txt");
    File.WriteAllText(file, log.ToString(), new UTF8Encoding(false));
    Console.WriteLine($"Saved: {file}");
    return failed == 0 ? 0 : 1;
}

async Task<(int, JsonNode?)> Call(HttpClient h, string method, string path, object? body, bool admin = false, string? apiKey = null)
{
    var req = new HttpRequestMessage(new HttpMethod(method), Base + path);
    if (admin) req.Headers.Add("X-Admin-Key", AdminKey);
    if (apiKey != null) req.Headers.Add("X-Api-Key", apiKey);
    if (body != null) req.Content = JsonContent.Create(body);
    using var res = await h.SendAsync(req);
    var text = await res.Content.ReadAsStringAsync();
    JsonNode? node = null;
    try { if (!string.IsNullOrWhiteSpace(text)) node = JsonNode.Parse(text); } catch (JsonException) { }
    return ((int)res.StatusCode, node);
}

static string? S(JsonNode? n, string prop) => n?[prop] is JsonValue v ? v.ToString() : null;

static async Task<bool> Up(HttpClient h, string baseUrl)
{
    try { return (await h.GetAsync(baseUrl + "/health")).IsSuccessStatusCode; } catch { return false; }
}

// Pick a free local port so a leftover process on 5080 can't break the test.
static int FreePort()
{
    var l = new TcpListener(IPAddress.Loopback, 0);
    l.Start();
    var port = ((IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return port;
}

static (int Code, string Output) Run(string file, string args, string cwd, bool echo)
{
    var p = new ProcessStartInfo(file, args) { WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
    p.Environment["DOTNET_NOLOGO"] = "1";
    p.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
    var sb = new StringBuilder();
    using var proc = Process.Start(p)!;
    proc.OutputDataReceived += (_, e) => { if (e.Data == null) return; lock (sb) sb.AppendLine(e.Data); if (echo) Console.WriteLine("    " + e.Data); };
    proc.ErrorDataReceived += (_, e) => { if (e.Data == null) return; lock (sb) sb.AppendLine(e.Data); if (echo) Console.WriteLine("    " + e.Data); };
    proc.BeginOutputReadLine(); proc.BeginErrorReadLine();
    proc.WaitForExit();
    return (proc.ExitCode, sb.ToString());
}

static string Tail(string s) => string.Join(" | ", s.Split('\n').Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)).Take(5).DefaultIfEmpty(s.Length > 400 ? s[^400..] : s));

static string FindRepoRoot()
{
    var d = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (d != null && !File.Exists(Path.Combine(d.FullName, "ZatcaConnector.sln"))) d = d.Parent;
    return d?.FullName ?? throw new InvalidOperationException("Run this from inside the ZatcaConnector folder.");
}
