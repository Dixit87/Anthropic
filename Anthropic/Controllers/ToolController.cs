using Microsoft.AspNetCore.Mvc;
using System.Text.Json;
using System.Text;
using System.Net.Http.Headers;
using Microsoft.Data.SqlClient;

namespace Anthropic.Controllers
{
    [Route("tool")]
    public class ToolController : Controller
    {
        private readonly string[] _groqModels = {
            "llama-3.3-70b-versatile",
            "llama-3.1-8b-instant"
        };

        private readonly string _apiKey;
        private readonly string _serperApiKey;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IConfiguration _configuration;
        private readonly ILogger<ToolController> _logger;

        public ToolController(IConfiguration configuration, IHttpClientFactory httpClientFactory, ILogger<ToolController> logger)
        {
            _configuration = configuration;
            _httpClientFactory = httpClientFactory;
            _logger = logger;

            _apiKey = configuration["Anthropic:ApiKey"] ?? configuration["Groq:ApiKey"] ?? string.Empty;
            _serperApiKey = configuration["Serper:ApiKey"] ?? string.Empty;
        }

        private List<Dictionary<string, object>> GetToolDefinitions()
        {
            return new List<Dictionary<string, object>>
            {
                new Dictionary<string, object>
                {
                    { "type", "function" },
                    { "function", new Dictionary<string, object>
                        {
                            { "name", "get_user" },
                            { "description", "Fetch a user record from the database by user ID. Use this when the user asks about a specific user's details, name, email, or account information." },
                            { "parameters", new Dictionary<string, object>
                                {
                                    { "type", "object" },
                                    { "properties", new Dictionary<string, object>
                                        {
                                            { "user_id", new { type = "integer", description = "The unique ID of the user to fetch from the database." } }
                                        }
                                    },
                                    { "required", new[] { "user_id" } }
                                }
                            }
                        }
                    }
                },
                new Dictionary<string, object>
                {
                    { "type", "function" },
                    { "function", new Dictionary<string, object>
                        {
                            { "name", "search_posts" },
                            { "description", "Search blog posts in the database by keyword." },
                            { "parameters", new Dictionary<string, object>
                                {
                                    { "type", "object" },
                                    { "properties", new Dictionary<string, object>
                                        {
                                            { "keyword", new { type = "string", description = "The search keyword to find matching posts by title or content." } },
                                            { "limit", new { type = "integer", description = "Maximum number of results to return. Default is 5." } }
                                        }
                                    },
                                    { "required", new[] { "keyword" } }
                                }
                            }
                        }
                    }
                },
                new Dictionary<string, object>
                {
                    { "type", "function" },
                    { "function", new Dictionary<string, object>
                        {
                            { "name", "get_database_stats" },
                            { "description", "Get statistics from the database such as total users, total posts, or recent activity counts." },
                            { "parameters", new Dictionary<string, object>
                                {
                                    { "type", "object" },
                                    { "properties", new Dictionary<string, object>
                                        {
                                            { "table", new { type = "string", description = "The database table to get stats for. Allowed values: users, posts.", @enum = new[] { "users", "posts" } } }
                                        }
                                    },
                                    { "required", new[] { "table" } }
                                }
                            }
                        }
                    }
                },
                new Dictionary<string, object>
                {
                    { "type", "function" },
                    { "function", new Dictionary<string, object>
                        {
                            { "name", "web_search" },
                            { "description", "Search the web for current information, news, documentation, or any topic. Use this when the user asks about recent events, current data, or anything not in the database." },
                            { "parameters", new Dictionary<string, object>
                                {
                                    { "type", "object" },
                                    { "properties", new Dictionary<string, object>
                                        {
                                            { "query", new { type = "string", description = "The search query to look up on the web." } }
                                        }
                                    },
                                    { "required", new[] { "query" } }
                                }
                            }
                        }
                    }
                },
                new Dictionary<string, object>
                {
                    { "type", "function" },
                    { "function", new Dictionary<string, object>
                        {
                            { "name", "text_edit" },
                            { "description", "Edit or improve a piece of text. Use this to fix grammar, rewrite content, summarize, translate, or format text." },
                            { "parameters", new Dictionary<string, object>
                                {
                                    { "type", "object" },
                                    { "properties", new Dictionary<string, object>
                                        {
                                            { "original_text", new { type = "string", description = "The original text that needs to be edited or improved." } },
                                            { "instruction", new { type = "string", description = "What to do with the text. Example: fix grammar, summarize, translate to French, make it formal." } }
                                        }
                                    },
                                    { "required", new[] { "original_text", "instruction" } }
                                }
                            }
                        }
                    }
                }
            };
        }

