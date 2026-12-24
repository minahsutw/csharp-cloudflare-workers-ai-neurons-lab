# [C#] Cloudflare Workers AI free Neurons, measured: what one request actually costs

![cover](assets/cover.png)

Workers AI includes 10,000 free Neurons per day, but the docs only give per-million-token conversion rates. The practical question is attribution: if the API did not report per-request usage, measuring anything would mean diffing a dashboard. It turns out the OpenAI-compatible endpoint (`/ai/v1/chat/completions`) returns a `neurons` field inside `usage`, so every request prices itself on the spot, with no dashboard lag and no waiting for the daily reset.

This lab measures six scenarios from C# against the real service: short replies on three models, a long input on the 8B model, and long outputs on two models, three runs each, median reported, each compared against the official conversion formula. Credentials come from environment variables only, the code carries placeholders, the account is my own test account, and I did not test the over-quota error path (burning a full day of quota to see an error code did not seem worth it).

## Official pricing

Both Workers Free and Workers Paid include 10,000 Neurons per day, resetting at 00:00 UTC; Paid bills US$0.011 per 1,000 Neurons above that, Free simply fails. The free allocation is nominally worth about US$0.11/day. Official rates for the three models used here (Neurons per 1M tokens, input / output): granite-4.0-h-micro 1,542 / 10,158, llama-3.1-8b-instruct-fp8-fast 4,119 / 34,868, llama-3.3-70b-instruct-fp8-fast 26,668 / 204,805.

## What the numbers say

First, reported `usage.neurons` matches the formula estimate within 0.015% at worst, and that gap is just rounding in the published rates. Neurons are not a black box: given token counts you can price a request before sending it, and identical inputs returned identical Neuron counts across runs. Metering is deterministic; only the model's output length varies.

Second, short requests are mostly fixed overhead. Sending just "Reply with exactly: OK" already costs 35 prompt tokens on granite and 40 on llama, which is chat-template packaging. An 8B short reply costs 0.2345 Neurons, about 42,647 requests per free day; the same sentence on the 70B model costs 1.4763 Neurons, about 6,773 per day, a 6.3x step for model size alone. Granite short replies cost 0.0743 Neurons, about 134,635 per day.

Third, output is where the money goes. The 8B output rate is roughly 8.5x its input rate, and the long-output scenario (512 completion tokens, hitting max_tokens) costs 18.1406 Neurons with output at 98.4% of the total, about 551 requests per free day. A 1,727-token input with a 2-token reply costs 7.1825 Neurons, about 1,392 per day. Capping max_tokens protects the quota far more than trimming prompts does; that is the most useful finding here.

Fourth, the cheap model charges in stability. Granite long output medians 1.7154 Neurons, 10.6x cheaper than the 8B, but its completion lengths were 159, 406, and 159 tokens at temperature 0, while the 8B hit the 512 cap all three times. The discount costs output predictability, including cost predictability.

One documentation mismatch worth keeping: llama-3.2-1b-instruct is still listed on the official pricing page, yet calling it returns HTTP 410 with error code 5028, deprecated on 2026-11-20. Treat the pricing table as a rate reference only and verify availability separately; the check stays in the program.

The whole run, 18 successful requests plus one rejection, consumed 88.98 Neurons, about 0.89% of one free day. Measurement happened before the 08:00 Taipei reset, but per-request reporting makes the values independent of the quota cycle; the over-quota error behavior remains untested.

## Code

Environment: .NET SDK 11.0.101, TargetFramework net11.0. The full program lives in `src/WorkersAiNeurons/Program.cs`:

```csharp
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
```

## Actual output

