using Microsoft.AspNetCore.Mvc;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using System.Net.Http.Headers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Data.SqlClient;
using System.Text.RegularExpressions;

namespace Anthropic.Controllers
{
    [Route("rag")]
    public class RagController : Controller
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
            { "rag", "llama-3.3-70b-versatile" },
            { "scoring", "llama-3.1-8b-instant" },
            { "quick_chat", "llama-3.1-8b-instant" },
            { "analysis", "llama-3.3-70b-versatile" }
        };

        private readonly string _apiKey;
        private readonly string _mcpServerUrl;
        private readonly int _maxTokens;
        private readonly int _chatTimeout;
        private readonly int _chunkSize;
        private readonly int _overlap;

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IMemoryCache _cache;
        private readonly IConfiguration _configuration;
        private readonly ILogger<RagController> _logger;

        public RagController(IConfiguration configuration, IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<RagController> logger)
        {
            _configuration = configuration;
            _httpClientFactory = httpClientFactory;
            _cache = cache;
            _logger = logger;

            _apiKey = configuration["Anthropic:ApiKey"] ?? configuration["Groq:ApiKey"] ?? string.Empty;
            _mcpServerUrl = configuration["Mcp:ServerUrl"] ?? "http://127.0.0.1:8001";
            _maxTokens = configuration.GetValue<int>("Groq:MaxTokens", 4096);
            _chatTimeout = configuration.GetValue<int>("Groq:ChatTimeout", 60);
            _chunkSize = configuration.GetValue<int>("Rag:ChunkSize", 500);
            _overlap = configuration.GetValue<int>("Rag:Overlap", 100);

            _groqModels = _primaryModels.Concat(_fallbackModels).ToArray();
        }

        [HttpGet("")]
        public IActionResult Index()
        {
            return View("~/Views/Agent/Rag.cshtml");
        }

        [HttpPost("query")]
        public async Task<IActionResult> Query([FromForm] string document, [FromForm] string question, [FromForm] string method = "bm25", [FromForm] string session_id = "default", [FromForm] bool enable_memory = true, [FromForm] bool stream = false, [FromForm] string? model_override = null, [FromForm] int top_k = 3)
        {
            if (string.IsNullOrEmpty(document) || document.Length < 50) return BadRequest("Document required with min length 50.");
            if (string.IsNullOrEmpty(question) || question.Length > 2000) return BadRequest("Question required and max length 2000.");
            
            if (string.IsNullOrEmpty(_apiKey)) return StatusCode(500, new { status = "error", reply = "GROQ_API_KEY is not set." });

            if (stream)
            {
                await StreamRagQueryAsync(document, question, method, top_k);
                return new EmptyResult();
            }

            try
            {
                var chunks = ChunkText(document, _chunkSize, _overlap);
                if (chunks.Count == 0) return StatusCode(422, new { status = "error", reply = "Document could not be chunked." });

                var relevantChunks = await RetrieveChunksAsync(question, chunks, method, top_k);
                if (relevantChunks.Count == 0) return StatusCode(422, new { status = "error", reply = "No relevant chunks found." });

                var context = string.Join("\n\n---\n\n", relevantChunks.Select((c, i) => $"[Chunk {i + 1}]\n{c["text"]}"));

                var messages = new List<Dictionary<string, string>>
                {
                    new() { { "role", "system" }, { "content", "You are a helpful assistant that answers questions strictly based on the provided context. If the answer is not in the context, say \"I could not find this information in the provided document.\" Always cite which chunk your answer comes from (e.g. [Chunk 1])." } },
                    new() { { "role", "user" }, { "content", $"<context>\n{context}\n</context>\n\n<question>\n{question}\n</question>" } }
                };

                if (enable_memory) messages = InjectMemory(messages, session_id);

                var preferredModel = model_override ?? _modelForTask["rag"];
                var data = await CallGroqAsync(messages, preferredModel);

                if ((string)data["status"]! != "success") return StatusCode(500, data);

                var responseData = (JsonDocument)data["data"]!;
                var reply = responseData.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "No response received.";

                if (enable_memory) SaveToMemory(session_id, question, reply, relevantChunks);

                return Json(new
                {
                    status = "success",
                    question = question,
                    answer = reply,
                    method = method,
                    model_used = data["model_used"] ?? "unknown",
                    total_chunks = chunks.Count,
                    retrieved_chunks = relevantChunks.Count,
                    chunks_used = relevantChunks,
                    usage = new
                    {
                        input_tokens = responseData.RootElement.GetProperty("usage").GetProperty("prompt_tokens").GetInt32(),
                        output_tokens = responseData.RootElement.GetProperty("usage").GetProperty("completion_tokens").GetInt32(),
                        total_tokens = responseData.RootElement.GetProperty("usage").GetProperty("total_tokens").GetInt32()
                    },
                    memory_enabled = enable_memory
                });
            }
            catch (Exception e)
            {
                _logger.LogError($"RagController query exception: {e.Message}");
                return StatusCode(500, new { status = "error", reply = $"RAG query failed: {e.Message}" });
            }
        }

        private async Task StreamRagQueryAsync(string document, string question, string method, int topK)
        {
            Response.ContentType = "text/event-stream";
            Response.Headers.Append("Cache-Control", "no-cache");
            Response.Headers.Append("X-Accel-Buffering", "no");

            try
            {
                var chunks = ChunkText(document, _chunkSize, _overlap);
                var relevantChunks = await RetrieveChunksAsync(question, chunks, method, topK);
                
                var contextStr = string.Join("\n\n---\n\n", relevantChunks.Select((c, i) => $"[Chunk {i + 1}]\n{c["text"]}"));

                var messages = new List<Dictionary<string, string>>
                {
                    new() { { "role", "system" }, { "content", "You are a helpful assistant that answers questions strictly based on the provided context. Always cite which chunk your answer comes from." } },
                    new() { { "role", "user" }, { "content", $"<context>\n{contextStr}\n</context>\n\n<question>\n{question}\n</question>" } }
                };

                await StreamGroqResponseAsync(Response.Body, messages);
            }
            catch (Exception e)
            {
                var errorMsg = Encoding.UTF8.GetBytes($"data: {JsonSerializer.Serialize(new { error = e.Message })}\n\n");
                await Response.Body.WriteAsync(errorMsg, 0, errorMsg.Length);
            }
        }

        [HttpPost("chunk")]
        public IActionResult ChunkDocument([FromForm] string document, [FromForm] int? chunk_size, [FromForm] int? overlap, [FromForm] string strategy = "fixed")
        {
            if (string.IsNullOrEmpty(document) || document.Length < 50) return BadRequest("Document required with min length 50.");
            
            int size = chunk_size ?? _chunkSize;
            int ovl = overlap ?? _overlap;

            List<Dictionary<string, object>> chunks = strategy switch
            {
                "sentence" => ChunkBySentence(document, size),
                "paragraph" => ChunkByParagraph(document),
                _ => ChunkByFixed(document, size, ovl)
            };

            return Json(new
            {
                status = "success",
                strategy = strategy,
                chunk_size = size,
                overlap = ovl,
                total = chunks.Count,
                chunks = chunks
            });
        }

        [HttpPost("search/bm25")]
        public IActionResult SearchBm25([FromForm] string document, [FromForm] string query, [FromForm] int top_k = 3)
        {
            if (string.IsNullOrEmpty(document) || document.Length < 50) return BadRequest("Document required with min length 50.");
            if (string.IsNullOrEmpty(query)) return BadRequest("Query required.");

            var chunks = ChunkText(document);
            var results = Bm25Search(query, chunks, top_k);

            return Json(new { status = "success", query = query, total_chunks = chunks.Count, top_k = top_k, results = results });
        }

        [HttpPost("search/semantic")]
        public async Task<IActionResult> SearchSemantic([FromForm] string document, [FromForm] string query, [FromForm] int top_k = 3)
        {
            if (string.IsNullOrEmpty(document) || document.Length < 50) return BadRequest("Document required with min length 50.");
            if (string.IsNullOrEmpty(query)) return BadRequest("Query required.");

            var chunks = ChunkText(document);
            var results = await SemanticSearchAsync(query, chunks, top_k);

            return Json(new { status = "success", query = query, total_chunks = chunks.Count, top_k = top_k, results = results });
        }

        [HttpPost("multi-index")]
        public async Task<IActionResult> MultiIndexQuery([FromBody] MultiIndexRequest request)
        {
            if (request.documents == null || request.documents.Count == 0 || request.documents.Count > 5) return BadRequest("documents must be 1-5.");
            if (string.IsNullOrEmpty(request.question)) return BadRequest("Question required.");

            string method = request.method ?? "bm25";
            string? modelOverride = request.model_override;

            if (string.IsNullOrEmpty(_apiKey)) return StatusCode(500, new { status = "error", reply = "GROQ_API_KEY is not set." });

            try
            {
                var allResults = new List<Dictionary<string, object>>();
                int totalChunks = 0;

                foreach (var doc in request.documents)
                {
                    var chunks = ChunkText(doc.content);
                    totalChunks += chunks.Count;

                    var results = await RetrieveChunksAsync(request.question, chunks, method, 2);

                    foreach (var result in results)
                    {
                        var merged = new Dictionary<string, object>(result);
                        merged["source_document"] = doc.name;
                        allResults.Add(merged);
                    }
                }

                if (allResults.Count == 0) return StatusCode(422, new { status = "error", reply = "No relevant content found across all documents." });

                var topResults = allResults.OrderByDescending(r => Convert.ToDouble(r["score"])).Take(5).ToList();

                var context = string.Join("\n\n---\n\n", topResults.Select((r, i) => $"[Source: {r["source_document"]} | Chunk {i + 1}]\n{r["text"]}"));

                var messages = new List<Dictionary<string, string>>
                {
                    new() { { "role", "system" }, { "content", "You are a helpful assistant that answers questions based on multiple provided documents. Always cite which source document and chunk your answer comes from. If information from different sources conflicts, mention both perspectives." } },
                    new() { { "role", "user" }, { "content", $"<context>\n{context}\n</context>\n\n<question>\n{request.question}\n</question>" } }
                };

                var preferredModel = modelOverride ?? _modelForTask["rag"];
                var data = await CallGroqAsync(messages, preferredModel);

                if ((string)data["status"]! != "success") return StatusCode(500, data);

                var responseData = (JsonDocument)data["data"]!;
                var reply = responseData.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "No response received.";

                return Json(new
                {
                    status = "success",
                    question = request.question,
                    answer = reply,
                    method = method,
                    model_used = data["model_used"] ?? "unknown",
                    documents_searched = request.documents.Count,
                    total_chunks = totalChunks,
                    retrieved_chunks = topResults.Count,
                    sources_used = topResults,
                    usage = new
                    {
                        input_tokens = responseData.RootElement.GetProperty("usage").GetProperty("prompt_tokens").GetInt32(),
                        output_tokens = responseData.RootElement.GetProperty("usage").GetProperty("completion_tokens").GetInt32(),
                        total_tokens = responseData.RootElement.GetProperty("usage").GetProperty("total_tokens").GetInt32()
                    }
                });
            }
            catch (Exception e)
            {
                _logger.LogError($"RagController multiIndexQuery exception: {e.Message}");
                return StatusCode(500, new { status = "error", reply = $"Multi-index RAG failed: {e.Message}" });
            }
        }

        [HttpPost("store")]
        public async Task<IActionResult> StoreDocument([FromForm] string title, [FromForm] string content, [FromForm] string category = "general")
        {
            if (string.IsNullOrEmpty(title)) return BadRequest("Title required.");
            if (string.IsNullOrEmpty(content) || content.Length < 50) return BadRequest("Content required.");

            try
            {
                using var conn = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
                await conn.OpenAsync();

                var checkCmd = new SqlCommand("SELECT OBJECT_ID('rag_documents')", conn);
                if (await checkCmd.ExecuteScalarAsync() is DBNull)
                {
                    return StatusCode(500, new { status = "error", reply = "rag_documents table does not exist." });
                }

                var chunks = ChunkText(content);
                int storedCount = 0;

                foreach (var chunk in chunks)
                {
                    var sql = "INSERT INTO rag_documents (title, category, chunk_index, chunk_text, char_count, created_at, updated_at) VALUES (@t, @c, @ci, @ct, @cc, @cd, @cd)";
                    using var cmd = new SqlCommand(sql, conn);
                    cmd.Parameters.AddWithValue("@t", title);
                    cmd.Parameters.AddWithValue("@c", category);
                    cmd.Parameters.AddWithValue("@ci", chunk["index"]);
                    cmd.Parameters.AddWithValue("@ct", chunk["text"]);
                    cmd.Parameters.AddWithValue("@cc", chunk["char_count"]);
                    cmd.Parameters.AddWithValue("@cd", DateTime.UtcNow);

                    await cmd.ExecuteNonQueryAsync();
                    storedCount++;
                }

                return Json(new { status = "success", message = $"Document stored with {storedCount} chunks.", title = title, category = category, total_chunks = storedCount });
            }
            catch (Exception e)
            {
                _logger.LogError($"RagController storeDocument exception: {e.Message}");
                return StatusCode(500, new { status = "error", reply = $"Store failed: {e.Message}" });
            }
        }

        [HttpPost("db-query")]
        public async Task<IActionResult> QueryFromDb([FromForm] string question, [FromForm] string? category, [FromForm] int top_k = 3, [FromForm] string method = "bm25", [FromForm] string? model_override = null)
        {
            if (string.IsNullOrEmpty(question)) return BadRequest("Question required.");
            if (string.IsNullOrEmpty(_apiKey)) return StatusCode(500, new { status = "error", reply = "GROQ_API_KEY is not set." });

            try
            {
                using var conn = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
                await conn.OpenAsync();

                var checkCmd = new SqlCommand("SELECT OBJECT_ID('rag_documents')", conn);
                if (await checkCmd.ExecuteScalarAsync() is DBNull) return StatusCode(500, new { status = "error", reply = "rag_documents table does not exist." });

                var sql = "SELECT id, title, category, chunk_index, chunk_text FROM rag_documents";
                if (!string.IsNullOrEmpty(category)) sql += " WHERE category = @c";

                using var cmd = new SqlCommand(sql, conn);
                if (!string.IsNullOrEmpty(category)) cmd.Parameters.AddWithValue("@c", category);

                using var reader = await cmd.ExecuteReaderAsync();
                var dbChunks = new List<Dictionary<string, object>>();

                while (await reader.ReadAsync())
                {
                    dbChunks.Add(new Dictionary<string, object>
                    {
                        { "text", reader.GetString(4) },
                        { "title", reader.GetString(1) },
                        { "category", reader.GetString(2) },
                        { "index", reader.GetInt32(3) }
                    });
                }
                reader.Close();

                if (dbChunks.Count == 0) return StatusCode(422, new { status = "error", reply = "No documents found in database." });

                var relevantChunks = await RetrieveChunksAsync(question, dbChunks, method, top_k);
                if (relevantChunks.Count == 0) return StatusCode(422, new { status = "error", reply = "No relevant chunks found." });

                var context = string.Join("\n\n---\n\n", relevantChunks.Select((c, i) => $"[Source: {c["title"]} | Chunk {i + 1}]\n{c["text"]}"));

                var messages = new List<Dictionary<string, string>>
                {
                    new() { { "role", "system" }, { "content", "You are a helpful assistant. Answer questions strictly based on the provided context chunks. Always cite the source document. If the answer is not in the context, say so clearly." } },
                    new() { { "role", "user" }, { "content", $"<context>\n{context}\n</context>\n\n<question>\n{question}\n</question>" } }
                };

                var preferredModel = model_override ?? _modelForTask["rag"];
                var data = await CallGroqAsync(messages, preferredModel);

                if ((string)data["status"]! != "success") return StatusCode(500, data);

                var responseData = (JsonDocument)data["data"]!;
                var reply = responseData.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "No response received.";

                return Json(new
                {
                    status = "success",
                    question = question,
                    answer = reply,
                    method = method,
                    model_used = data["model_used"] ?? "unknown",
                    total_db_chunks = dbChunks.Count,
                    retrieved_chunks = relevantChunks.Count,
                    sources = relevantChunks,
                    usage = new
                    {
                        input_tokens = responseData.RootElement.GetProperty("usage").GetProperty("prompt_tokens").GetInt32(),
                        output_tokens = responseData.RootElement.GetProperty("usage").GetProperty("completion_tokens").GetInt32(),
                        total_tokens = responseData.RootElement.GetProperty("usage").GetProperty("total_tokens").GetInt32()
                    }
                });
            }
            catch (Exception e)
            {
                _logger.LogError($"RagController queryFromDb exception: {e.Message}");
                return StatusCode(500, new { status = "error", reply = $"DB query failed: {e.Message}" });
            }
        }

        [HttpGet("memory")]
        public IActionResult GetMemory([FromQuery] string session_id = "default")
        {
            var memory = _cache.Get<List<Dictionary<string, object>>>($"rag_memory_{session_id}") ?? new List<Dictionary<string, object>>();
            return Json(new { status = "success", session_id = session_id, message_count = memory.Count, messages = memory });
        }

        [HttpPost("clear-memory")]
        public IActionResult ClearMemory([FromForm] string session_id = "default")
        {
            _cache.Remove($"rag_memory_{session_id}");
            return Json(new { status = "success", session_id = session_id, message = "RAG memory cleared successfully." });
        }

        // =========================================================
        // PRIVATE HELPERS
        // =========================================================

        private async Task<List<Dictionary<string, object>>> RetrieveChunksAsync(string question, List<Dictionary<string, object>> chunks, string method, int topK)
        {
            if (method == "semantic") return await SemanticSearchAsync(question, chunks, topK);
            if (method == "hybrid") return await HybridSearchAsync(question, chunks, topK);
            return Bm25Search(question, chunks, topK);
        }

        private List<Dictionary<string, object>> ChunkText(string text, int chunkSize = 500, int overlap = 100)
        {
            return ChunkByFixed(text, chunkSize, overlap);
        }

        private List<Dictionary<string, object>> ChunkByFixed(string text, int chunkSize = 500, int overlap = 100)
        {
            text = text.Trim();
            int length = text.Length;
            var chunks = new List<Dictionary<string, object>>();
            int index = 0, start = 0;

            while (start < length)
            {
                int end = Math.Min(start + chunkSize, length);
                string chunkText = text.Substring(start, end - start);

                if (end < length)
                {
                    int lastPeriod = chunkText.LastIndexOf(". ");
                    int lastNewline = chunkText.LastIndexOf("\n");
                    int breakPoint = Math.Max(lastPeriod, lastNewline);

                    if (breakPoint > (chunkSize * 0.5)) chunkText = chunkText.Substring(0, breakPoint + 1);
                }

                chunks.Add(new Dictionary<string, object>
                {
                    { "index", index },
                    { "text", chunkText.Trim() },
                    { "char_count", chunkText.Trim().Length },
                    { "start_pos", start }
                });

                index++;
                start += chunkText.Length - overlap;

                if (start >= length || chunkText.Trim().Length == 0) break;
            }

            return chunks.Where(c => ((string)c["text"]).Length > 20).ToList();
        }

        private List<Dictionary<string, object>> ChunkBySentence(string text, int maxChunkSize = 500)
        {
            var sentences = Regex.Split(text, @"(?<=[.!?])\s+").Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            var chunks = new List<Dictionary<string, object>>();
            string current = "";
            int index = 0;

            foreach (var sentence in sentences)
            {
                if (current.Length + sentence.Length > maxChunkSize && current != "")
                {
                    chunks.Add(new Dictionary<string, object> { { "index", index++ }, { "text", current.Trim() }, { "char_count", current.Trim().Length } });
                    current = "";
                }
                current += " " + sentence;
            }

            if (current.Trim() != "") chunks.Add(new Dictionary<string, object> { { "index", index }, { "text", current.Trim() }, { "char_count", current.Trim().Length } });

            return chunks;
        }

        private List<Dictionary<string, object>> ChunkByParagraph(string text)
        {
            var paragraphs = Regex.Split(text, @"\n\s*\n").Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            return paragraphs.Select((p, i) => new Dictionary<string, object> { { "index", i }, { "text", p.Trim() }, { "char_count", p.Trim().Length } }).ToList();
        }

        private List<Dictionary<string, object>> Bm25Search(string query, List<Dictionary<string, object>> chunks, int topK = 3)
        {
            if (chunks.Count == 0) return new List<Dictionary<string, object>>();

            double k1 = 1.5, b = 0.75;
            var queryTerms = Tokenize(query);

            if (queryTerms.Count == 0) return chunks.Take(topK).ToList();

            double totalLength = chunks.Sum(c => Tokenize((string)c["text"]).Count);
            double avgLength = totalLength / chunks.Count;

            var idf = new Dictionary<string, double>();
            int N = chunks.Count;

            foreach (var term in queryTerms)
            {
                int df = chunks.Count(c => Tokenize((string)c["text"]).Contains(term));
                idf[term] = Math.Log((N - df + 0.5) / (df + 0.5) + 1);
            }

            var scored = new List<Dictionary<string, object>>();

            foreach (var chunk in chunks)
            {
                var chunkTerms = Tokenize((string)chunk["text"]);
                int chunkLength = chunkTerms.Count;
                double score = 0.0;

                foreach (var term in queryTerms)
                {
                    int tf = chunkTerms.Count(t => t == term);
                    if (tf == 0) continue;

                    double numerator = tf * (k1 + 1);
                    double denominator = tf + k1 * (1 - b + b * (chunkLength / Math.Max(avgLength, 1)));
                    score += (idf.ContainsKey(term) ? idf[term] : 0) * (numerator / denominator);
                }

                var copy = new Dictionary<string, object>(chunk) { ["score"] = Math.Round(score, 4) };
                scored.Add(copy);
            }

            return scored.Where(c => (double)c["score"] > 0).OrderByDescending(c => (double)c["score"]).Take(topK).ToList();
        }

        private async Task<List<Dictionary<string, object>>> SemanticSearchAsync(string query, List<Dictionary<string, object>> chunks, int topK = 3)
        {
            if (chunks.Count == 0 || string.IsNullOrEmpty(_apiKey)) return new List<Dictionary<string, object>>();

            var chunksToScore = chunks.Take(15).ToList();
            var chunkList = string.Join("\n\n", chunksToScore.Select((c, i) => $"Chunk {i}: {((string)c["text"]).Substring(0, Math.Min(((string)c["text"]).Length, 200))}"));

            var prompt = $"Rate the relevance of each chunk to the query on a scale of 0-10.\nQuery: \"{query}\"\n\nChunks:\n{chunkList}\n\nReturn ONLY a JSON array of scores in the same order as the chunks.\nExample: [8, 2, 9, 1, 5]\nNo explanation. No markdown.";

            try
            {
                var messages = new List<Dictionary<string, string>>
                {
                    new() { { "role", "system" }, { "content", "You are a relevance scorer. Return only valid JSON arrays." } },
                    new() { { "role", "user" }, { "content", prompt } }
                };

                var data = await CallGroqAsync(messages, _modelForTask["scoring"]);
                if ((string)data["status"]! != "success") return Bm25Search(query, chunks, topK);

                var text = ((JsonDocument)data["data"]!).RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "[]";
                var cleaned = Regex.Replace(text, @"```json|```", "").Trim();
                
                var scores = JsonSerializer.Deserialize<List<double>>(cleaned);
                if (scores == null) return Bm25Search(query, chunks, topK);

                var scored = chunksToScore.Select((c, i) => new Dictionary<string, object>(c) { ["score"] = i < scores.Count ? scores[i] : 0.0 }).ToList();
                return scored.OrderByDescending(c => (double)c["score"]).Take(topK).ToList();
            }
            catch (Exception e)
            {
                _logger.LogWarning($"Semantic search fallback to BM25: {e.Message}");
                return Bm25Search(query, chunks, topK);
            }
        }

        private async Task<List<Dictionary<string, object>>> HybridSearchAsync(string query, List<Dictionary<string, object>> chunks, int topK = 3)
        {
            var bm25 = Bm25Search(query, chunks, 5);
            var semantic = await SemanticSearchAsync(query, chunks, 5);

            var merged = new Dictionary<string, Dictionary<string, object>>();
            foreach (var chunk in bm25.Concat(semantic))
            {
                string text = (string)chunk["text"];
                if (!merged.ContainsKey(text)) merged[text] = chunk;
            }

            return merged.Values.OrderByDescending(c => (double)c["score"]).Take(topK).ToList();
        }

        private List<string> Tokenize(string text)
        {
            var stopWords = new HashSet<string> { "the", "a", "an", "is", "are", "was", "were", "be", "been", "in", "on", "at", "to", "for", "of", "and", "or", "but", "it", "this", "that", "with", "by", "from", "as", "has", "have", "do", "does", "did", "will", "would", "can", "could", "not", "no", "so", "if", "its", "my", "we", "you", "they" };
            return Regex.Matches(text.ToLower(), @"\w+").Select(m => m.Value).Where(w => w.Length > 2 && !stopWords.Contains(w)).ToList();
        }

        private List<Dictionary<string, string>> InjectMemory(List<Dictionary<string, string>> messages, string sessionId)
        {
            var memory = _cache.Get<List<Dictionary<string, object>>>($"rag_memory_{sessionId}") ?? new List<Dictionary<string, object>>();
            if (memory.Count == 0) return messages;

            string systemContent = messages.Count > 0 ? messages[0]["content"] : "";
            string memoryContext = "Previous conversation context:\n";

            foreach (var entry in memory.Skip(Math.Max(0, memory.Count - 5)))
            {
                memoryContext += $"Q: {entry["question"]}\nA: {entry["answer"]}\n\n";
            }

            messages[0]["content"] = systemContent + "\n\n" + memoryContext;
            return messages;
        }

        private void SaveToMemory(string sessionId, string question, string answer, List<Dictionary<string, object>> chunks)
        {
            var memory = _cache.Get<List<Dictionary<string, object>>>($"rag_memory_{sessionId}") ?? new List<Dictionary<string, object>>();

            memory.Add(new Dictionary<string, object>
            {
                { "question", question },
                { "answer", answer },
                { "chunks", chunks.Select(c => (string)c["text"]).ToList() },
                { "time", DateTime.UtcNow.ToString("O") }
            });

            if (memory.Count > 10) memory = memory.Skip(memory.Count - 10).ToList();

            _cache.Set($"rag_memory_{sessionId}", memory, TimeSpan.FromHours(24));
        }

        private async Task<Dictionary<string, object>> CallGroqAsync(List<Dictionary<string, string>> messages, string? preferredModel = null)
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
                    req.Content = new StringContent(JsonSerializer.Serialize(new { model = model, messages = messages, temperature = 0.3, max_tokens = _maxTokens, top_p = 0.9 }), Encoding.UTF8, "application/json");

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
                        lastError = $"Model {model}: " + await response.Content.ReadAsStringAsync();
                        continue;
                    }

                    var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

                    return new Dictionary<string, object>
                    {
                        { "status", "success" },
                        { "data", data },
                        { "model_used", model }
                    };
                }
                catch (Exception e)
                {
                    lastError = e.Message;
                }
            }

            return new Dictionary<string, object> { { "status", "error" }, { "reply", $"All Groq models failed. Last error: {lastError}" } };
        }

        private async Task StreamGroqResponseAsync(Stream responseStream, List<Dictionary<string, string>> messages, string? preferredModel = null)
        {
            var model = preferredModel ?? _modelForTask["quick_chat"];
            var client = _httpClientFactory.CreateClient();

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_chatTimeout));
                var req = new HttpRequestMessage(HttpMethod.Post, "https://api.groq.com/openai/v1/chat/completions");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

                var payload = new { model = model, messages = messages, temperature = 0.3, max_tokens = _maxTokens, stream = true };
                req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                using var response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                response.EnsureSuccessStatusCode();

                using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
                using var reader = new StreamReader(stream);

                while (!reader.EndOfStream)
                {
                    var line = await reader.ReadLineAsync();
                    if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:")) continue;

                    var data = line.Substring(5).Trim();
                    if (data == "[DONE]")
                    {
                        var doneMsg = Encoding.UTF8.GetBytes($"data: {JsonSerializer.Serialize(new { done = true })}\n\n");
                        await responseStream.WriteAsync(doneMsg, 0, doneMsg.Length);
                        await responseStream.FlushAsync();
                        break;
                    }

                    var json = JsonDocument.Parse(data);
                    if (json.RootElement.GetProperty("choices")[0].GetProperty("delta").TryGetProperty("content", out var content))
                    {
                        var chunkMsg = Encoding.UTF8.GetBytes($"data: {JsonSerializer.Serialize(new { content = content.GetString() })}\n\n");
                        await responseStream.WriteAsync(chunkMsg, 0, chunkMsg.Length);
                        await responseStream.FlushAsync();
                    }
                }
            }
            catch (Exception e)
            {
                var errorMsg = Encoding.UTF8.GetBytes($"data: {JsonSerializer.Serialize(new { error = e.Message })}\n\n");
                await responseStream.WriteAsync(errorMsg, 0, errorMsg.Length);
            }
        }
    }

    public class MultiIndexRequest
    {
        public List<MultiIndexDocument> documents { get; set; } = new();
        public string question { get; set; } = "";
        public string? method { get; set; }
        public string? model_override { get; set; }
    }

    public class MultiIndexDocument
    {
        public string name { get; set; } = "";
        public string content { get; set; } = "";
    }
}