        [HttpGet("")]
        public IActionResult Index()
        {
            return View("~/Views/Agent/Tools.cshtml");
        }

        [HttpPost("chat")]
        public async Task<IActionResult> Chat([FromForm] string message)
        {
            if (string.IsNullOrEmpty(message) || message.Length > 2000) return BadRequest("Message required (max 2000 chars).");
            if (string.IsNullOrEmpty(_apiKey)) return StatusCode(500, new { status = "error", reply = "GROQ_API_KEY is not set." });

            var messages = new List<Dictionary<string, object>>
            {
                new() { { "role", "system" }, { "content", "You are a helpful ASP.NET Core assistant with access to tools. Always use the available tools when the user asks for data, searches, or any task a tool can handle. After getting tool results, give a clear and helpful final answer." } },
                new() { { "role", "user" }, { "content", message } }
            };

            var toolsUsed = new List<object>();
            int totalInput = 0, totalOutput = 0;
            int maxIter = 10, iteration = 0;

            while (iteration < maxIter)
            {
                iteration++;
                var result = await CallGroqWithToolsAsync(messages, GetToolDefinitions());

                if ((string)result["status"]! != "success")
                {
                    return StatusCode(500, new { status = "error", reply = result["reply"] });
                }

                var responseData = (JsonDocument)result["data"]!;
                var choice = responseData.RootElement.GetProperty("choices")[0];
                var finishReason = choice.GetProperty("finish_reason").GetString() ?? "stop";
                var messageData = choice.GetProperty("message");

                totalInput += responseData.RootElement.GetProperty("usage").GetProperty("prompt_tokens").GetInt32();
                totalOutput += responseData.RootElement.GetProperty("usage").GetProperty("completion_tokens").GetInt32();

                if (finishReason == "tool_calls" && messageData.TryGetProperty("tool_calls", out var toolCallsElement))
                {
                    var assistantMessage = new Dictionary<string, object>
                    {
                        { "role", "assistant" },
                        { "content", messageData.TryGetProperty("content", out var c) && c.ValueKind != JsonValueKind.Null ? c.GetString()! : null! },
                        { "tool_calls", JsonSerializer.Deserialize<List<object>>(toolCallsElement.GetRawText())! }
                    };
                    messages.Add(assistantMessage);

                    foreach (var toolCall in toolCallsElement.EnumerateArray())
                    {
                        var toolName = toolCall.GetProperty("function").GetProperty("name").GetString()!;
                        var toolArgsStr = toolCall.GetProperty("function").GetProperty("arguments").GetString()!;
                        var toolInput = JsonSerializer.Deserialize<Dictionary<string, object>>(toolArgsStr) ?? new Dictionary<string, object>();
                        var toolCallId = toolCall.GetProperty("id").GetString()!;

                        toolsUsed.Add(new { tool = toolName, input = toolInput });

                        var toolResult = await ExecuteToolAsync(toolName, toolInput);

                        messages.Add(new Dictionary<string, object>
                        {
                            { "role", "tool" },
                            { "tool_call_id", toolCallId },
                            { "content", JsonSerializer.Serialize(toolResult) }
                        });
                    }

                    continue;
                }

                var finalReply = messageData.TryGetProperty("content", out var finalC) && finalC.ValueKind != JsonValueKind.Null ? finalC.GetString() : "No response received.";

                return Json(new
                {
                    status = "success",
                    reply = finalReply,
                    tools_used = toolsUsed,
                    iterations = iteration,
                    model_used = result["model_used"],
                    usage = new { input_tokens = totalInput, output_tokens = totalOutput }
                });
            }

            return StatusCode(500, new { status = "error", reply = "Tool loop exceeded maximum iterations." });
        }

