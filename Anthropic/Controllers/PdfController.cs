using Microsoft.AspNetCore.Mvc;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using System.IO.Compression;
using System.Net.Http.Headers;

namespace Anthropic.Controllers
{
    [Route("pdf")]
    public class PdfController : Controller
    {
        private readonly string[] _groqModels = {
            "llama-3.3-70b-versatile",
            "llama-3.1-8b-instant",
            "gemma2-9b-it",
            "mixtral-8x7b-32768"
        };

        private readonly string[] _visionModels = {
            "meta-llama/llama-4-scout-17b-16e-instruct",
            "meta-llama/llama-4-maverick-17b-128e-instruct"
        };

        private readonly int _maxFileSizeMb = 32;

        private readonly string[] _textExtensions = {
            "txt", "php", "js", "ts", "jsx", "tsx",
            "css", "html", "htm", "xml", "json",
            "yaml", "yml", "env", "md", "sql",
            "py", "java", "cpp", "c", "h", "cs",
            "go", "rb", "rs", "swift", "kt",
            "sh", "bash", "bat", "log", "ini",
            "conf", "config", "toml", "csv", "tsv"
        };

        private readonly string[] _imageExtensions = {
            "jpg", "jpeg", "png", "gif", "webp",
            "bmp", "svg", "tiff", "tif", "ico",
            "heic", "heif", "avif"
        };

        private readonly string[] _documentExtensions = {
            "pdf", "docx", "doc", "pptx", "ppt",
            "xlsx", "xls"
        };

        private readonly string[] _archiveExtensions = {
            "zip", "rar", "tar", "gz", "bz2", "7z"
        };

        private readonly string _apiKey;
        private readonly HttpClient _httpClient;
        private readonly ILogger<PdfController> _logger;

        public PdfController(IConfiguration configuration, IHttpClientFactory httpClientFactory, ILogger<PdfController> logger)
        {
            _apiKey = configuration["Anthropic:ApiKey"] ?? configuration["Groq:ApiKey"] ?? string.Empty;
            _httpClient = httpClientFactory.CreateClient();
            _logger = logger;
        }

        [HttpGet("")]
        public IActionResult Index()
        {
            return View("~/Views/Agent/Pdf.cshtml");
        }

        [HttpPost("analyze")]
        public async Task<IActionResult> Analyze(IFormFile? pdf, [FromForm] string? message)
        {
            if (pdf == null || pdf.Length == 0) return BadRequest("PDF file is required.");
            if (pdf.Length > _maxFileSizeMb * 1024 * 1024) return BadRequest($"File exceeds maximum size of {_maxFileSizeMb}MB.");

            message ??= "Please analyze this file and provide a detailed summary of its contents, key points, and important information.";

            if (string.IsNullOrEmpty(_apiKey)) return StatusCode(500, new { status = "error", reply = "GROQ_API_KEY is not set." });

            var fileName = pdf.FileName;
            var extension = Path.GetExtension(fileName).TrimStart('.').ToLower();
            var sizeMb = Math.Round((double)pdf.Length / (1024 * 1024), 2);

            try
            {
                if (_imageExtensions.Contains(extension))
                {
                    return await AnalyzeImageFile(pdf, message, fileName, sizeMb);
                }

                var extractedText = await ExtractTextAsync(pdf, extension);

                if (string.IsNullOrWhiteSpace(extractedText))
                {
                    return StatusCode(422, new { status = "error", reply = $"Could not extract text from '{fileName}'. File may be empty, corrupted, or password-protected." });
                }

                var maxChars = 12000;
                var trimmed = extractedText.Length > maxChars;
                if (trimmed) extractedText = extractedText.Substring(0, maxChars);

                var prompt = $"File name: {fileName}\nFile type: {extension}\nFile size: {sizeMb}MB\n\nFile content:\n```\n{extractedText}\n```";
                if (trimmed) prompt += $"\n\n[Note: Content was trimmed to first {maxChars} characters due to size limit]";
                prompt += $"\n\nUser request: {message}";

                return await CallGroqAsync(prompt, fileName, extension, sizeMb);
            }
            catch (Exception e)
            {
                _logger.LogError($"PdfController Analyze exception: {e.Message}");
                return StatusCode(500, new { status = "error", reply = $"Error processing file: {e.Message}" });
            }
        }

