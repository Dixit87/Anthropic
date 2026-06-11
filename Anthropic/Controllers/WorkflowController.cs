using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using System.Text.Json;
using System.Text;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace Anthropic.Controllers
{
    [Route("agent/workflow")]
    public class WorkflowController : Controller
    {
        private readonly string[] _primaryModels = {
            "llama-3.3-70b-versatile",
            "llama-3.1-8b-instant"
        };

        private readonly string[] _fallbackModels = {
            "gemma2-9b-it",
            "mixtral-8x7b-32768",
            "llama3-70b-8192",
            "llama3-8b-8192"
        };

        private readonly string[] _groqModels;

        private readonly Dictionary<string, string> _modelForTask = new()
        {
            { "planning", "llama-3.3-70b-versatile" },
            { "routing", "llama-3.1-8b-instant" },
            { "execution", "llama-3.3-70b-versatile" },
            { "synthesis", "llama-3.3-70b-versatile" },
            { "specialist", "llama-3.3-70b-versatile" },
            { "classification", "llama-3.1-8b-instant" },
            { "parallel", "llama-3.1-8b-instant" }
        };

        private readonly string _apiKey;
        private readonly int _maxTokens;
        private readonly int _chatTimeout;

        private readonly IConfiguration _configuration;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IMemoryCache _cache;
        private readonly ILogger<WorkflowController> _logger;

        public WorkflowController(IConfiguration configuration, IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<WorkflowController> logger)
        {
            _configuration = configuration;
            _httpClientFactory = httpClientFactory;
            _cache = cache;
            _logger = logger;

            _apiKey = configuration["Groq:ApiKey"] ?? string.Empty;
            _maxTokens = configuration.GetValue<int>("Groq:MaxTokens", 4096);
            _chatTimeout = configuration.GetValue<int>("Groq:ChatTimeout", 60);

            _groqModels = _primaryModels.Concat(_fallbackModels).ToArray();
        }

        [HttpGet("")]
        public IActionResult Index()
        {
            return View("~/Views/Agent/Workflow.cshtml");
        }

        [HttpPost("chain")]
        public async Task<IActionResult> Chain([FromForm] string topic, [FromForm] string session_id = "default", [FromForm] bool enable_memory = true, [FromForm] bool stream = false, [FromForm] string? model_override = null)
        {
            if (string.IsNullOrWhiteSpace(topic) || topic.Length > 500) return BadRequest("Topic required (max 500).");
            
            if (model_override != null && !_groqModels.Contains(model_override)) return BadRequest("Invalid model.");

            if (string.IsNullOrEmpty(_apiKey)) return StatusCode(500, new { status = "error", reply = "GROQ_API_KEY is not set." });

            if (stream)
            {
                await StreamChainAsync(topic);
                return new EmptyResult();
            }

            var steps = new List<object>();
            int totalInput = 0, totalOutput = 0;

            try
            {
                // Step 1: Generate an outline
                var step1Result = await CallGroqAsync(
                    $"Create a clear and concise outline for a technical blog post about: \"{topic}\". Return only the outline with numbered sections and bullet points. No introduction text.",
                    "You are a technical writer who creates well-structured outlines.",
                    0.3f,
                    model_override ?? _modelForTask["planning"]
                );

                if (!(bool)step1Result["success"]) return ErrorResponse($"Step 1 (Outline) failed: {step1Result["error"]}");

                string outline = (string)step1Result["reply"];
                totalInput += (int)step1Result["input_tokens"];
                totalOutput += (int)step1Result["output_tokens"];

                steps.Add(new
                {
                    step = 1,
                    name = "Generate Outline",
                    output = outline,
                    model_used = step1Result["model_used"] ?? "unknown",
                    tokens = new { input = step1Result["input_tokens"], output = step1Result["output_tokens"] }
                });

                // Step 2: Write full content from outline
                var step2Result = await CallGroqAsync(
                    $"Using this outline:\n\n{outline}\n\nWrite a complete, detailed technical blog post about \"{topic}\". Each section should be 2-3 paragraphs. Use clear headings. Include code examples where relevant.",
                    "You are an expert technical writer who writes engaging and accurate blog posts.",
                    0.7f,
                    model_override ?? _modelForTask["execution"]
                );

                if (!(bool)step2Result["success"]) return ErrorResponse($"Step 2 (Content) failed: {step2Result["error"]}");

                string fullContent = (string)step2Result["reply"];
                totalInput += (int)step2Result["input_tokens"];
                totalOutput += (int)step2Result["output_tokens"];

                steps.Add(new
                {
                    step = 2,
                    name = "Write Full Content",
                    output = fullContent,
                    model_used = step2Result["model_used"] ?? "unknown",
                    tokens = new { input = step2Result["input_tokens"], output = step2Result["output_tokens"] }
                });

                // Step 3: Review and polish the final content
                var step3Result = await CallGroqAsync(
                    $"Review and improve this blog post:\n\n{fullContent}\n\nCheck for: clarity, technical accuracy, flow, and grammar. Return the improved final version only — no commentary about what was changed.",
                    "You are a senior technical editor who improves clarity and quality.",
                    0.3f,
                    model_override ?? _modelForTask["synthesis"]
                );

                if (!(bool)step3Result["success"]) return ErrorResponse($"Step 3 (Review) failed: {step3Result["error"]}");

                string finalContent = (string)step3Result["reply"];
                totalInput += (int)step3Result["input_tokens"];
                totalOutput += (int)step3Result["output_tokens"];

                steps.Add(new
                {
                    step = 3,
                    name = "Review and Polish",
                    output = finalContent,
                    model_used = step3Result["model_used"] ?? "unknown",
                    tokens = new { input = step3Result["input_tokens"], output = step3Result["output_tokens"] }
                });

                if (enable_memory)
                {
                    SaveToMemory(session_id, "chain", topic, finalContent, steps);
                }

                return Json(new
                {
                    status = "success",
                    workflow = "chaining",
                    topic = topic,
                    total_steps = steps.Count,
                    final_output = finalContent,
                    steps = steps,
                    total_usage = new
                    {
                        input_tokens = totalInput,
                        output_tokens = totalOutput,
                        total_tokens = totalInput + totalOutput
                    },
                    memory_enabled = enable_memory
                });
            }
            catch (Exception e)
            {
                _logger.LogError($"WorkflowController chain Exception: {e.Message}");
                return ErrorResponse(e.Message);
            }
        }

        private async Task StreamChainAsync(string topic)
        {
            Response.ContentType = "text/event-stream";
            Response.Headers.Append("Cache-Control", "no-cache");
            Response.Headers.Append("X-Accel-Buffering", "no");

            try
            {
                // Step 1: Outline
                await WriteStreamAsync(new { step = 1, status = "generating_outline" });

                var step1Result = await CallGroqAsync(
                    $"Create a clear and concise outline for a technical blog post about: \"{topic}\". Return only the outline with numbered sections and bullet points.",
                    "You are a technical writer who creates well-structured outlines.",
                    0.3f,
                    _modelForTask["planning"]
                );

                if (!(bool)step1Result["success"])
                {
                    await WriteStreamAsync(new { error = $"Step 1 failed: {step1Result["error"]}" });
                    return;
                }

                string outline = (string)step1Result["reply"];
                await WriteStreamAsync(new { step = 1, status = "complete", output = outline });

                // Step 2: Content
                await WriteStreamAsync(new { step = 2, status = "writing_content" });

                var step2Result = await CallGroqAsync(
                    $"Using this outline:\n\n{outline}\n\nWrite a complete, detailed technical blog post about \"{topic}\".",
                    "You are an expert technical writer.",
                    0.7f,
                    _modelForTask["execution"]
                );

                if (!(bool)step2Result["success"])
                {
                    await WriteStreamAsync(new { error = $"Step 2 failed: {step2Result["error"]}" });
                    return;
                }

                string fullContent = (string)step2Result["reply"];
                await WriteStreamAsync(new { step = 2, status = "complete", output = fullContent });

                // Step 3: Polish
                await WriteStreamAsync(new { step = 3, status = "polishing" });

                var step3Result = await CallGroqAsync(
                    $"Review and improve this blog post:\n\n{fullContent}\n\nReturn the improved final version only.",
                    "You are a senior technical editor.",
                    0.3f,
                    _modelForTask["synthesis"]
                );

                if (!(bool)step3Result["success"])
                {
                    await WriteStreamAsync(new { error = $"Step 3 failed: {step3Result["error"]}" });
                    return;
                }

                string finalContent = (string)step3Result["reply"];
                await WriteStreamAsync(new { step = 3, status = "complete", output = finalContent });
                await WriteStreamAsync(new { done = true, final_output = finalContent });
            }
            catch (Exception e)
            {
                await WriteStreamAsync(new { error = e.Message });
            }
        }

        private async Task WriteStreamAsync(object data)
        {
            var json = JsonSerializer.Serialize(data);
            var bytes = Encoding.UTF8.GetBytes($"data: {json}\n\n");
            await Response.Body.WriteAsync(bytes, 0, bytes.Length);
            await Response.Body.FlushAsync();
        }

        [HttpPost("route")]
        public async Task<IActionResult> RouteAction([FromForm] string message, [FromForm] string session_id = "default", [FromForm] bool enable_memory = true, [FromForm] string? model_override = null)
        {
            if (string.IsNullOrWhiteSpace(message) || message.Length > 2000) return BadRequest("Message required (max 2000).");
            if (model_override != null && !_groqModels.Contains(model_override)) return BadRequest("Invalid model.");
            if (string.IsNullOrEmpty(_apiKey)) return StatusCode(500, new { status = "error", reply = "GROQ_API_KEY is not set." });

            try
            {
                var routerResult = await CallGroqAsync(
                    $"Classify the following user message into exactly ONE of these categories:\ncode, debug, explain, database, general\n\nRules:\n- code: user wants to write or generate code\n- debug: user has an error or bug to fix\n- explain: user wants a concept explained\n- database: user is asking about DB, migrations, models, queries\n- general: anything else\n\nUser message: \"{message}\"\n\nRespond with ONLY the category word. Nothing else.",
                    "You are a precise request classifier. Output only the category label.",
                    0.0f,
                    model_override ?? _modelForTask["classification"]
                );

                if (!(bool)routerResult["success"]) return ErrorResponse($"Routing step failed: {routerResult["error"]}");

                string category = ((string)routerResult["reply"]).Trim().ToLower();
                var validCategories = new[] { "code", "debug", "explain", "database", "general" };
                if (!validCategories.Contains(category)) category = "general";

                string specialistPrompt = GetSpecialistPrompt(category);

                var messages = new List<Dictionary<string, string>>
                {
                    new() { { "role", "system" }, { "content", specialistPrompt } },
                    new() { { "role", "user" }, { "content", message } }
                };

                if (enable_memory)
                {
                    messages = InjectMemory(messages, session_id);
                }

                var specialistResult = await CallGroqWithMessagesAsync(
                    messages,
                    0.5f,
                    model_override ?? _modelForTask["specialist"]
                );

                if (!(bool)specialistResult["success"]) return ErrorResponse($"Specialist step failed: {specialistResult["error"]}");

                if (enable_memory)
                {
                    SaveToMemory(session_id, "route", message, (string)specialistResult["reply"], new List<object> { new { category = category, specialist = specialistPrompt } });
                }

                return Json(new
                {
                    status = "success",
                    workflow = "routing",
                    category = category,
                    reply = specialistResult["reply"],
                    model_used = specialistResult["model_used"] ?? "unknown",
                    routing = new { detected_category = category, specialist_prompt = specialistPrompt },
                    total_usage = new
                    {
                        input_tokens = (int)routerResult["input_tokens"] + (int)specialistResult["input_tokens"],
                        output_tokens = (int)routerResult["output_tokens"] + (int)specialistResult["output_tokens"],
                        total_tokens = (int)routerResult["input_tokens"] + (int)routerResult["output_tokens"] + (int)specialistResult["input_tokens"] + (int)specialistResult["output_tokens"]
                    },
                    memory_enabled = enable_memory
                });
            }
            catch (Exception e)
            {
                _logger.LogError($"WorkflowController route Exception: {e.Message}");
                return ErrorResponse(e.Message);
            }
        }

        [HttpPost("parallelize")]
        public async Task<IActionResult> Parallelize([FromForm] string topic, [FromForm] string? model_override = null)
        {
            if (string.IsNullOrWhiteSpace(topic) || topic.Length > 500) return BadRequest("Topic required (max 500).");
            if (model_override != null && !_groqModels.Contains(model_override)) return BadRequest("Invalid model.");
            if (string.IsNullOrEmpty(_apiKey)) return StatusCode(500, new { status = "error", reply = "GROQ_API_KEY is not set." });

            var parallelTasks = new[]
            {
                new { name = "Technical Analysis", prompt = $"Give a concise technical analysis of: \"{topic}\". Cover architecture, implementation details, and best practices. Keep it to 3-4 paragraphs.", system = "You are a senior software architect. Focus on technical depth and precision." },
                new { name = "Beginner Explanation", prompt = $"Explain \"{topic}\" to a complete beginner with no technical background. Use simple language, analogies, and a real-world example. Keep it to 3-4 paragraphs.", system = "You are a patient teacher who excels at making complex topics simple." },
                new { name = "Pros and Cons", prompt = $"List the key advantages and disadvantages of \"{topic}\". Be objective and balanced. Format as two clear lists.", system = "You are an objective analyst who provides balanced assessments." }
            };

            var startTime = DateTime.UtcNow;
            string preferredModel = model_override ?? _modelForTask["parallel"];
            var client = _httpClientFactory.CreateClient();

            var tasks = parallelTasks.Select(async task =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_chatTimeout));
                    var req = new HttpRequestMessage(HttpMethod.Post, "https://api.groq.com/openai/v1/chat/completions");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                    
                    var payload = new
                    {
                        model = preferredModel,
                        messages = new[] { new { role = "system", content = task.system }, new { role = "user", content = task.prompt } },
                        temperature = 0.5f,
                        max_tokens = _maxTokens
                    };
                    req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                    var response = await client.SendAsync(req, cts.Token);
                    if (response.IsSuccessStatusCode)
                    {
                        var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                        var choice = data.RootElement.GetProperty("choices")[0];
                        return new
                        {
                            name = task.name,
                            output = choice.GetProperty("message").TryGetProperty("content", out var c) && c.ValueKind != JsonValueKind.Null ? c.GetString() : "No response.",
                            success = true,
                            model_used = preferredModel,
                            tokens = new
                            {
                                input = data.RootElement.GetProperty("usage").GetProperty("prompt_tokens").GetInt32(),
                                output = data.RootElement.GetProperty("usage").GetProperty("completion_tokens").GetInt32()
                            }
                        };
                    }
                    _logger.LogError($"Parallel task '{task.name}' failed: {await response.Content.ReadAsStringAsync()}");
                }
                catch (Exception e)
                {
                    _logger.LogError($"Parallel task '{task.name}' exception: {e.Message}");
                }

                return new
                {
                    name = task.name,
                    output = "This analysis failed. Please try again.",
                    success = false,
                    model_used = preferredModel,
                    tokens = new { input = 0, output = 0 }
                };
            }).ToList();

            var results = await Task.WhenAll(tasks);
            var elapsed = (DateTime.UtcNow - startTime).TotalSeconds;

            int totalInput = results.Sum(r => r.tokens.input);
            int totalOutput = results.Sum(r => r.tokens.output);

            var successfulOutputs = results.Where(r => r.success).Select(r => $"## {r.name}\n{r.output}");
            string combinedText = string.Join("\n\n---\n\n", successfulOutputs);

            var summaryResult = await CallGroqAsync(
                $"You have received three different analyses of \"{topic}\":\n\n{combinedText}\n\nWrite a brief 2-paragraph synthesis that combines the most important insights from all three perspectives.",
                "You are a skilled editor who synthesizes multiple perspectives into a cohesive summary.",
                0.4f,
                model_override ?? _modelForTask["synthesis"]
            );

            string combinedSummary = (bool)summaryResult["success"] ? (string)summaryResult["reply"] : "Could not generate combined summary.";
            totalInput += (int)summaryResult["input_tokens"];
            totalOutput += (int)summaryResult["output_tokens"];

            return Json(new
            {
                status = "success",
                workflow = "parallelization",
                topic = topic,
                parallel_tasks = parallelTasks.Length,
                elapsed_seconds = Math.Round(elapsed, 2),
                model_used = preferredModel,
                combined_summary = combinedSummary,
                results = results,
                total_usage = new
                {
                    input_tokens = totalInput,
                    output_tokens = totalOutput,
                    total_tokens = totalInput + totalOutput
                }
            });
        }

        [HttpPost("agent")]
        public async Task<IActionResult> Agent([FromForm] string task, [FromForm] int max_steps = 5, [FromForm] string session_id = "default", [FromForm] bool enable_memory = true, [FromForm] string? model_override = null)
        {
            if (string.IsNullOrWhiteSpace(task) || task.Length > 1000) return BadRequest("Task required (max 1000).");
            if (model_override != null && !_groqModels.Contains(model_override)) return BadRequest("Invalid model.");
            if (string.IsNullOrEmpty(_apiKey)) return StatusCode(500, new { status = "error", reply = "GROQ_API_KEY is not set." });

            var planResult = await CallGroqAsync(
                $"You are a task planner. Break down the following task into 2-4 clear, executable subtasks.\n\nTask: \"{task}\"\n\nReturn ONLY a JSON array of subtask strings. No explanation. No markdown. Example: [\"Research the topic\", \"Write the outline\", \"Draft the content\"]",
                "You are a precise task planner. Output only valid JSON arrays.",
                0.2f,
                model_override ?? _modelForTask["planning"]
            );

            if (!(bool)planResult["success"]) return ErrorResponse($"Planning step failed: {planResult["error"]}");

            string rawPlan = Regex.Replace((string)planResult["reply"], @"^```json\s*|\s*```$", "", RegexOptions.Singleline).Trim();
            List<string> subtasks;
            try
            {
                subtasks = JsonSerializer.Deserialize<List<string>>(rawPlan) ?? new List<string> { task };
            }
            catch
            {
                subtasks = new List<string> { task };
            }

            subtasks = subtasks.Take(max_steps).ToList();
            var agentSteps = new List<object>();
            string context = $"Original task: {task}\n\n";
            int totalInput = (int)planResult["input_tokens"];
            int totalOutput = (int)planResult["output_tokens"];

            foreach (var (subtask, i) in subtasks.Select((v, i) => (v, i)))
            {
                int stepNumber = i + 1;
                var stepResult = await CallGroqAsync(
                    $"You are working on a multi-step task.\n\n{context}\nCurrent subtask (Step {stepNumber}): {subtask}\n\nComplete this subtask thoroughly. Your output will be used as context for the next step.",
                    "You are a capable AI agent completing tasks step by step. Be thorough and precise.",
                    0.5f,
                    model_override ?? _modelForTask["execution"]
                );

                if (!(bool)stepResult["success"])
                {
                    agentSteps.Add(new { step = stepNumber, subtask = subtask, output = $"Step failed: {stepResult["error"]}", success = false, model_used = stepResult["model_used"] ?? "unknown" });
                    break;
                }

                string stepOutput = (string)stepResult["reply"];
                totalInput += (int)stepResult["input_tokens"];
                totalOutput += (int)stepResult["output_tokens"];
                context += $"Step {stepNumber} result ({subtask}):\n{stepOutput}\n\n";

                agentSteps.Add(new { step = stepNumber, subtask = subtask, output = stepOutput, success = true, model_used = stepResult["model_used"] ?? "unknown", tokens = new { input = stepResult["input_tokens"], output = stepResult["output_tokens"] } });
            }

            var finalResult = await CallGroqAsync(
                $"You have completed a multi-step task. Here is everything that was done:\n\n{context}\nWrite a clear, well-structured final answer that combines all steps into one complete response to the original task: \"{task}\"",
                "You are an expert at synthesizing multi-step work into clear final answers.",
                0.4f,
                model_override ?? _modelForTask["synthesis"]
            );

            string finalOutput = (bool)finalResult["success"] ? (string)finalResult["reply"] : context;
            totalInput += (int)finalResult["input_tokens"];
            totalOutput += (int)finalResult["output_tokens"];

            if (enable_memory)
            {
                SaveToMemory(session_id, "agent", task, finalOutput, agentSteps);
            }

            return Json(new
            {
                status = "success",
                workflow = "agent",
                task = task,
                plan = subtasks,
                total_steps = agentSteps.Count,
                final_output = finalOutput,
                agent_steps = agentSteps,
                model_used = finalResult["model_used"] ?? "unknown",
                total_usage = new { input_tokens = totalInput, output_tokens = totalOutput, total_tokens = totalInput + totalOutput },
                memory_enabled = enable_memory
            });
        }

        [HttpGet("memory")]
        public IActionResult GetMemory([FromQuery] string session_id = "default")
        {
            var memory = _cache.Get<List<object>>($"workflow_memory_{session_id}") ?? new List<object>();
            return Json(new { status = "success", session_id = session_id, message_count = memory.Count, workflows = memory });
        }

        [HttpPost("clear_memory")]
        public IActionResult ClearMemory([FromForm] string session_id = "default")
        {
            _cache.Remove($"workflow_memory_{session_id}");
            return Json(new { status = "success", session_id = session_id, message = "Workflow memory cleared successfully." });
        }

        private async Task<Dictionary<string, object>> CallGroqAsync(string message, string systemPrompt = "You are a helpful assistant.", float temperature = 0.5f, string? preferredModel = null)
        {
            var messages = new List<Dictionary<string, string>>
            {
                new() { { "role", "system" }, { "content", systemPrompt } },
                new() { { "role", "user" }, { "content", message } }
            };
            return await CallGroqWithMessagesAsync(messages, temperature, preferredModel);
        }

        private async Task<Dictionary<string, object>> CallGroqWithMessagesAsync(List<Dictionary<string, string>> messages, float temperature = 0.5f, string? preferredModel = null)
        {
            string lastError = "";
            var modelsToTry = _groqModels.ToList();
            if (preferredModel != null && _groqModels.Contains(preferredModel))
            {
                modelsToTry.Remove(preferredModel);
                modelsToTry.Insert(0, preferredModel);
            }

            var client = _httpClientFactory.CreateClient();

            foreach (var model in modelsToTry)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_chatTimeout));
                    var req = new HttpRequestMessage(HttpMethod.Post, "https://api.groq.com/openai/v1/chat/completions");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                    
                    var payload = new
                    {
                        model = model,
                        messages = messages,
                        temperature = temperature,
                        max_tokens = _maxTokens,
                        top_p = 0.9f
                    };
                    req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                    var response = await client.SendAsync(req, cts.Token);

                    if ((int)response.StatusCode == 429)
                    {
                        lastError = $"Model {model} rate limited (429)";
                        await Task.Delay(1000);
                        continue;
                    }

                    if ((int)response.StatusCode >= 500)
                    {
                        lastError = $"Model {model} server error ({(int)response.StatusCode})";
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        lastError = $"Model {model}: {await response.Content.ReadAsStringAsync()}";
                        continue;
                    }

                    var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    var choice = data.RootElement.GetProperty("choices")[0];

                    return new Dictionary<string, object>
                    {
                        { "success", true },
                        { "reply", choice.GetProperty("message").TryGetProperty("content", out var c) && c.ValueKind != JsonValueKind.Null ? c.GetString()! : "" },
                        { "input_tokens", data.RootElement.GetProperty("usage").GetProperty("prompt_tokens").GetInt32() },
                        { "output_tokens", data.RootElement.GetProperty("usage").GetProperty("completion_tokens").GetInt32() },
                        { "model_used", model }
                    };
                }
                catch (Exception e)
                {
                    lastError = e.Message;
                }
            }

            return new Dictionary<string, object> { { "success", false }, { "error", $"All Groq models failed. Last error: {lastError}" }, { "input_tokens", 0 }, { "output_tokens", 0 } };
        }

        private string GetSpecialistPrompt(string category)
        {
            return category switch
            {
                "code" => "You are an expert Laravel and C# developer.\nAlways provide complete, working code with proper namespaces and imports.\nInclude inline comments explaining key lines.\nMention the file path where the code should go.",
                "debug" => "You are a .NET debugging expert.\nWhen given an error, always:\n1. Explain what caused the error in plain English\n2. Show the exact fix with corrected code\n3. List the dotnet CLI commands to run after fixing\n4. Mention how to prevent this error in the future.",
                "explain" => "You are a patient ASP.NET Core teacher.\nExplain concepts clearly with:\n- A simple one-sentence definition\n- A real-world analogy\n- A practical code example\n- When to use it vs alternatives",
                "database" => "You are an Entity Framework Core / SQL database expert.\nFor any database question always cover:\n- The schema/model\n- The DbContext setup\n- Example query\n- Any relevant CLI commands",
                "general" => "You are a knowledgeable and friendly ASP.NET Core assistant.\nGive clear, practical answers.\nAlways include examples and mention relevant documentation when helpful.",
                _ => "You are a helpful ASP.NET Core assistant."
            };
        }

        private List<Dictionary<string, string>> InjectMemory(List<Dictionary<string, string>> messages, string sessionId)
        {
            var memory = _cache.Get<List<Dictionary<string, string>>>($"workflow_memory_{sessionId}") ?? new List<Dictionary<string, string>>();
            if (memory.Count == 0) return messages;

            string systemContent = messages[0]["content"] ?? "";
            string memoryContext = "Previous workflow context:\n";

            foreach (var entry in memory.TakeLast(3))
            {
                string result = entry["result"].Length > 200 ? entry["result"].Substring(0, 200) + "..." : entry["result"];
                memoryContext += $"Task: {entry["task"]}\nResult: {result}\n\n";
            }

            messages[0]["content"] = systemContent + "\n\n" + memoryContext;
            return messages;
        }

        private void SaveToMemory(string sessionId, string workflow, string task, string result, List<object> steps)
        {
            var memory = _cache.Get<List<Dictionary<string, string>>>($"workflow_memory_{sessionId}") ?? new List<Dictionary<string, string>>();

            memory.Add(new Dictionary<string, string>
            {
                { "workflow", workflow },
                { "task", task },
                { "result", result },
                { "steps", steps.Count.ToString() },
                { "time", DateTime.UtcNow.ToString("o") }
            });

            if (memory.Count > 10)
            {
                memory = memory.TakeLast(10).ToList();
            }

            _cache.Set($"workflow_memory_{sessionId}", memory, TimeSpan.FromHours(24));
        }

        private IActionResult ErrorResponse(string message)
        {
            return StatusCode(500, new { status = "error", reply = message });
        }
    }
}