        [HttpPost("chat-with-tool-choice")]
        public async Task<IActionResult> ChatWithToolChoice([FromForm] string message, [FromForm] string tool_choice = "auto", [FromForm] string? tool_name = null)
        {
            if (string.IsNullOrEmpty(message) || message.Length > 2000) return BadRequest("Message required.");
            if (string.IsNullOrEmpty(_apiKey)) return StatusCode(500, new { status = "error", reply = "GROQ_API_KEY is not set." });

            object toolChoicePayload = tool_choice switch
            {
                "any" => "required",
                "specific" => new { type = "function", function = new { name = tool_name } },
                _ => "auto"
            };

            string lastError = "";
            var client = _httpClientFactory.CreateClient();

            foreach (var model in _groqModels)
            {
                try
                {
                    var payload = new Dictionary<string, object>
                    {
                        { "model", model },
                        { "max_tokens", 1024 },
                        { "tools", GetToolDefinitions() },
                        { "messages", new[]
                            {
                                new { role = "system", content = "You are a helpful assistant." },
                                new { role = "user", content = message }
                            }
                        }
                    };

                    if (tool_choice != "auto") payload["tool_choice"] = toolChoicePayload;

                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    var req = new HttpRequestMessage(HttpMethod.Post, "https://api.groq.com/openai/v1/chat/completions");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                    req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                    var response = await client.SendAsync(req, cts.Token);

                    if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
                    {
                        lastError = $"Model {model} rate limited";
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        var body = await response.Content.ReadAsStringAsync();
                        if (body.Contains("model_decommissioned"))
                        {
                            lastError = $"Model {model} decommissioned";
                            continue;
                        }
                        lastError = $"Model {model}: {body}";
                        continue;
                    }

                    var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    var choice = data.RootElement.GetProperty("choices")[0];

                    return Json(new
                    {
                        status = "success",
                        stop_reason = choice.GetProperty("finish_reason").GetString(),
                        content = choice.GetProperty("message").TryGetProperty("content", out var c) && c.ValueKind != JsonValueKind.Null ? c.GetString() : "",
                        tool_calls = choice.GetProperty("message").TryGetProperty("tool_calls", out var tc) ? JsonSerializer.Deserialize<List<object>>(tc.GetRawText()) : new List<object>(),
                        tool_choice = toolChoicePayload,
                        model_used = model,
                        usage = JsonSerializer.Deserialize<object>(data.RootElement.GetProperty("usage").GetRawText())
                    });
                }
                catch (Exception e)
                {
                    lastError = e.Message;
                }
            }

            return StatusCode(500, new { status = "error", reply = $"All Groq models failed. Last error: {lastError}" });
        }

        [HttpGet("tools")]
        public IActionResult GetTools()
        {
            var defs = GetToolDefinitions();
            var tools = defs.Select(t =>
            {
                var function = (Dictionary<string, object>)t["function"];
                var parameters = (Dictionary<string, object>)function["parameters"];
                var properties = (Dictionary<string, object>)parameters["properties"];
                
                return new
                {
                    name = function["name"],
                    description = function["description"],
                    parameters = properties.Keys,
                    required = parameters.ContainsKey("required") ? parameters["required"] : new string[0]
                };
            }).ToList();

            return Json(new { status = "success", count = tools.Count, tools = tools });
        }

        private async Task<Dictionary<string, object>> CallGroqWithToolsAsync(List<Dictionary<string, object>> messages, List<Dictionary<string, object>> tools)
        {
            string lastError = "";
            var client = _httpClientFactory.CreateClient();

            foreach (var model in _groqModels)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    var req = new HttpRequestMessage(HttpMethod.Post, "https://api.groq.com/openai/v1/chat/completions");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                    
                    var payload = new
                    {
                        model = model,
                        messages = messages,
                        tools = tools,
                        tool_choice = "auto",
                        temperature = 0.3,
                        max_tokens = 2048
                    };

                    req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                    var response = await client.SendAsync(req, cts.Token);

                    if ((int)response.StatusCode == 429)
                    {
                        _logger.LogWarning($"ToolController: [{model}] rate limited, trying next.");
                        lastError = $"Model {model} rate limited";
                        continue;
                    }

                    if ((int)response.StatusCode >= 500)
                    {
                        lastError = $"Model {model} server error";
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        var body = await response.Content.ReadAsStringAsync();
                        if (body.Contains("model_decommissioned"))
                        {
                            _logger.LogWarning($"ToolController: [{model}] decommissioned, trying next.");
                            lastError = $"Model {model} decommissioned";
                            continue;
                        }
                        _logger.LogError($"ToolController [{model}]: {body}");
                        lastError = body;
                        continue;
                    }

                    return new Dictionary<string, object>
                    {
                        { "status", "success" },
                        { "data", JsonDocument.Parse(await response.Content.ReadAsStringAsync()) },
                        { "model_used", model }
                    };
                }
                catch (Exception e)
                {
                    _logger.LogError($"ToolController [{model}] Exception: {e.Message}");
                    lastError = e.Message;
                }
            }

