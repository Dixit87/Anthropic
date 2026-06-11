using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Anthropic.Services;
using System.Net.Http;

namespace Anthropic.Controllers
{
    [Route("agent/assistant")]
    public class AgentController : Controller
    {
        private readonly GeminiService _geminiService;
        private readonly HttpClient _httpClient;

        private readonly string _systemPrompt = @"You are a highly skilled and helpful Smart C# .NET Assistant.
You help developers write code, debug issues, and design databases.

RULES:
1. Be clear and direct — never give vague answers.
2. Be specific — always mention file paths for code.
3. Always use proper code formatting with indentation.
4. For .NET issues, always mention the dotnet CLI command if applicable (e.g., dotnet run, dotnet build).

Always structure your response clearly:
- Start with a direct answer
- Show code with proper formatting if needed
- Mention file path if applicable
- Mention dotnet command if applicable";

        public AgentController(GeminiService geminiService)
        {
            _geminiService = geminiService;
            _httpClient = new HttpClient();
        }

        // 1. Display Chat Page
        [HttpGet("")]
        public IActionResult Index()
        {
            return View("~/Views/Agent/Assistant.cshtml");
        }

        // 2. Clear Chat History
        [HttpPost("clear")]
        public IActionResult ClearHistory()
        {
            HttpContext.Session.Remove("chat_history");
            return Json(new { status = "success", message = "Chat history cleared." });
        }

        // 3. Main Chat (Multi-turn + Web Search Option + Structured JSON Option)
        [HttpPost("chat")]
        public async Task<IActionResult> Chat([FromBody] ChatRequest request)
        {
            if (string.IsNullOrEmpty(request.Message))
            {
                return Json(new { status = "error", reply = "Message is required." });
            }

            // Session से चैट हिस्ट्री लोड करें
            var historyJson = HttpContext.Session.GetString("chat_history");
            var history = string.IsNullOrEmpty(historyJson)
                ? new List<dynamic>()
                : JsonSerializer.Deserialize<List<dynamic>>(historyJson);

            string finalMessage = request.Message;

            // ── Web Search Option ──
            if (request.WebSearch)
            {
                string webContext = await FetchWebSearchContextAsync(request.Message);
                if (!string.IsNullOrEmpty(webContext))
                {
                    finalMessage = $"WEB SEARCH RESULTS for \"{request.Message}\":\n\n{webContext}\n\n---\n\nUser question: {request.Message}\n\nPlease answer based on the search results above.";
                }
            }

            // ── Structured JSON Mode ──
            if (request.Structured)
            {
                finalMessage += "\n\nIMPORTANT: Respond ONLY in valid JSON format:\n{\n  \"answer\": \"main answer\",\n  \"code\": \"code snippet or null\",\n  \"file_path\": \"file path or null\",\n  \"command\": \"dotnet command or null\"\n}";
            }

            // Gemini सर्विस कॉल करें
            string reply = await _geminiService.ChatAsync(_systemPrompt, finalMessage, history, request.Temperature);

            // वापस क्लीन मैसेज हिस्ट्री में सेव करें (बिना वेब सर्च कचरे के)
            history.Add(new { role = "user", content = request.Message });
            history.Add(new { role = "model", content = reply }); // Gemini में assistant को model बोलते हैं

            // केवल लास्ट 20 मैसेज रखें
            if (history.Count > 20) history = history.GetRange(history.Count - 20, 20);

            HttpContext.Session.SetString("chat_history", JsonSerializer.Serialize(history));

            return Json(new { status = "success", reply = reply, model_used = "gemini-1.5-flash", web_search = request.WebSearch });
        }

        // 4. Image Analysis (Vision)
        [HttpPost("analyze-image")]
        public async Task<IActionResult> AnalyzeImage(IFormFile image, [FromForm] string message)
        {
            if (image == null || image.Length == 0) return Json(new { status = "error", reply = "No image uploaded." });

            string prompt = string.IsNullOrEmpty(message) ? "Please analyze this image." : message;

            // इमेज को Base64 में बदलें
            using var ms = new MemoryStream();
            await image.CopyToAsync(ms);
            string base64Image = Convert.ToBase64String(ms.ToArray());
            string mimeType = image.ContentType;

            string reply = await _geminiService.AnalyzeImageAsync(_systemPrompt, prompt, base64Image, mimeType);

            return Json(new { status = "success", reply = reply, model_used = "gemini-1.5-flash" });
        }

        // ── DUCKDUCKGO WEB SEARCH HELPER ──
        private async Task<string> FetchWebSearchContextAsync(string query)
        {
            try
            {
                string url = $"https://api.duckduckgo.com/?q={Uri.EscapeDataString(query)}&format=json&no_html=1&skip_disambig=1";

                // DuckDuckGo कई बार बिना User-Agent के रिक्वेस्ट ब्लॉक कर देता है
                _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (.NET Core Bot)");

                string response = await _httpClient.GetStringAsync(url);
                using JsonDocument doc = JsonDocument.Parse(response);
                var root = doc.RootElement;

                List<string> results = new List<string>();
                if (root.TryGetProperty("AbstractText", out var abstractText) && !string.IsNullOrEmpty(abstractText.GetString()))
                {
                    results.Add(abstractText.GetString());
                }

                return string.Join("\n\n", results);
            }
            catch
            {
                return ""; // सर्च फेल होने पर खाली छोड़ दें
            }
        }
    }

    // Request Models for Parameter Binding
    public class ChatRequest
    {
        public string Message { get; set; }
        public double Temperature { get; set; } = 0.7;
        public bool Structured { get; set; }
        public bool WebSearch { get; set; }
    }
}