        [HttpPost("chat")]
        public async Task<IActionResult> Chat([FromForm] string message, IFormFile? pdf)
        {
            if (string.IsNullOrEmpty(message)) return BadRequest("Message is required.");
            if (pdf != null && pdf.Length > _maxFileSizeMb * 1024 * 1024) return BadRequest($"File exceeds maximum size of {_maxFileSizeMb}MB.");

            if (string.IsNullOrEmpty(_apiKey)) return StatusCode(500, new { status = "error", reply = "GROQ_API_KEY is not set." });

            string fileName = "";
            string extractedText = "";
            string extension = "";

            if (pdf != null)
            {
                fileName = pdf.FileName;
                extension = Path.GetExtension(fileName).TrimStart('.').ToLower();
                extractedText = await ExtractTextAsync(pdf, extension);

                if (string.IsNullOrWhiteSpace(extractedText))
                    return StatusCode(422, new { status = "error", reply = $"Could not extract text from '{fileName}'." });

                if (extractedText.Length > 10000)
                    extractedText = extractedText.Substring(0, 10000) + "\n\n[Trimmed due to size...]";

                HttpContext.Session.SetString("doc_text", extractedText);
                HttpContext.Session.SetString("doc_filename", fileName);
                HttpContext.Session.SetString("doc_extension", extension);
                HttpContext.Session.Remove("doc_chat_history");
            }
            else
            {
                extractedText = HttpContext.Session.GetString("doc_text") ?? "";
                fileName = HttpContext.Session.GetString("doc_filename") ?? "";

                if (string.IsNullOrEmpty(extractedText))
                    return StatusCode(422, new { status = "error", reply = "No file found in session. Please upload a file first." });
            }

            var historyStr = HttpContext.Session.GetString("doc_chat_history");
            var history = string.IsNullOrEmpty(historyStr) ? new List<Dictionary<string, string>>() : JsonSerializer.Deserialize<List<Dictionary<string, string>>>(historyStr)!;

            var systemContext = HttpContext.Session.GetString("doc_system_context");
            if (string.IsNullOrEmpty(systemContext) || history.Count == 0)
            {
                systemContext = $"You are analyzing the following file: {fileName}\n\nFile content:\n```\n{extractedText}\n```\n\nAnswer all questions based on this file content only.";
                HttpContext.Session.SetString("doc_system_context", systemContext);
            }

            history.Add(new Dictionary<string, string> { { "role", "user" }, { "content", message } });

            var messages = new List<Dictionary<string, string>> { new Dictionary<string, string> { { "role", "system" }, { "content", systemContext } } };
            messages.AddRange(history);

            string lastError = "";

            foreach (var model in _groqModels)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    var req = new HttpRequestMessage(HttpMethod.Post, "https://api.groq.com/openai/v1/chat/completions");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                    req.Content = new StringContent(JsonSerializer.Serialize(new { model = model, messages = messages, temperature = 0.3, max_tokens = 1024 }), Encoding.UTF8, "application/json");

                    var response = await _httpClient.SendAsync(req, cts.Token);
                    var responseBody = await response.Content.ReadAsStringAsync();

                    if ((int)response.StatusCode == 429)
                    {
                        await Task.Delay(2000);
                        lastError = $"Model {model} temporarily rate limited";
                        continue;
                    }

                    if (responseBody.Contains("decommissioned"))
                    {
                        _logger.LogWarning($"Skipping removed model {model}");
                        continue;
                    }

                    if ((int)response.StatusCode >= 500)
                    {
                        await Task.Delay(1000);
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        lastError = $"Model {model} error: {responseBody}";
                        continue;
                    }

                    var data = JsonDocument.Parse(responseBody);
                    var reply = data.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "No response.";

                    history.Add(new Dictionary<string, string> { { "role", "assistant" }, { "content", reply } });

                    if (history.Count > 20) history = history.Skip(history.Count - 20).ToList();
                    HttpContext.Session.SetString("doc_chat_history", JsonSerializer.Serialize(history));

                    return Json(new
                    {
                        status = "success",
                        reply = reply,
                        file_name = fileName,
                        model_used = model,
                        history_count = history.Count,
                        usage = new
                        {
                            input_tokens = data.RootElement.GetProperty("usage").GetProperty("prompt_tokens").GetInt32(),
                            output_tokens = data.RootElement.GetProperty("usage").GetProperty("completion_tokens").GetInt32()
                        }
                    });
                }
                catch (Exception e)
                {
                    lastError = e.Message;
                }
            }