            return new Dictionary<string, object> { { "status", "error" }, { "reply", $"All Groq models failed. Last error: {lastError}" } };
        }

        private async Task<object> ExecuteToolAsync(string toolName, Dictionary<string, object> input)
        {
            return toolName switch
            {
                "get_user" => await ToolGetUserAsync(input),
                "search_posts" => await ToolSearchPostsAsync(input),
                "get_database_stats" => await ToolGetDatabaseStatsAsync(input),
                "web_search" => await ToolWebSearchAsync(input),
                "text_edit" => ToolTextEdit(input),
                _ => new { error = $"Unknown tool: {toolName}" }
            };
        }

        private async Task<object> ToolGetUserAsync(Dictionary<string, object> input)
        {
            if (!input.TryGetValue("user_id", out var userIdObj)) return new { error = "user_id is required." };
            
            int userId = userIdObj is JsonElement je && je.ValueKind == JsonValueKind.Number ? je.GetInt32() : Convert.ToInt32(userIdObj.ToString());

            try
            {
                using var conn = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
                await conn.OpenAsync();

                var cmd = new SqlCommand("SELECT id, name, email, created_at FROM users WHERE id = @id", conn);
                cmd.Parameters.AddWithValue("@id", userId);
                
                using var reader = await cmd.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    return new
                    {
                        id = reader.GetInt32(0),
                        name = reader.GetString(1),
                        email = reader.GetString(2),
                        created_at = reader.GetDateTime(3)
                    };
                }
                
                return new { error = $"No user found with ID {userId}." };
            }
            catch (Exception e)
            {
                _logger.LogError($"toolGetUser: {e.Message}");
                return new { error = $"Database error: {e.Message}" };
            }
        }

        private async Task<object> ToolSearchPostsAsync(Dictionary<string, object> input)
        {
            if (!input.TryGetValue("keyword", out var keywordObj) || string.IsNullOrWhiteSpace(keywordObj.ToString())) return new { error = "keyword is required." };
            string keyword = keywordObj.ToString()!;
            
            int limit = 5;
            if (input.TryGetValue("limit", out var limitObj))
            {
                limit = limitObj is JsonElement je && je.ValueKind == JsonValueKind.Number ? je.GetInt32() : Convert.ToInt32(limitObj.ToString());
            }

            try
            {
                using var conn = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
                await conn.OpenAsync();

                var checkCmd = new SqlCommand("SELECT OBJECT_ID('posts')", conn);
                if (await checkCmd.ExecuteScalarAsync() is DBNull) return new { error = "Posts table does not exist." };

                var cmd = new SqlCommand("SELECT TOP(@limit) id, title, status, created_at FROM posts WHERE title LIKE @k OR content LIKE @k", conn);
                cmd.Parameters.AddWithValue("@limit", limit);
                cmd.Parameters.AddWithValue("@k", $"%{keyword}%");

                using var reader = await cmd.ExecuteReaderAsync();
                var posts = new List<object>();

                while (await reader.ReadAsync())
                {
                    posts.Add(new
                    {
                        id = reader.GetInt32(0),
                        title = reader.GetString(1),
                        status = reader.GetString(2),
                        created_at = reader.GetDateTime(3)
                    });
                }

                if (posts.Count == 0) return new { message = $"No posts found matching '{keyword}'.", results = posts };
                return new { keyword = keyword, count = posts.Count, results = posts };
            }
            catch (Exception e)
            {
                _logger.LogError($"toolSearchPosts: {e.Message}");
                return new { error = $"Database error: {e.Message}" };
            }
        }

        private async Task<object> ToolGetDatabaseStatsAsync(Dictionary<string, object> input)
        {
            if (!input.TryGetValue("table", out var tableObj) || string.IsNullOrWhiteSpace(tableObj.ToString())) return new { error = "table is required." };
            string table = tableObj.ToString()!;

            if (table != "users" && table != "posts") return new { error = $"Table '{table}' is not allowed. Use: users or posts." };

            try
            {
                using var conn = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
                await conn.OpenAsync();

                var checkCmd = new SqlCommand($"SELECT OBJECT_ID('{table}')", conn);
                if (await checkCmd.ExecuteScalarAsync() is DBNull) return new { error = $"Table '{table}' does not exist." };

                var totalCmd = new SqlCommand($"SELECT COUNT(*) FROM {table}", conn);
                int total = (int)await totalCmd.ExecuteScalarAsync()!;

                var recentCmd = new SqlCommand($"SELECT COUNT(*) FROM {table} WHERE created_at >= @date", conn);
                recentCmd.Parameters.AddWithValue("@date", DateTime.UtcNow.AddDays(-7));
                int recent = (int)await recentCmd.ExecuteScalarAsync()!;

                return new { table = table, total_records = total, added_last_7_days = recent };
            }
            catch (Exception e)
            {
                _logger.LogError($"toolGetDatabaseStats: {e.Message}");
                return new { error = $"Database error: {e.Message}" };
            }
        }

        private async Task<object> ToolWebSearchAsync(Dictionary<string, object> input)
        {
            if (!input.TryGetValue("query", out var queryObj) || string.IsNullOrWhiteSpace(queryObj.ToString())) return new { error = "query is required." };
            string query = queryObj.ToString()!.Trim();

            var client = _httpClientFactory.CreateClient();

            if (!string.IsNullOrEmpty(_serperApiKey))
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var req = new HttpRequestMessage(HttpMethod.Post, "https://google.serper.dev/search");
                    req.Headers.Add("X-API-KEY", _serperApiKey);
                    req.Content = new StringContent(JsonSerializer.Serialize(new { q = query, num = 5 }), Encoding.UTF8, "application/json");

                    var response = await client.SendAsync(req, cts.Token);
                    if (response.IsSuccessStatusCode)
                    {
                        var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                        var results = new List<object>();

                        if (data.RootElement.TryGetProperty("answerBox", out var answerBox))
                        {
                            if (answerBox.TryGetProperty("answer", out var answer))
                            {
                                results.Add(new
                                {
                                    title = answerBox.TryGetProperty("title", out var t) ? t.GetString() : "Answer",
                                    text = answer.GetString(),
                                    source = "Google Answer Box",
                                    url = ""
                                });
                            }
                        }

                        if (data.RootElement.TryGetProperty("organic", out var organic))
                        {
                            foreach (var item in organic.EnumerateArray())
                            {
                                results.Add(new
                                {
                                    title = item.TryGetProperty("title", out var t) ? t.GetString() : "",
                                    text = item.TryGetProperty("snippet", out var s) ? s.GetString() : "",
                                    source = item.TryGetProperty("source", out var src) ? src.GetString() : (item.TryGetProperty("link", out var l) ? new Uri(l.GetString()!).Host : ""),
                                    url = item.TryGetProperty("link", out var link) ? link.GetString() : ""
                                });
                                if (results.Count >= 4) break;
                            }
                        }

                        if (results.Count > 0) return new { query = query, count = results.Count, source = "serper", results = results };
                    }
                }
                catch (Exception e)
                {
                    _logger.LogWarning($"Serper API failed: {e.Message}");
                }
            }

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                var response = await client.GetAsync($"https://api.duckduckgo.com/?q={Uri.EscapeDataString(query)}&format=json&no_html=1&skip_disambig=1", cts.Token);
                
                if (response.IsSuccessStatusCode)
                {
                    var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    var results = new List<object>();

                    if (data.RootElement.TryGetProperty("AbstractText", out var absText) && !string.IsNullOrEmpty(absText.GetString()))
                    {
                        results.Add(new
                        {
                            title = data.RootElement.TryGetProperty("Heading", out var h) ? h.GetString() : query,
                            text = absText.GetString(),
                            source = data.RootElement.TryGetProperty("AbstractSource", out var absSrc) ? absSrc.GetString() : "DuckDuckGo",
                            url = data.RootElement.TryGetProperty("AbstractURL", out var absUrl) ? absUrl.GetString() : ""
                        });
                    }

                    if (data.RootElement.TryGetProperty("RelatedTopics", out var related))
                    {
                        foreach (var topic in related.EnumerateArray())
                        {
                            if (topic.TryGetProperty("Text", out var text) && !string.IsNullOrEmpty(text.GetString()))
                            {
                                results.Add(new
                                {
                                    title = text.GetString(),
                                    url = topic.TryGetProperty("FirstURL", out var url) ? url.GetString() : "",
                                    source = "DuckDuckGo Related"
                                });
                            }
                            if (results.Count >= 4) break;
                        }
                    }

                    if (results.Count > 0) return new { query = query, count = results.Count, source = "duckduckgo", results = results };
                }
            }
            catch (Exception e)
            {
                _logger.LogWarning($"DuckDuckGo fallback failed: {e.Message}");
            }

            return new { query = query, message = "No results found. Both Serper and DuckDuckGo returned empty.", results = new List<object>() };
        }

        private object ToolTextEdit(Dictionary<string, object> input)
        {
            if (!input.TryGetValue("original_text", out var origObj) || string.IsNullOrWhiteSpace(origObj.ToString())) return new { error = "original_text is required." };
            if (!input.TryGetValue("instruction", out var instObj) || string.IsNullOrWhiteSpace(instObj.ToString())) return new { error = "instruction is required." };

            string originalText = origObj.ToString()!.Trim();
            string instruction = instObj.ToString()!.Trim();

            return new
            {
                original_text = originalText,
                instruction = instruction,
                status = "Text received. Apply the instruction in your final response.",
                word_count = originalText.Split(new[] { ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries).Length,
                char_count = originalText.Length
            };
        }
    }
}
