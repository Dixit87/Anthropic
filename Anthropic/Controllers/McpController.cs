using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Text;
using System.Net.Http.Headers;

namespace Anthropic.Controllers
{
    [Route("mcp")]
    public class McpController : Controller
    {
        private readonly IConfiguration _configuration;
        private readonly IMemoryCache _cache;
        private readonly HttpClient _httpClient;
        private readonly ILogger<McpController> _logger;

        private readonly string[] _primaryModels = { "llama-3.3-70b-versatile", "llama-3.1-8b-instant" };
        private readonly string[] _fallbackModels = { "llama-3.3-70b-versatile", "llama-3.1-8b-instant" };
        private readonly string[] _groqModels;

        private readonly Dictionary<string, string> _modelForTask = new()
        {
            { "coding", "llama-3.3-70b-versatile" },
            { "analysis", "llama-3.3-70b-versatile" },
            { "quick_chat", "llama-3.1-8b-instant" },
            { "tools", "llama-3.3-70b-versatile" }
        };

        private readonly string _apiKey;
        private readonly string _mcpServerUrl;
        private readonly int _maxIterations;
        private readonly int _toolTimeout;
        private readonly int _chatTimeout;

        public McpController(IConfiguration configuration, IMemoryCache cache, IHttpClientFactory httpClientFactory, ILogger<McpController> logger)
        {
            _configuration = configuration;
            _cache = cache;
            _httpClient = httpClientFactory.CreateClient();
            _logger = logger;

            _apiKey = _configuration["Anthropic:ApiKey"] ?? _configuration["Groq:ApiKey"] ?? string.Empty;
            _mcpServerUrl = _configuration["Mcp:ServerUrl"] ?? "http://127.0.0.1:8001";
            _maxIterations = _configuration.GetValue<int>("Mcp:MaxIterations", 10);
            _toolTimeout = _configuration.GetValue<int>("Mcp:ToolTimeout", 30);
            _chatTimeout = _configuration.GetValue<int>("Mcp:ChatTimeout", 60);

            _groqModels = _primaryModels.Concat(_fallbackModels).Distinct().ToArray();
        }

        // ========== VIEW & STATUS ==========
        [HttpGet("")]
        public IActionResult Index()
        {
            return View("~/Views/Agent/Assistant.cshtml");
        }

        [HttpGet("status")]
        public async Task<IActionResult> ServerStatus()
        {
            try
            {
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var response = await _httpClient.GetAsync($"{_mcpServerUrl}/health", cts.Token);
                stopwatch.Stop();

                var isOnline = response.IsSuccessStatusCode;
                return Json(new
                {
                    status = "success",
                    mcp_server = _mcpServerUrl,
                    online = isOnline,
                    response_ms = stopwatch.ElapsedMilliseconds,
                    message = isOnline ? "MCP server is running." : "MCP server is offline. Run: python mcp_server/server.py"
                });
            }
            catch (Exception ex)
            {
                return Json(new
                {
                    status = "success",
                    mcp_server = _mcpServerUrl,
                    online = false,
                    response_ms = (int?)null,
                    message = "MCP server is offline. Run: python mcp_server/server.py",
                    error = ex.Message
                });
            }
        }

        // ========== MCP DISCOVERY ENDPOINTS ==========
        [HttpGet("tools")]
        public async Task<IActionResult> GetTools()
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var response = await _httpClient.GetAsync($"{_mcpServerUrl}/tools", cts.Token);

                if (!response.IsSuccessStatusCode)
                {
                    return StatusCode(500, new { status = "error", reply = "MCP server not reachable. Make sure Python server is running.", tip = "Run: python mcp_server/server.py" });
                }

                var content = await response.Content.ReadAsStringAsync();
                var doc = JsonDocument.Parse(content);
                var tools = doc.RootElement.TryGetProperty("tools", out var t) ? t : JsonDocument.Parse("[]").RootElement;