            return StatusCode(500, new { status = "error", reply = $"All models rate limited. Please wait and try again. Last error: {lastError}" });
        }

        [HttpPost("extract")]
        public async Task<IActionResult> Extract(IFormFile? pdf, [FromForm] string extract_type, [FromForm] string? custom_fields)
        {
            if (pdf == null || pdf.Length == 0) return BadRequest("PDF file is required.");
            if (string.IsNullOrEmpty(extract_type)) return BadRequest("extract_type is required.");
            if (string.IsNullOrEmpty(_apiKey)) return StatusCode(500, new { status = "error", reply = "GROQ_API_KEY is not set." });

            var fileName = pdf.FileName;
            var extension = Path.GetExtension(fileName).TrimStart('.').ToLower();
            var extractedText = await ExtractTextAsync(pdf, extension);

            if (string.IsNullOrWhiteSpace(extractedText))
                return StatusCode(422, new { status = "error", reply = $"Could not extract text from '{fileName}'." });

            if (extractedText.Length > 10000) extractedText = extractedText.Substring(0, 10000);

            var extractPrompt = BuildExtractionPrompt(extract_type, custom_fields);
            var prompt = $"File: {fileName}\n\nContent:\n```\n{extractedText}\n```\n\n{extractPrompt}";

            string lastError = "";

            foreach (var model in _groqModels)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    var req = new HttpRequestMessage(HttpMethod.Post, "https://api.groq.com/openai/v1/chat/completions");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                    
                    var messages = new[]
                    {
                        new { role = "system", content = "You are a precise data extraction assistant. Return ONLY valid JSON. No explanation, no markdown, no backticks." },
                        new { role = "user", content = prompt }
                    };

                    req.Content = new StringContent(JsonSerializer.Serialize(new { model = model, messages = messages, temperature = 0.1, max_tokens = 2048 }), Encoding.UTF8, "application/json");
                    var response = await _httpClient.SendAsync(req, cts.Token);

                    if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
                    {
                        lastError = $"Model {model} rate limited";
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        lastError = await response.Content.ReadAsStringAsync();
                        continue;
                    }

                    var responseBody = await response.Content.ReadAsStringAsync();
                    var data = JsonDocument.Parse(responseBody);
                    var rawText = data.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "{}";
                    
                    var cleaned = System.Text.RegularExpressions.Regex.Replace(rawText, @"^```json\s*|\s*```$", "").Trim();
                    object parsed = cleaned;
                    bool isParsed = false;
                    try { parsed = JsonSerializer.Deserialize<object>(cleaned)!; isParsed = true; } catch { }

                    return Json(new
                    {
                        status = "success",
                        extract_type = extract_type,
                        file_name = fileName,
                        data = parsed,
                        parsed = isParsed,
                        model_used = model,
                        usage = new
                        {
                            input_tokens = data.RootElement.GetProperty("usage").GetProperty("prompt_tokens").GetInt32(),
                            output_tokens = data.RootElement.GetProperty("usage").GetProperty("completion_tokens").GetInt32()
                        }
                    });
                }
                catch (Exception e)
                {
                    lastError = e.Message;
                }
            }

            return StatusCode(500, new { status = "error", reply = $"All models failed. Last error: {lastError}" });
        }

        [HttpPost("analyze-with-citations")]
        public async Task<IActionResult> AnalyzeWithCitations(IFormFile? pdf, [FromForm] string message)
        {
            if (pdf == null || string.IsNullOrEmpty(message)) return BadRequest("pdf and message are required.");
            var fileName = pdf.FileName;
            var extension = Path.GetExtension(fileName).TrimStart('.').ToLower();
            var extractedText = await ExtractTextAsync(pdf, extension);

            if (string.IsNullOrWhiteSpace(extractedText)) return StatusCode(422, new { status = "error", reply = $"Could not extract text from '{fileName}'." });
            if (extractedText.Length > 10000) extractedText = extractedText.Substring(0, 10000);

            var prompt = $"File: {fileName}\n\nContent:\n```\n{extractedText}\n```\n\nAnswer the following question and cite the specific paragraph/section from the file that supports your answer. Format citations as [Source: paragraph X / section Y].\n\nQuestion: {message}";
            return await CallGroqAsync(prompt, fileName, extension, Math.Round((double)pdf.Length / (1024 * 1024), 2));
        }

        [HttpPost("summarize")]
        public async Task<IActionResult> Summarize(IFormFile? pdf)
        {
            if (pdf == null) return BadRequest("pdf is required.");
            var fileName = pdf.FileName;
            var extension = Path.GetExtension(fileName).TrimStart('.').ToLower();
            var sizeMb = Math.Round((double)pdf.Length / (1024 * 1024), 2);

            if (_imageExtensions.Contains(extension))
            {
                return await AnalyzeImageFile(pdf, "Please provide a detailed summary of this image including all visible text, objects, people, and context.", fileName, sizeMb);
            }

            var extractedText = await ExtractTextAsync(pdf, extension);
            if (string.IsNullOrWhiteSpace(extractedText)) return StatusCode(422, new { status = "error", reply = $"Could not extract text from '{fileName}'." });
            if (extractedText.Length > 12000) extractedText = extractedText.Substring(0, 12000);

            var prompt = $"File: {fileName}\n\nContent:\n```\n{extractedText}\n```\n\nPlease provide a comprehensive summary of this document. Include: main topic, key points, important details, and conclusion.";
            return await CallGroqAsync(prompt, fileName, extension, sizeMb);
        }

        [HttpPost("question-answering")]
        public async Task<IActionResult> QuestionAnswering(IFormFile? pdf, [FromForm] string question)
        {
            if (pdf == null || string.IsNullOrEmpty(question)) return BadRequest("pdf and question are required.");
            var fileName = pdf.FileName;
            var extension = Path.GetExtension(fileName).TrimStart('.').ToLower();
            var extractedText = await ExtractTextAsync(pdf, extension);

            if (string.IsNullOrWhiteSpace(extractedText)) return StatusCode(422, new { status = "error", reply = $"Could not extract text from '{fileName}'." });
            if (extractedText.Length > 12000) extractedText = extractedText.Substring(0, 12000);

            var prompt = $"File: {fileName}\n\nContent:\n```\n{extractedText}\n```\n\nBased ONLY on the above document content, answer this question accurately and concisely:\n\nQuestion: {question}\n\nIf the answer is not in the document, say so clearly.";
            return await CallGroqAsync(prompt, fileName, extension, Math.Round((double)pdf.Length / (1024 * 1024), 2));
        }

        [HttpPost("code-review")]
        public async Task<IActionResult> CodeReview(IFormFile? pdf)
        {
            if (pdf == null) return BadRequest("pdf is required.");
            var fileName = pdf.FileName;
            var extension = Path.GetExtension(fileName).TrimStart('.').ToLower();
            var extractedText = await ExtractTextAsync(pdf, extension);

            if (string.IsNullOrWhiteSpace(extractedText)) return StatusCode(422, new { status = "error", reply = $"Could not extract text from '{fileName}'." });
            if (extractedText.Length > 12000) extractedText = extractedText.Substring(0, 12000);

            var prompt = $"Please review the following code file and provide a detailed code review.\n\nFile: {fileName}\n\nCode:\n```\n{extractedText}\n```\n\nReview points to cover:\n1. Code quality and readability\n2. Potential bugs or issues\n3. Security concerns\n4. Performance optimization suggestions\n5. Best practices recommendations\n6. Overall score out of 10";
            return await CallGroqAsync(prompt, fileName, extension, Math.Round((double)pdf.Length / (1024 * 1024), 2));
        }

        [HttpPost("code-explain")]
        public async Task<IActionResult> CodeExplain(IFormFile? pdf)
        {
            if (pdf == null) return BadRequest("pdf is required.");
            var fileName = pdf.FileName;
            var extension = Path.GetExtension(fileName).TrimStart('.').ToLower();
            var extractedText = await ExtractTextAsync(pdf, extension);

            if (string.IsNullOrWhiteSpace(extractedText)) return StatusCode(422, new { status = "error", reply = $"Could not extract text from '{fileName}'." });
            if (extractedText.Length > 12000) extractedText = extractedText.Substring(0, 12000);

            var prompt = $"Please explain the following code in detail. Break it down line by line or section by section.\n\nFile: {fileName}\n\nCode:\n```\n{extractedText}\n```\n\nExplain:\n1. What this code does overall\n2. Each function/class and its purpose\n3. Key variables and data structures\n4. Logic flow and algorithms used\n5. Any complex or tricky parts\n6. How a beginner should read this code";
            return await CallGroqAsync(prompt, fileName, extension, Math.Round((double)pdf.Length / (1024 * 1024), 2));
        }

        [HttpPost("ocr")]
        public async Task<IActionResult> Ocr(IFormFile? pdf)
        {
            if (pdf == null) return BadRequest("pdf is required.");
            var fileName = pdf.FileName;
            var extension = Path.GetExtension(fileName).TrimStart('.').ToLower();
            var sizeMb = Math.Round((double)pdf.Length / (1024 * 1024), 2);

            if (_imageExtensions.Contains(extension))
            {
                return await AnalyzeImageFile(pdf, "Please extract and transcribe ALL text visible in this image. Preserve formatting, layout, and structure as much as possible. Include headers, paragraphs, tables, lists, and any other text elements.", fileName, sizeMb);
            }

            var extractedText = await ExtractTextAsync(pdf, extension);
            if (string.IsNullOrWhiteSpace(extractedText)) return StatusCode(422, new { status = "error", reply = $"Could not extract text from '{fileName}'. File may be image-based or empty." });

            return Json(new { status = "success", file_name = fileName, file_type = extension, text = extractedText, message = "Text extracted successfully." });
        }

        [HttpPost("vision")]
        public async Task<IActionResult> Vision(IFormFile? pdf, [FromForm] string? message)
        {
            if (pdf == null) return BadRequest("pdf is required.");
            message ??= "Describe this image in detail.";
            var fileName = pdf.FileName;
            var extension = Path.GetExtension(fileName).TrimStart('.').ToLower();
            var sizeMb = Math.Round((double)pdf.Length / (1024 * 1024), 2);

            if (!_imageExtensions.Contains(extension)) return StatusCode(422, new { status = "error", reply = $"File '{fileName}' is not an image. Supported formats: " + string.Join(", ", _imageExtensions) });

            return await AnalyzeImageFile(pdf, message, fileName, sizeMb);
        }

        [HttpPost("clear-session")]
        public IActionResult ClearSession()
        {
            HttpContext.Session.Remove("doc_text");
            HttpContext.Session.Remove("doc_filename");
            HttpContext.Session.Remove("doc_extension");
            HttpContext.Session.Remove("doc_chat_history");
            HttpContext.Session.Remove("doc_system_context");
            HttpContext.Session.Remove("pdf_base64");
            HttpContext.Session.Remove("pdf_filename");
            HttpContext.Session.Remove("pdf_chat_history");

            return Json(new { status = "success", message = "Session cleared. You can upload a new file." });
        }

        private async Task<string> ExtractTextAsync(IFormFile file, string extension)
        {
            try
            {
                if (_textExtensions.Contains(extension) || extension == "csv")
                {
                    using var reader = new StreamReader(file.OpenReadStream());
                    return await reader.ReadToEndAsync();
                }

                if (_archiveExtensions.Contains(extension))
                {
                    if (extension == "zip")
                    {
                        var text = new StringBuilder("ZIP contents:\n\n");
                        using var stream = file.OpenReadStream();
                        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
                        int count = 0;
                        foreach (var entry in zip.Entries)
                        {
                            if (count++ > 20) break;
                            text.AppendLine($"- {entry.FullName}");
                            if (_textExtensions.Contains(Path.GetExtension(entry.FullName).TrimStart('.').ToLower()) && entry.Length < 3000)
                            {
                                using var entryStream = entry.Open();
                                using var reader = new StreamReader(entryStream);
                                text.AppendLine("  Content:\n  " + (await reader.ReadToEndAsync()).Substring(0, Math.Min((int)entry.Length, 500)));
                            }
                        }
                        return text.ToString();
                    }
                    return "Archive format requires specific extraction library.";
                }

                // For PDF, Word, Excel, PowerPoint: in C# these require third party libraries like iText, DocumentFormat.OpenXml, etc.
                // We will return a placeholder or attempt raw text read if small, but usually requires packages.
                return "Binary document extraction requires specific libraries (like iText7 for PDF, OpenXML for Word/Excel). Please install them to enable full extraction. Basic text read unavailable.";
            }
            catch (Exception ex)
            {
                return $"Extraction failed: {ex.Message}";
            }
        }

        private async Task<IActionResult> AnalyzeImageFile(IFormFile file, string message, string fileName, double sizeMb)
        {
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms);
            var imageData = Convert.ToBase64String(ms.ToArray());
            var mimeType = file.ContentType;
            string lastError = "";

            foreach (var model in _visionModels)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    var req = new HttpRequestMessage(HttpMethod.Post, "https://api.groq.com/openai/v1/chat/completions");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                    
                    var payload = new
                    {
                        model = model,
                        max_tokens = 2048,
                        messages = new[]
                        {
                            new
                            {
                                role = "user",
                                content = new object[]
                                {
                                    new { type = "image_url", image_url = new { url = $"data:{mimeType};base64,{imageData}" } },
                                    new { type = "text", text = message }
                                }
                            }
                        }
                    };

                    req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                    var response = await _httpClient.SendAsync(req, cts.Token);

                    if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
                    {
                        lastError = $"Vision model {model} rate limited";
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        lastError = await response.Content.ReadAsStringAsync();
                        continue;
                    }

                    var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    var reply = data.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "Could not analyze image.";

                    return Json(new
                    {
                        status = "success",
                        reply = reply,
                        file_name = fileName,
                        file_size = $"{sizeMb} MB",
                        file_type = "image",
                        model_used = model,
                        usage = new
                        {
                            input_tokens = data.RootElement.GetProperty("usage").GetProperty("prompt_tokens").GetInt32(),
                            output_tokens = data.RootElement.GetProperty("usage").GetProperty("completion_tokens").GetInt32()
                        }
                    });
                }
                catch (Exception e)
                {
                    lastError = e.Message;
                }
            }

            return StatusCode(500, new { status = "error", reply = $"All vision models failed. Last error: {lastError}" });
        }

        private async Task<IActionResult> CallGroqAsync(string prompt, string fileName, string extension, double sizeMb)
        {
            string lastError = "";

            foreach (var model in _groqModels)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    var req = new HttpRequestMessage(HttpMethod.Post, "https://api.groq.com/openai/v1/chat/completions");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                    
                    var messages = new[]
                    {
                        new
                        {
                            role = "system",
                            content = "You are an expert file analyst.\n\nAnalyze files of all types including code, documents, spreadsheets, presentations, images and archives.\n\nIMPORTANT:\n- Detect the language used by the user.\n- Always reply in the same language as the user.\n- Preserve technical terms, code, file names and programming syntax.\n- Do not translate code unless explicitly requested.\n- Provide clear, accurate and helpful responses."
                        },
                        new { role = "user", content = prompt }
                    };

                    req.Content = new StringContent(JsonSerializer.Serialize(new { model = model, messages = messages, temperature = 0.3, max_tokens = 2048 }), Encoding.UTF8, "application/json");
                    var response = await _httpClient.SendAsync(req, cts.Token);

                    if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
                    {
                        lastError = $"Model {model} rate limited";
                        _logger.LogWarning($"Groq model {model} rate limited, trying next...");
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        lastError = $"Model {model}: " + await response.Content.ReadAsStringAsync();
                        continue;
                    }

                    var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    var reply = data.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "No response received.";

                    return Json(new
                    {
                        status = "success",
                        reply = reply,
                        file_name = fileName,
                        file_size = $"{sizeMb} MB",
                        file_type = extension,
                        model_used = model,
                        usage = new
                        {
                            input_tokens = data.RootElement.GetProperty("usage").GetProperty("prompt_tokens").GetInt32(),
                            output_tokens = data.RootElement.GetProperty("usage").GetProperty("completion_tokens").GetInt32()
                        }
                    });
                }
                catch (Exception e)
                {
                    lastError = e.Message;
                    _logger.LogWarning($"Groq model {model} exception: {e.Message}");
                }
            }

            return StatusCode(500, new { status = "error", reply = $"All available models failed. Last error: {lastError}" });
        }

        private string BuildExtractionPrompt(string type, string? customFields)
        {
            return type switch
            {
                "summary" => "Extract a structured summary. Return JSON:\n{\n  \"title\": \"document title or topic\",\n  \"main_topic\": \"what this file is about\",\n  \"key_points\": [\"point 1\", \"point 2\", \"point 3\"],\n  \"conclusion\": \"main conclusion or outcome\",\n  \"file_type\": \"detected file type\",\n  \"estimated_size\": \"small/medium/large\"\n}",
                "invoice" => "Extract all invoice details. Return JSON:\n{\n  \"invoice_number\": \"string or null\",\n  \"invoice_date\": \"string or null\",\n  \"due_date\": \"string or null\",\n  \"vendor_name\": \"string or null\",\n  \"client_name\": \"string or null\",\n  \"line_items\": [{\"description\": \"string\", \"quantity\": 0, \"unit_price\": 0, \"total\": 0}],\n  \"subtotal\": 0,\n  \"tax\": 0,\n  \"total_amount\": 0,\n  \"currency\": \"string or null\"\n}",
                "resume" => "Extract all resume details. Return JSON:\n{\n  \"name\": \"string or null\",\n  \"email\": \"string or null\",\n  \"phone\": \"string or null\",\n  \"location\": \"string or null\",\n  \"summary\": \"string or null\",\n  \"skills\": [\"skill1\"],\n  \"experience\": [{\"company\": \"string\", \"role\": \"string\", \"duration\": \"string\"}],\n  \"education\": [{\"institution\": \"string\", \"degree\": \"string\", \"year\": \"string\"}]\n}",
                "table" => "Extract all tables. Return JSON:\n{\n  \"tables\": [\n    {\n      \"table_title\": \"string or null\",\n      \"headers\": [\"col1\", \"col2\"],\n      \"rows\": [[\"val1\", \"val2\"]]\n    }\n  ]\n}",
                "custom" => $"Extract these fields and return as JSON: {customFields}. Return null for missing fields.",
                _ => "Extract key information and return as a structured JSON object."
            };
        }
    }
}