```text
run granite-short #1 http=200 prompt_tokens=35 completion_tokens=2 neurons=0.0743 elapsed_ms=1202
run granite-short #2 http=200 prompt_tokens=35 completion_tokens=2 neurons=0.0743 elapsed_ms=642
run granite-short #3 http=200 prompt_tokens=35 completion_tokens=2 neurons=0.0743 elapsed_ms=943
median granite-short neurons=0.0743 formula_estimate=0.0743 drift=0.015% free_requests_per_day=134,635
PASS granite-short-usage-neurons all 3 runs returned usage.neurons > 0
PASS granite-short-formula-match drift=0.015% (<1%)
run llama8b-short #1 http=200 prompt_tokens=40 completion_tokens=2 neurons=0.2345 elapsed_ms=417
run llama8b-short #2 http=200 prompt_tokens=40 completion_tokens=2 neurons=0.2345 elapsed_ms=292
run llama8b-short #3 http=200 prompt_tokens=40 completion_tokens=2 neurons=0.2345 elapsed_ms=305
median llama8b-short neurons=0.2345 formula_estimate=0.2345 drift=0.008% free_requests_per_day=42,647
PASS llama8b-short-usage-neurons all 3 runs returned usage.neurons > 0
PASS llama8b-short-formula-match drift=0.008% (<1%)
run llama70b-short #1 http=200 prompt_tokens=40 completion_tokens=2 neurons=1.4763 elapsed_ms=3325
run llama70b-short #2 http=200 prompt_tokens=40 completion_tokens=2 neurons=1.4763 elapsed_ms=541
run llama70b-short #3 http=200 prompt_tokens=40 completion_tokens=2 neurons=1.4763 elapsed_ms=480
median llama70b-short neurons=1.4763 formula_estimate=1.4763 drift=0.001% free_requests_per_day=6,773
PASS llama70b-short-usage-neurons all 3 runs returned usage.neurons > 0
PASS llama70b-short-formula-match drift=0.001% (<1%)
run llama8b-long-input #1 http=200 prompt_tokens=1727 completion_tokens=2 neurons=7.1825 elapsed_ms=480
run llama8b-long-input #2 http=200 prompt_tokens=1727 completion_tokens=2 neurons=7.1825 elapsed_ms=348
run llama8b-long-input #3 http=200 prompt_tokens=1727 completion_tokens=2 neurons=7.1825 elapsed_ms=361
median llama8b-long-input neurons=7.1825 formula_estimate=7.1832 drift=0.011% free_requests_per_day=1,392
PASS llama8b-long-input-usage-neurons all 3 runs returned usage.neurons > 0
PASS llama8b-long-input-formula-match drift=0.011% (<1%)
run granite-long-output #1 http=200 prompt_tokens=65 completion_tokens=159 neurons=1.7154 elapsed_ms=5088
run granite-long-output #2 http=200 prompt_tokens=65 completion_tokens=406 neurons=4.2245 elapsed_ms=11473
run granite-long-output #3 http=200 prompt_tokens=65 completion_tokens=159 neurons=1.7154 elapsed_ms=5718
median granite-long-output neurons=1.7154 formula_estimate=1.7154 drift=0.002% free_requests_per_day=5,829
PASS granite-long-output-usage-neurons all 3 runs returned usage.neurons > 0
PASS granite-long-output-formula-match drift=0.002% (<1%)
run llama8b-long-output #1 http=200 prompt_tokens=70 completion_tokens=512 neurons=18.1406 elapsed_ms=2424
run llama8b-long-output #2 http=200 prompt_tokens=70 completion_tokens=512 neurons=18.1406 elapsed_ms=2328
run llama8b-long-output #3 http=200 prompt_tokens=70 completion_tokens=512 neurons=18.1406 elapsed_ms=2642
median llama8b-long-output neurons=18.1406 formula_estimate=18.1407 drift=0.001% free_requests_per_day=551
PASS llama8b-long-output-usage-neurons all 3 runs returned usage.neurons > 0
PASS llama8b-long-output-formula-match drift=0.001% (<1%)
PASS 70b-vs-8b-short ratio=6.30x
PASS long-input-growth prompt_tokens 40->1727 neurons ratio=30.63x
PASS output-dominates-long-output output share=98.4%
PASS granite-cheaper-long-output llama8b/granite=10.58x
deprecated-model http=410 body={"errors":[{"message":"AiError: Model has been deprecated: @cf/meta/llama-3.2-1b-instruct was deprecated on 2026-11-20. See the model catalog for alternatives: https://developers.cloudflare.com/workers-ai/models/ (172515f9-5e15-4e19-9c77-e734122c1610)","code":5028}],"success":false,"result":{},"messages":[]}
PASS deprecated-model-error llama-3.2-1b-instruct returns HTTP 410 code 5028
total_neurons_this_run=88.98 of 10000 free/day (0.89% of one day)
SUMMARY pass=17 fail=0
```

## Reference

- Cloudflare Workers AI Pricing: https://developers.cloudflare.com/workers-ai/platform/pricing/ (checked 2026-12-25)

My take: 10,000 Neurons a day is generous for personal tools and low-traffic services, provided the model fits the task and max_tokens is capped. What actually drains the quota is unbounded long output and reaching for a big model out of habit, and both are fixable in code before any bill shows up.
