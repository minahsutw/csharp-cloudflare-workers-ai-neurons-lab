# [C#] Cloudflare Workers AI 免費 Neurons 成本實測: 一個請求到底吃多少

![cover](assets/cover.png)

Workers AI 每天給 10,000 Neurons 免費額度，但「一個請求吃多少」在文件上只有每百萬 token 的換算表。我想知道的是實際請求的歸因方式: 如果 API 不回傳單次用量，就只能靠 dashboard 前後差去猜，量測會很難做。實測結果是 OpenAI 相容 endpoint (`/ai/v1/chat/completions`) 的回應 `usage` 裡直接帶 `neurons` 欄位，每個請求當場就能定價，不必等 dashboard 更新，也不必等額度重置。

這篇用 C# 對正式服務量了六種情境: 三個模型短問答、8B 長輸入、兩個模型長輸出，每組跑三次取中位數，再把回傳的 Neurons 與官方換算公式對照。憑證只從環境變數讀取、程式碼內只有 placeholder，量測用的是自己的測試帳號，未做超額測試（不想為了看錯誤碼燒掉一整天額度）。

## 官方價格口徑

Workers Free 與 Workers Paid 都是每天 10,000 Neurons 免費，00:00 UTC 重置（台北時間 08:00）；Paid 超出部分 US$0.011 / 1,000 Neurons，Free 超出直接失敗。換句話說免費額度的名目價值約 US$0.11/日。本次用到的三個模型官方換算（Neurons / 1M tokens，input / output）: granite-4.0-h-micro 1,542 / 10,158、llama-3.1-8b-instruct-fp8-fast 4,119 / 34,868、llama-3.3-70b-instruct-fp8-fast 26,668 / 204,805。

## 量到的事

第一，`usage.neurons` 與公式推估的差距最大只有 0.015%，差距來自官方表上費率的四捨五入。也就是說 Neurons 不是黑箱計量，給定 token 數就能事前算準到小數點後四位，預算控制可以在送出請求前做，不必事後對帳。同樣輸入三次回傳的 Neurons 完全相同，計量是確定性的，變動的只有模型實際吐出的 token 數。

第二，短請求的成本有一大半是固定開銷。只送「Reply with exactly: OK」一句話，prompt_tokens 就有 35（granite）到 40（llama），這是 chat template 的包裝。8B 短問答一次 0.2345 Neurons，免費額度一天可以打約 42,647 次；70B 同樣一句話 1.4763 Neurons，一天約 6,773 次，模型放大 6.3 倍成本。granite 短問答 0.0743 Neurons，一天約 134,635 次。

第三，輸出才是成本主體。8B 的 output 費率是 input 的約 8.5 倍，長輸出情境（512 completion tokens 頂到 max_tokens）一次 18.1406 Neurons，其中輸出佔 98.4%，免費額度一天只夠約 551 次。相對地把輸入拉到 1,727 tokens、輸出只要 2 tokens，一次 7.1825 Neurons，一天約 1,392 次。控制 max_tokens 比精簡 prompt 更能守住額度，這是這次量測最實用的結論。

第四，便宜模型有穩定性代價。granite 長輸出中位數 1.7154 Neurons，比 8B 便宜 10.6 倍，但三次的 completion_tokens 是 159、406、159（temperature 已設 0），輸出長度不穩定；8B 三次都穩定頂到 512 上限。便宜的代價不只是品質，連成本本身都比較難預測。

還有一個文件與實況不一致的例子: llama-3.2-1b-instruct 還列在官方定價表上，實際呼叫回 HTTP 410、錯誤碼 5028，訊息說已於 2026-11-20 下架。選模型時定價表只能當費率參考，可用性要另外驗證，我把這個錯誤保留在驗證程式裡。

整輪量測（18 次成功請求加 1 次被拒）共吃 88.98 Neurons，約一天免費額度的 0.89%。量測在台北清晨、08:00 重置之前進行，但因為用量是逐請求回傳的，量測值不受額度週期影響；未驗證的是超額當下的錯誤行為，這點留待有需要時再測。

## 程式碼

環境: .NET SDK 11.0.101，TargetFramework net11.0。完整程式在 `src/WorkersAiNeurons/Program.cs`，內容如下。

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

## 實際輸出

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

- Cloudflare Workers AI Pricing: https://developers.cloudflare.com/workers-ai/platform/pricing/ （查證日期 2026-12-25）

我的判斷是，10,000 Neurons/日對個人工具和低流量服務其實很寬裕，前提是模型選對、max_tokens 有設上限；真正會吃掉額度的是無上限的長輸出和習慣性用大模型處理小任務，這兩件事在程式碼裡就能擋下來，不必等帳單提醒。
