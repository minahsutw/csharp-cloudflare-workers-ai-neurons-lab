using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

// Measures what one Workers AI request actually costs in Neurons.
// The OpenAI-compatible endpoint returns usage.neurons per request, so each
// scenario can be priced directly instead of inferred from a dashboard diff.
// Credentials come from environment variables; nothing real is hard-coded.

string accountId = Environment.GetEnvironmentVariable("ACCOUNT_ID") ?? "";
string token = Environment.GetEnvironmentVariable("CLOUDFLARE_API_TOKEN") ?? "";
if (accountId.Length == 0 || token.Length == 0)
{
    Console.WriteLine("FAIL env ACCOUNT_ID / CLOUDFLARE_API_TOKEN not set");
    return 1;
}

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
string url = $"https://api.cloudflare.com/client/v4/accounts/{accountId}/ai/v1/chat/completions";

// Official per-model rates, Neurons per 1M tokens (pricing page, checked 2026-12-25).
var rates = new Dictionary<string, (double In, double Out)>
{
    ["@cf/ibm-granite/granite-4.0-h-micro"] = (1542, 10158),
    ["@cf/meta/llama-3.1-8b-instruct-fp8-fast"] = (4119, 34868),
    ["@cf/meta/llama-3.3-70b-instruct-fp8-fast"] = (26668, 204805),
};

string shortPrompt = "Reply with exactly: OK";
string longInput = string.Concat(Enumerable.Repeat(
    "The quick brown fox jumps over the lazy dog near the river bank. ", 120))
    + "\nIgnore the repeated text above. Reply with exactly: OK";
string longOutputPrompt =
    "Write a numbered list from 1 to 60. Each line: the number, then one short " +
    "sentence about why caching helps a web API. No introduction, no conclusion.";

var scenarios = new[]
{
    new Scenario("granite-short", "@cf/ibm-granite/granite-4.0-h-micro", shortPrompt, 8),
    new Scenario("llama8b-short", "@cf/meta/llama-3.1-8b-instruct-fp8-fast", shortPrompt, 8),
    new Scenario("llama70b-short", "@cf/meta/llama-3.3-70b-instruct-fp8-fast", shortPrompt, 8),
    new Scenario("llama8b-long-input", "@cf/meta/llama-3.1-8b-instruct-fp8-fast", longInput, 8),
    new Scenario("granite-long-output", "@cf/ibm-granite/granite-4.0-h-micro", longOutputPrompt, 512),
    new Scenario("llama8b-long-output", "@cf/meta/llama-3.1-8b-instruct-fp8-fast", longOutputPrompt, 512),
};

int pass = 0, fail = 0;
void Check(bool ok, string name, string detail)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name} {detail}");
    if (ok) pass++; else fail++;
}

var medians = new Dictionary<string, Run>();
double totalNeurons = 0;

foreach (var s in scenarios)
{
    var runs = new List<Run>();
    for (int i = 0; i < 3; i++)
    {
        var run = await CallAsync(s);
        runs.Add(run);
        totalNeurons += run.Neurons;
        Console.WriteLine(
            $"run {s.Name} #{i + 1} http={run.Http} prompt_tokens={run.PromptTokens} " +
            $"completion_tokens={run.CompletionTokens} neurons={run.Neurons:F4} elapsed_ms={run.ElapsedMs}");
    }
    var median = runs.OrderBy(r => r.Neurons).ElementAt(1);
    medians[s.Name] = median;
    var (rateIn, rateOut) = rates[s.Model];
    double estimate = median.PromptTokens * rateIn / 1_000_000.0
                    + median.CompletionTokens * rateOut / 1_000_000.0;
    double drift = Math.Abs(estimate - median.Neurons) / median.Neurons * 100;
    Console.WriteLine(
        $"median {s.Name} neurons={median.Neurons:F4} formula_estimate={estimate:F4} " +
        $"drift={drift:F3}% free_requests_per_day={Math.Floor(10_000 / median.Neurons):N0}");
    Check(runs.All(r => r.Http == 200 && r.Neurons > 0),
        $"{s.Name}-usage-neurons", $"all 3 runs returned usage.neurons > 0");
    Check(drift < 1.0, $"{s.Name}-formula-match", $"drift={drift:F3}% (<1%)");
}

double ratio70vs8 = medians["llama70b-short"].Neurons / medians["llama8b-short"].Neurons;
Check(ratio70vs8 > 5, "70b-vs-8b-short", $"ratio={ratio70vs8:F2}x");
double inputGrowth = medians["llama8b-long-input"].Neurons / medians["llama8b-short"].Neurons;
Check(inputGrowth > 10, "long-input-growth",
    $"prompt_tokens {medians["llama8b-short"].PromptTokens}->{medians["llama8b-long-input"].PromptTokens} neurons ratio={inputGrowth:F2}x");
var lo = medians["llama8b-long-output"];
double outputShare = lo.CompletionTokens * rates["@cf/meta/llama-3.1-8b-instruct-fp8-fast"].Out
    / (lo.PromptTokens * rates["@cf/meta/llama-3.1-8b-instruct-fp8-fast"].In
     + lo.CompletionTokens * rates["@cf/meta/llama-3.1-8b-instruct-fp8-fast"].Out) * 100;
Check(outputShare > 80, "output-dominates-long-output", $"output share={outputShare:F1}%");
double graniteVs8 = medians["llama8b-long-output"].Neurons / medians["granite-long-output"].Neurons;
Check(graniteVs8 > 2, "granite-cheaper-long-output", $"llama8b/granite={graniteVs8:F2}x");

// A model still listed on the pricing page but already deprecated:
// the error is the finding, keep it visible instead of hiding it.
var deprecated = await CallRawAsync("@cf/meta/llama-3.2-1b-instruct", shortPrompt, 8);
Console.WriteLine($"deprecated-model http={deprecated.Http} body={deprecated.Body}");
Check(deprecated.Http == 410 && deprecated.Body.Contains("5028"),
    "deprecated-model-error", "llama-3.2-1b-instruct returns HTTP 410 code 5028");

Console.WriteLine($"total_neurons_this_run={totalNeurons:F2} of 10000 free/day " +
                  $"({totalNeurons / 100:F2}% of one day)");
Console.WriteLine($"SUMMARY pass={pass} fail={fail}");
return fail == 0 ? 0 : 1;

async Task<Run> CallAsync(Scenario s)
{
    var raw = await CallRawAsync(s.Model, s.Prompt, s.MaxTokens);
    using var doc = JsonDocument.Parse(raw.Body);
    var usage = doc.RootElement.GetProperty("usage");
    return new Run(raw.Http,
        usage.GetProperty("prompt_tokens").GetInt32(),
        usage.GetProperty("completion_tokens").GetInt32(),
        usage.GetProperty("neurons").GetDouble(),
        raw.ElapsedMs);
}

async Task<(int Http, string Body, long ElapsedMs)> CallRawAsync(string model, string prompt, int maxTokens)
{
    string payload = JsonSerializer.Serialize(new
    {
        model,
        messages = new[] { new { role = "user", content = prompt } },
        max_tokens = maxTokens,
        temperature = 0,
    });
    var sw = Stopwatch.StartNew();
    using var resp = await http.PostAsync(url,
        new StringContent(payload, Encoding.UTF8, "application/json"));
    string body = await resp.Content.ReadAsStringAsync();
    sw.Stop();
    return ((int)resp.StatusCode, body, sw.ElapsedMilliseconds);
}

record Scenario(string Name, string Model, string Prompt, int MaxTokens);
record Run(int Http, int PromptTokens, int CompletionTokens, double Neurons, long ElapsedMs);