                return Json(new { status = "success", count = tools.GetArrayLength(), tools, server = _mcpServerUrl });
            }
            catch (Exception ex)
            {
                _logger.LogError($"McpController GetTools exception: {ex.Message}");
                return StatusCode(500, new { status = "error", reply = $"MCP server error: {ex.Message}", tip = $"Make sure Python MCP server is running on {_mcpServerUrl}" });
            }
        }

        [HttpGet("resources")]
        public async Task<IActionResult> GetResources()
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var response = await _httpClient.GetAsync($"{_mcpServerUrl}/resources", cts.Token);

                if (!response.IsSuccessStatusCode) return StatusCode(500, new { status = "error", reply = "MCP server not reachable." });

                var content = await response.Content.ReadAsStringAsync();
                var doc = JsonDocument.Parse(content);
                var resources = doc.RootElement.TryGetProperty("resources", out var r) ? r : JsonDocument.Parse("[]").RootElement;

                return Json(new { status = "success", count = resources.GetArrayLength(), resources });
            }
            catch (Exception ex)
            {
                _logger.LogError($"McpController GetResources exception: {ex.Message}");
                return StatusCode(500, new { status = "error", reply = $"Error: {ex.Message}" });
            }
        }

        [HttpGet("prompts")]
        public async Task<IActionResult> GetPrompts()
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var response = await _httpClient.GetAsync($"{_mcpServerUrl}/prompts", cts.Token);

                if (!response.IsSuccessStatusCode) return StatusCode(500, new { status = "error", reply = "MCP server not reachable." });

                var content = await response.Content.ReadAsStringAsync();
                var doc = JsonDocument.Parse(content);
                var prompts = doc.RootElement.TryGetProperty("prompts", out var p) ? p : JsonDocument.Parse("[]").RootElement;

                return Json(new { status = "success", count = prompts.GetArrayLength(), prompts });
            }
            catch (Exception ex)
            {
                _logger.LogError($"McpController GetPrompts exception: {ex.Message}");
                return StatusCode(500, new { status = "error", reply = $"Error: {ex.Message}" });
            }
        }

        public class ChatRequest
        {
            public string Message { get; set; } = string.Empty;
            public string SessionId { get; set; } = "default";
            public bool EnableMemory { get; set; } = true;
            public bool Stream { get; set; } = false;
            public string? ModelOverride { get; set; }
        }

        // ========== MAIN CHAT WITH MCP TOOLS ==========
        [HttpPost("chat")]
        public async Task<IActionResult> Chat([FromBody] ChatRequest request)
        {
            if (request == null || string.IsNullOrEmpty(request.Message)) return BadRequest("Message is required");
            if (string.IsNullOrEmpty(_apiKey)) return StatusCode(500, new { status = "error", reply = "GROQ_API_KEY is not set in .env file." });
            if (request.Stream) return await StreamChat(request);

            try
            {
                var messages = BuildMessageContext(request.Message, request.SessionId, request.EnableMemory);
                var mcpTools = await FetchMcpToolsWithCache();

                if (mcpTools.Count == 0) return await DirectGroqChat(request.Message, request.SessionId, request.EnableMemory);

                var groqTools = ConvertMcpToolsToGroq(mcpTools);
                var toolsUsed = new List<object>();
                int totalInputTokens = 0, totalOutputTokens = 0, iteration = 0;

                while (iteration < _maxIterations)
                {
                    iteration++;
                    var preferredModel = request.ModelOverride ?? _modelForTask["tools"];
                    var data = await CallGroqWithTools(messages, groqTools, preferredModel);

                    if (data.Status != "success") return StatusCode(500, data);

                    var responseData = data.Data;
                    var choice = responseData?["choices"]?[0];
                    var finishReason = choice?["finish_reason"]?.ToString() ?? "stop";
                    var messageData = choice?["message"];

                    totalInputTokens += responseData?["usage"]?["prompt_tokens"]?.GetValue<int>() ?? 0;
                    totalOutputTokens += responseData?["usage"]?["completion_tokens"]?.GetValue<int>() ?? 0;

                    var newMsg = new JsonObject { ["role"] = "assistant" };
                    if (messageData?["content"] != null) newMsg["content"] = messageData["content"]?.ToString();
                    
                    if (messageData?["tool_calls"] != null)
                    {
                        newMsg["tool_calls"] = JsonNode.Parse(messageData["tool_calls"]!.ToJsonString());
                    }
                    messages.Add(newMsg);

                    if (finishReason == "tool_calls" && messageData?["tool_calls"] != null)
                    {
                        var toolResults = new List<JsonObject>();

                        foreach (var toolCall in messageData["tool_calls"].AsArray())
                        {
                            var toolName = toolCall?["function"]?["name"]?.ToString();
                            var toolArgsStr = toolCall?["function"]?["arguments"]?.ToString() ?? "{}";
                            var toolCallId = toolCall?["id"]?.ToString();

                            object toolResult;
                            try
                            {
                                var toolInput = JsonSerializer.Deserialize<Dictionary<string, object>>(toolArgsStr);
                                toolResult = await ExecuteMcpTool(toolName, toolInput);
                            }
                            catch
                            {
                                toolResult = new { error = "Invalid tool arguments JSON" };
                            }

                            toolsUsed.Add(new { tool = toolName, input = toolArgsStr, result = toolResult, timestamp = DateTime.UtcNow.ToString("O") });

                            toolResults.Add(new JsonObject
                            {
                                ["role"] = "tool",
                                ["tool_call_id"] = toolCallId,
                                ["content"] = JsonSerializer.Serialize(toolResult)
                            });
                        }

                        foreach (var tr in toolResults) messages.Add(tr);
                        continue;
                    }

                    var finalReply = messageData?["content"]?.ToString() ?? "";

                    if (request.EnableMemory) SaveToMemory(request.SessionId, request.Message, finalReply, toolsUsed.Select(t => ((dynamic)t).tool as string).ToList());

                    return Json(new
                    {
                        status = "success",
                        reply = finalReply,
                        tools_used = toolsUsed,
                        iterations = iteration,
                        mcp_server = _mcpServerUrl,
                        model_used = data.ModelUsed,
                        usage = new { input_tokens = totalInputTokens, output_tokens = totalOutputTokens, total_tokens = totalInputTokens + totalOutputTokens, iterations_cost = iteration },
                        memory_enabled = request.EnableMemory
                    });
                }

                return StatusCode(500, new { status = "error", reply = $"Tool loop exceeded max iterations ({_maxIterations}).", tools_used = toolsUsed });
            }
            catch (Exception ex)
            {
                _logger.LogError($"McpController chat exception: {ex.Message}");
                return StatusCode(500, new { status = "error", reply = $"Error: {ex.Message}" });
            }
        }

        // ========== STREAMING CHAT ==========
        private async Task<IActionResult> StreamChat(ChatRequest request)
        {
            Response.Headers.Append("Content-Type", "text/event-stream");
            Response.Headers.Append("Cache-Control", "no-cache");
            Response.Headers.Append("X-Accel-Buffering", "no");

            try
            {
                var messages = BuildMessageContext(request.Message, request.SessionId, request.EnableMemory);
                var mcpTools = await FetchMcpToolsWithCache();

                if (mcpTools.Count > 0)
                {
                    var groqTools = ConvertMcpToolsToGroq(mcpTools);
                    var data = await CallGroqWithTools(messages, groqTools, request.ModelOverride);

                    if (data.Status == "success")
                    {
                        var choice = data.Data?["choices"]?[0];
                        var messageData = choice?["message"];
                        var finishReason = choice?["finish_reason"]?.ToString();

                        if (finishReason == "tool_calls" && messageData?["tool_calls"] != null)
                        {
                            var newMsg = new JsonObject { ["role"] = "assistant" };
                            newMsg["tool_calls"] = JsonNode.Parse(messageData["tool_calls"]!.ToJsonString());
                            messages.Add(newMsg);

                            foreach (var toolCall in messageData["tool_calls"].AsArray())
                            {
                                var toolName = toolCall?["function"]?["name"]?.ToString();
                                var toolArgsStr = toolCall?["function"]?["arguments"]?.ToString() ?? "{}";
                                var toolInput = JsonSerializer.Deserialize<Dictionary<string, object>>(toolArgsStr);
                                var toolResult = await ExecuteMcpTool(toolName, toolInput);

                                messages.Add(new JsonObject
                                {
                                    ["role"] = "tool",
                                    ["tool_call_id"] = toolCall?["id"]?.ToString(),
                                    ["content"] = JsonSerializer.Serialize(toolResult)
                                });
                            }
                        }
                        else
                        {
                            messages.Add(new JsonObject
                            {
                                ["role"] = "assistant",
                                ["content"] = messageData?["content"]?.ToString() ?? ""
                            });
                        }
                    }
                }

                var preferredModel = request.ModelOverride ?? _modelForTask["quick_chat"];
                await StreamGroqResponse(messages, preferredModel);

                if (request.EnableMemory)
                {
                    SaveToMemory(request.SessionId, request.Message, "[streamed response]", new List<string>());
                }
            }
            catch (Exception ex)
            {
                await Response.WriteAsync($"data: {JsonSerializer.Serialize(new { error = ex.Message })}\n\n");
            }
            
            return new EmptyResult();
        }

        // ========== TOOL EXECUTION ==========
        [HttpPost("tool")]
        public async Task<IActionResult> ExecuteTool([FromBody] JsonElement requestBody)
        {
            var toolName = requestBody.TryGetProperty("tool_name", out var tn) ? tn.GetString() : null;
            if (string.IsNullOrEmpty(toolName)) return BadRequest("tool_name is required");

            var inputStr = requestBody.TryGetProperty("input", out var i) ? i.GetRawText() : "{}";
            var input = JsonSerializer.Deserialize<Dictionary<string, object>>(inputStr) ?? new Dictionary<string, object>();
            var isAsync = requestBody.TryGetProperty("async", out var a) && a.GetBoolean();

            if (isAsync)
            {
                return Json(new { status = "accepted", tool_name = toolName, job_id = "mcp_tool_" + Guid.NewGuid().ToString("N"), message = "Tool execution queued." });
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = await ExecuteMcpTool(toolName, input);
            sw.Stop();

            return Json(new { status = "success", tool_name = toolName, input = input, result = result, execution_ms = sw.ElapsedMilliseconds, timestamp = DateTime.UtcNow.ToString("O") });
        }

        // ========== RESOURCE & PROMPT ACCESS ==========
        [HttpGet("access-resource")]
        public async Task<IActionResult> AccessResource([FromQuery] string uri)
        {
            if (string.IsNullOrEmpty(uri)) return BadRequest("uri is required");

            try
            {
                var response = await _httpClient.GetAsync($"{_mcpServerUrl}/resources/read?uri={Uri.EscapeDataString(uri)}");
                if (!response.IsSuccessStatusCode) return StatusCode(500, new { status = "error", reply = "Failed to read resource: " + await response.Content.ReadAsStringAsync() });

                return Json(new { status = "success", uri = uri, content = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement });
            }
            catch (Exception ex)
            {
                _logger.LogError($"McpController accessResource exception: {ex.Message}");
                return StatusCode(500, new { status = "error", reply = $"Error: {ex.Message}" });
            }
        }

        [HttpPost("use-prompt")]
        public async Task<IActionResult> UsePrompt([FromBody] JsonElement requestBody)
        {
            var promptName = requestBody.TryGetProperty("prompt_name", out var pn) ? pn.GetString() : null;
            if (string.IsNullOrEmpty(promptName)) return BadRequest("prompt_name is required");

            var argsStr = requestBody.TryGetProperty("arguments", out var a) ? a.GetRawText() : "{}";
            var modelOverride = requestBody.TryGetProperty("model_override", out var mo) ? mo.GetString() : null;

            if (string.IsNullOrEmpty(_apiKey)) return StatusCode(500, new { status = "error", reply = "GROQ_API_KEY is not set." });

            try
            {
                var payload = new { name = promptName, arguments = JsonSerializer.Deserialize<Dictionary<string, object>>(argsStr) };
                var response = await _httpClient.PostAsJsonAsync($"{_mcpServerUrl}/prompts/get", payload);

                if (!response.IsSuccessStatusCode) return StatusCode(500, new { status = "error", reply = "Failed to get prompt: " + await response.Content.ReadAsStringAsync() });

                var promptData = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var messagesArray = promptData.RootElement.TryGetProperty("messages", out var msgs) ? msgs.EnumerateArray().ToList() : new List<JsonElement>();

                if (!messagesArray.Any()) return StatusCode(500, new { status = "error", reply = "No messages returned from prompt template." });

                var messages = messagesArray.Select(m => JsonNode.Parse(m.GetRawText())!.AsObject()).ToList();
                var preferredModel = modelOverride ?? _modelForTask["analysis"];
                var data = await CallGroq(messages, preferredModel);

                if (data.Status != "success") return StatusCode(500, data);

                var responseData = data.Data;
                var reply = responseData?["choices"]?[0]?["message"]?["content"]?.ToString() ?? "No response.";

                return Json(new
                {
                    status = "success",
                    prompt_name = promptName,
                    arguments = payload.arguments,
                    reply = reply,
                    model_used = data.ModelUsed,
                    usage = new
                    {
                        input_tokens = responseData?["usage"]?["prompt_tokens"]?.GetValue<int>() ?? 0,
                        output_tokens = responseData?["usage"]?["completion_tokens"]?.GetValue<int>() ?? 0,
                        total_tokens = (responseData?["usage"]?["prompt_tokens"]?.GetValue<int>() ?? 0) + (responseData?["usage"]?["completion_tokens"]?.GetValue<int>() ?? 0)
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError($"McpController usePrompt exception: {ex.Message}");
                return StatusCode(500, new { status = "error", reply = $"Error: {ex.Message}" });
            }
        }

        // ========== BUILT-IN DATABASE TOOLS CHAT ==========
        [HttpPost("chat-builtin")]
        public async Task<IActionResult> ChatWithBuiltinTools([FromBody] ChatRequest request)
        {
            if (string.IsNullOrEmpty(request.Message)) return BadRequest("Message is required");
            if (string.IsNullOrEmpty(_apiKey)) return StatusCode(500, new { status = "error", reply = "GROQ_API_KEY is not set." });

            var tools = new List<object>
            {
                new { type = "function", function = new { name = "get_db_tables", description = "List all tables available in the database.", parameters = new { type = "object", properties = new { }, required = new string[] { } } } },
                new { type = "function", function = new { name = "query_table", description = "Query a specific database table.", parameters = new { type = "object", properties = new { table = new { type = "string" }, limit = new { type = "integer" }, offset = new { type = "integer" }, where = new { type = "string" } }, required = new[] { "table" } } } },
                new { type = "function", function = new { name = "get_table_schema", description = "Get column names and types.", parameters = new { type = "object", properties = new { table = new { type = "string" } }, required = new[] { "table" } } } },
                new { type = "function", function = new { name = "count_records", description = "Count total records.", parameters = new { type = "object", properties = new { table = new { type = "string" }, where = new { type = "string" } }, required = new[] { "table" } } } },
                new { type = "function", function = new { name = "execute_raw_query", description = "Execute a raw SELECT query.", parameters = new { type = "object", properties = new { query = new { type = "string" } }, required = new[] { "query" } } } }
            };

            var messages = BuildMessageContext(request.Message, request.SessionId, request.EnableMemory, true);
            var toolsUsed = new List<object>();
            int totalInputTokens = 0, totalOutputTokens = 0, iteration = 0;

            while (iteration < _maxIterations)
            {
                iteration++;
                try
                {
                    var preferredModel = request.ModelOverride ?? _modelForTask["tools"];
                    var data = await CallGroqWithTools(messages, tools, preferredModel);

                    if (data.Status != "success") return StatusCode(500, data);

                    var responseData = data.Data;
                    var choice = responseData?["choices"]?[0];
                    var finishReason = choice?["finish_reason"]?.ToString() ?? "stop";
                    var messageData = choice?["message"];

                    totalInputTokens += responseData?["usage"]?["prompt_tokens"]?.GetValue<int>() ?? 0;
                    totalOutputTokens += responseData?["usage"]?["completion_tokens"]?.GetValue<int>() ?? 0;

                    var newMsg = new JsonObject { ["role"] = "assistant" };
                    if (messageData?["content"] != null) newMsg["content"] = messageData["content"]?.ToString();
                    if (messageData?["tool_calls"] != null) newMsg["tool_calls"] = JsonNode.Parse(messageData["tool_calls"]!.ToJsonString());
                    messages.Add(newMsg);

                    if (finishReason == "tool_calls" && messageData?["tool_calls"] != null)
                    {
                        var toolResults = new List<JsonObject>();

                        foreach (var toolCall in messageData["tool_calls"].AsArray())
                        {
                            var toolName = toolCall?["function"]?["name"]?.ToString() ?? "";
                            var toolArgsStr = toolCall?["function"]?["arguments"]?.ToString() ?? "{}";
                            var toolInput = JsonSerializer.Deserialize<Dictionary<string, object>>(toolArgsStr) ?? new Dictionary<string, object>();
                            
                            var toolResult = await ExecuteBuiltinTool(toolName, toolInput);

                            toolsUsed.Add(new { tool = toolName, input = toolInput, timestamp = DateTime.UtcNow.ToString("O") });

                            toolResults.Add(new JsonObject
                            {
                                ["role"] = "tool",
                                ["tool_call_id"] = toolCall?["id"]?.ToString(),
                                ["content"] = JsonSerializer.Serialize(toolResult)
                            });
                        }

                        foreach (var tr in toolResults) messages.Add(tr);
                        continue;
                    }

                    var finalReply = messageData?["content"]?.ToString() ?? "";

                    if (request.EnableMemory) SaveToMemory(request.SessionId, request.Message, finalReply, toolsUsed.Select(t => ((dynamic)t).tool as string).ToList());

                    return Json(new
                    {
                        status = "success",
                        reply = finalReply,
                        tools_used = toolsUsed,
                        mode = "built-in database tools",
                        model_used = data.ModelUsed,
                        usage = new { input_tokens = totalInputTokens, output_tokens = totalOutputTokens, total_tokens = totalInputTokens + totalOutputTokens }
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogError($"McpController chatWithBuiltinTools exception: {ex.Message}");
                    return StatusCode(500, new { status = "error", reply = $"Error: {ex.Message}" });
                }
            }

            return StatusCode(500, new { status = "error", reply = "Loop exceeded max iterations." });
        }

        // ========== MEMORY MANAGEMENT ==========
        [HttpGet("memory")]
        public IActionResult GetMemory([FromQuery] string session_id = "default")
        {
            var memory = _cache.Get<List<object>>($"mcp_memory_{session_id}") ?? new List<object>();
            return Json(new { status = "success", session_id = session_id, message_count = memory.Count, messages = memory });
        }

        [HttpPost("clear-memory")]
        public IActionResult ClearMemory([FromBody] JsonElement requestBody)
        {
            var sessionId = requestBody.TryGetProperty("session_id", out var sid) ? sid.GetString() : "default";
            _cache.Remove($"mcp_memory_{sessionId}");
            return Json(new { status = "success", session_id = sessionId, message = "Memory cleared successfully." });
        }

        // ========== PRIVATE HELPERS ==========
        private List<JsonObject> BuildMessageContext(string userMessage, string sessionId, bool enableMemory, bool isBuiltin = false)
        {
            var systemPrompt = isBuiltin
                ? "You are a database assistant with direct database access. Use the available tools to query the database and answer questions precisely. Always provide clear, complete final answers with data insights. Be cautious with large datasets."
                : "You are a helpful assistant connected to an MCP server with external tools. Use available tools to help answer questions accurately. After getting tool results, synthesize a clear and complete final answer. If tools fail, inform the user transparently.";

            var messages = new List<JsonObject>
            {
                new JsonObject { ["role"] = "system", ["content"] = systemPrompt }
            };

            if (enableMemory)
            {
                var memory = _cache.Get<List<Dictionary<string, object>>>($"mcp_memory_{sessionId}") ?? new List<Dictionary<string, object>>();
                foreach (var entry in memory)
                {
                    if (entry.TryGetValue("user", out var u) && u != null) messages.Add(new JsonObject { ["role"] = "user", ["content"] = u.ToString() });
                    if (entry.TryGetValue("assistant", out var a) && a != null) messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = a.ToString() });
                }
            }

            messages.Add(new JsonObject { ["role"] = "user", ["content"] = userMessage });
            return messages;
        }

        private void SaveToMemory(string sessionId, string userMessage, string assistantReply, List<string> toolsUsed)
        {
            var memory = _cache.Get<List<Dictionary<string, object>>>($"mcp_memory_{sessionId}") ?? new List<Dictionary<string, object>>();

            memory.Add(new Dictionary<string, object>
            {
                { "user", userMessage },
                { "assistant", assistantReply },
                { "tools", toolsUsed },
                { "time", DateTime.UtcNow.ToString("O") }
            });

            if (memory.Count > 20) memory = memory.Skip(memory.Count - 20).ToList();

            _cache.Set($"mcp_memory_{sessionId}", memory, TimeSpan.FromHours(24));
        }

        private async Task<JsonArray> FetchMcpToolsWithCache()
        {
            return await _cache.GetOrCreateAsync("mcp_tools", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(60);
                return await FetchMcpTools();
            }) ?? new JsonArray();
        }

        private async Task<JsonArray> FetchMcpTools()
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var response = await _httpClient.GetAsync($"{_mcpServerUrl}/tools", cts.Token);
                if (!response.IsSuccessStatusCode) return new JsonArray();

                var content = await response.Content.ReadAsStringAsync();
                var doc = JsonDocument.Parse(content);
                if (doc.RootElement.TryGetProperty("tools", out var tools))
                {
                    return JsonNode.Parse(tools.GetRawText())?.AsArray() ?? new JsonArray();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"MCP server not available: {ex.Message}");
            }
            return new JsonArray();
        }

        private List<object> ConvertMcpToolsToGroq(JsonArray mcpTools)
        {
            var result = new List<object>();
            foreach (var tool in mcpTools)
            {
                if (tool == null) continue;
                var schema = tool["inputSchema"]?.AsObject() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject(), ["required"] = new JsonArray() };
                if (schema["properties"] == null || schema["properties"]?.AsObject().Count == 0) schema["properties"] = new JsonObject();

                result.Add(new
                {
                    type = "function",
                    function = new
                    {
                        name = tool["name"]?.ToString(),
                        description = tool["description"]?.ToString() ?? "",
                        parameters = schema
                    }
                });
            }
            return result;
        }

        private async Task<object> ExecuteMcpTool(string? toolName, Dictionary<string, object>? input)
        {
            if (string.IsNullOrEmpty(toolName)) return new { error = "Tool name missing." };

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_toolTimeout));
                var response = await _httpClient.PostAsJsonAsync($"{_mcpServerUrl}/tools/call", new { name = toolName, arguments = input ?? new Dictionary<string, object>() }, cts.Token);

                if (!response.IsSuccessStatusCode) return new { error = $"MCP tool '{toolName}' failed: " + await response.Content.ReadAsStringAsync(), status = (int)response.StatusCode };

                var content = await response.Content.ReadAsStringAsync();
                return string.IsNullOrWhiteSpace(content) ? new { error = "Empty response from MCP server." } : JsonSerializer.Deserialize<object>(content)!;
            }
            catch (Exception ex)
            {
                _logger.LogError($"executeMcpTool '{toolName}' exception: {ex.Message}");
                return new { error = $"MCP tool execution error: {ex.Message}", tool_name = toolName };
            }
        }

        private async Task<IActionResult> DirectGroqChat(string message, string sessionId = "default", bool enableMemory = true)
        {
            var messages = BuildMessageContext(message, sessionId, enableMemory);
            var data = await CallGroq(messages);

            if (data.Status != "success") return StatusCode(500, data);

            var responseData = data.Data;
            var reply = responseData?["choices"]?[0]?["message"]?["content"]?.ToString() ?? "No response.";

            if (enableMemory) SaveToMemory(sessionId, message, reply, new List<string>());

            return Json(new
            {
                status = "success",
                reply = reply,
                mode = "direct (MCP server offline)",
                warning = "MCP server is not running. Using direct Groq chat.",
                model_used = data.ModelUsed,
                usage = new
                {
                    input_tokens = responseData?["usage"]?["prompt_tokens"]?.GetValue<int>() ?? 0,
                    output_tokens = responseData?["usage"]?["completion_tokens"]?.GetValue<int>() ?? 0
                }
            });
        }

        private async Task<(string Status, JsonObject? Data, string? ModelUsed, string? Reply)> CallGroq(List<JsonObject> messages, string? preferredModel = null)
        {
            string lastError = "";
            var modelsToTry = preferredModel != null && _groqModels.Contains(preferredModel)
                ? new[] { preferredModel }.Concat(_groqModels).Distinct().ToList()
                : _groqModels.ToList();

            foreach (var model in modelsToTry)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_chatTimeout));
                    var req = new HttpRequestMessage(HttpMethod.Post, "https://api.groq.com/openai/v1/chat/completions");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                    req.Content = new StringContent(JsonSerializer.Serialize(new { model = model, messages = messages, temperature = 0.3, max_tokens = 4096, top_p = 0.9 }), Encoding.UTF8, "application/json");

                    var response = await _httpClient.SendAsync(req, cts.Token);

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
                        lastError = $"Model {model}: " + await response.Content.ReadAsStringAsync();
                        continue;
                    }

                    var content = await response.Content.ReadAsStringAsync();
                    return ("success", JsonNode.Parse(content)!.AsObject(), model, null);
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                }
            }
            return ("error", null, null, $"All Groq models failed. Last error: {lastError}");
        }

        private async Task<(string Status, JsonObject? Data, string? ModelUsed, string? Reply)> CallGroqWithTools(List<JsonObject> messages, List<object> tools, string? preferredModel = null)
        {
            string lastError = "";
            var modelsToTry = preferredModel != null && _groqModels.Contains(preferredModel)
                ? new[] { preferredModel }.Concat(_groqModels).Distinct().ToList()
                : _groqModels.ToList();

            foreach (var model in modelsToTry)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_chatTimeout));
                    var req = new HttpRequestMessage(HttpMethod.Post, "https://api.groq.com/openai/v1/chat/completions");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                    req.Content = new StringContent(JsonSerializer.Serialize(new { model = model, messages = messages, tools = tools, tool_choice = "auto", temperature = 0.3, max_tokens = 4096, top_p = 0.9 }), Encoding.UTF8, "application/json");

                    var response = await _httpClient.SendAsync(req, cts.Token);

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
                        lastError = $"Model {model}: " + await response.Content.ReadAsStringAsync();
                        continue;
                    }

                    var content = await response.Content.ReadAsStringAsync();
                    return ("success", JsonNode.Parse(content)!.AsObject(), model, null);
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                }
            }
            return ("error", null, null, $"All Groq models failed. Last error: {lastError}");
        }

        private async Task StreamGroqResponse(List<JsonObject> messages, string? preferredModel = null)
        {
            var model = preferredModel ?? _modelForTask["quick_chat"];
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_chatTimeout));
                var req = new HttpRequestMessage(HttpMethod.Post, "https://api.groq.com/openai/v1/chat/completions");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                req.Content = new StringContent(JsonSerializer.Serialize(new { model = model, messages = messages, temperature = 0.3, max_tokens = 4096, stream = true }), Encoding.UTF8, "application/json");
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

                using var response = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                using var stream = await response.Content.ReadAsStreamAsync();
                using var reader = new StreamReader(stream);

                while (!reader.EndOfStream)
                {
                    var line = await reader.ReadLineAsync();
                    if (string.IsNullOrEmpty(line) || !line.StartsWith("data:")) continue;

                    var data = line.Substring(5).Trim();
                    if (data == "[DONE]")
                    {
                        await Response.WriteAsync($"data: {JsonSerializer.Serialize(new { done = true })}\n\n");
                        await Response.Body.FlushAsync();
                        break;
                    }

                    try
                    {
                        var json = JsonDocument.Parse(data);
                        if (json.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0 &&
                            choices[0].TryGetProperty("delta", out var delta) && delta.TryGetProperty("content", out var content))
                        {
                            await Response.WriteAsync($"data: {JsonSerializer.Serialize(new { content = content.GetString() })}\n\n");
                            await Response.Body.FlushAsync();
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                await Response.WriteAsync($"data: {JsonSerializer.Serialize(new { error = ex.Message })}\n\n");
            }
        }

        // ========== BUILT-IN TOOL IMPLEMENTATIONS ==========
        private async Task<object> ExecuteBuiltinTool(string toolName, Dictionary<string, object> input)
        {
            return toolName switch
            {
                "get_db_tables" => await BuiltinGetTables(),
                "query_table" => await BuiltinQueryTable(input),
                "get_table_schema" => await BuiltinGetSchema(input),
                "count_records" => await BuiltinCountRecords(input),
                "execute_raw_query" => await BuiltinRawQuery(input),
                _ => new { error = $"Unknown built-in tool: {toolName}" }
            };
        }

        private SqlConnection GetConnection()
        {
            return new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
        }

        private async Task<object> BuiltinGetTables()
        {
            try
            {
                using var conn = GetConnection();
                await conn.OpenAsync();
                using var cmd = new SqlCommand("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE'", conn);
                using var reader = await cmd.ExecuteReaderAsync();
                var tables = new List<string>();
                while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
                return new { tables = tables, count = tables.Count };
            }
            catch (Exception ex)
            {
                return new { error = "DB error: " + ex.Message };
            }
        }

        private async Task<object> BuiltinQueryTable(Dictionary<string, object> input)
        {
            var table = input.GetValueOrDefault("table")?.ToString();
            var limitStr = input.GetValueOrDefault("limit")?.ToString();
            var offsetStr = input.GetValueOrDefault("offset")?.ToString();
            var where = input.GetValueOrDefault("where")?.ToString();

            if (string.IsNullOrEmpty(table)) return new { error = "table name is required." };
            int limit = int.TryParse(limitStr, out int l) ? Math.Min(l, 100) : 5;
            int offset = int.TryParse(offsetStr, out int o) ? o : 0;

            try
            {
                using var conn = GetConnection();
                await conn.OpenAsync();

                var sql = $"SELECT * FROM [{table}]";
                if (!string.IsNullOrEmpty(where)) sql += $" WHERE {where}";
                sql += $" ORDER BY (SELECT NULL) OFFSET {offset} ROWS FETCH NEXT {limit} ROWS ONLY";

                using var cmd = new SqlCommand(sql, conn);
                using var reader = await cmd.ExecuteReaderAsync();
                var records = new List<Dictionary<string, object>>();

                while (await reader.ReadAsync())
                {
                    var row = new Dictionary<string, object>();
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        row[reader.GetName(i)] = reader.IsDBNull(i) ? null! : reader.GetValue(i);
                    }
                    records.Add(row);
                }

                return new { table = table, limit = limit, offset = offset, count = records.Count, records = records };
            }
            catch (Exception ex)
            {
                return new { error = "DB error: " + ex.Message };
            }
        }

        private async Task<object> BuiltinGetSchema(Dictionary<string, object> input)
        {
            var table = input.GetValueOrDefault("table")?.ToString();
            if (string.IsNullOrEmpty(table)) return new { error = "table name is required." };

            try
            {
                using var conn = GetConnection();
                await conn.OpenAsync();
                using var cmd = new SqlCommand("SELECT COLUMN_NAME, DATA_TYPE, IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = @t", conn);
                cmd.Parameters.AddWithValue("@t", table);
                using var reader = await cmd.ExecuteReaderAsync();
                var columns = new List<object>();

                while (await reader.ReadAsync())
                {
                    columns.Add(new
                    {
                        column = reader.GetString(0),
                        type = reader.GetString(1),
                        nullable = reader.GetString(2) == "YES"
                    });
                }

                return new { table = table, columns = columns };
            }
            catch (Exception ex)
            {
                return new { error = "DB error: " + ex.Message };
            }
        }

        private async Task<object> BuiltinCountRecords(Dictionary<string, object> input)
        {
            var table = input.GetValueOrDefault("table")?.ToString();
            var where = input.GetValueOrDefault("where")?.ToString();
            if (string.IsNullOrEmpty(table)) return new { error = "table name is required." };

            try
            {
                using var conn = GetConnection();
                await conn.OpenAsync();
                var sql = $"SELECT COUNT(*) FROM [{table}]";
                if (!string.IsNullOrEmpty(where)) sql += $" WHERE {where}";

                using var cmd = new SqlCommand(sql, conn);
                var count = (int)await cmd.ExecuteScalarAsync()!;
                return new { table = table, count = count };
            }
            catch (Exception ex)
            {
                return new { error = "DB error: " + ex.Message };
            }
        }

        private async Task<object> BuiltinRawQuery(Dictionary<string, object> input)
        {
            var query = input.GetValueOrDefault("query")?.ToString();
            if (string.IsNullOrEmpty(query)) return new { error = "query is required." };
            if (!query.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) return new { error = "Only SELECT queries are allowed for safety." };

            try
            {
                using var conn = GetConnection();
                await conn.OpenAsync();
                using var cmd = new SqlCommand(query, conn);
                using var reader = await cmd.ExecuteReaderAsync();
                var records = new List<Dictionary<string, object>>();

                while (await reader.ReadAsync())
                {
                    var row = new Dictionary<string, object>();
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        row[reader.GetName(i)] = reader.IsDBNull(i) ? null! : reader.GetValue(i);
                    }
                    records.Add(row);
                }

                return new { query = query, count = records.Count, records = records };
            }
            catch (Exception ex)
            {
                return new { error = "Query error: " + ex.Message };
            }
        }
    }
}
