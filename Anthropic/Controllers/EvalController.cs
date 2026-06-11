using Microsoft.AspNetCore.Mvc;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Anthropic.Services;
// SQL Server Stored Procedures या Queries के लिए आवश्यक नेमस्पेस
using Microsoft.Data.SqlClient;
using System.Data;

namespace Anthropic.Controllers
{
    [Route("eval")]
    public class EvalController : Controller
    {
        private readonly GeminiService _geminiService;
        private readonly string _connectionString; // आपके SQL Server का कनेक्शन स्ट्रिंग

        public EvalController(GeminiService geminiService, IConfiguration configuration)
        {
            _geminiService = geminiService;
            // appsettings.json से DefaultConnection रीड करेगा
            _connectionString = configuration.GetConnectionString("DefaultConnection");
        }

        // =========================================================
        // Display the Eval Page
        // =========================================================
        [HttpGet("")]
        public IActionResult Index()
        {
            return View(); // Views/Eval/Index.cshtml
        }

        // =========================================================
        // Main Evaluation Trigger Route
        // =========================================================
        [HttpPost("run")]
        public async Task<IActionResult> RunFullEval([FromBody] EvalRequest request)
        {
            if (request == null || string.IsNullOrEmpty(request.Topic))
            {
                return Json(new { status = "error", reply = "Topic is required." });
            }

            string gradingMode = string.IsNullOrEmpty(request.GradingMode) ? "model" : request.GradingMode.ToLower();
            int numTests = request.NumTests <= 0 ? 3 : request.NumTests;

            try
            {
                // 1. टेस्ट डेटासेट जनरेट करें
                var testDataset = await GenerateTestDatasetAsync(request.Topic, numTests);

                if (testDataset == null || testDataset.Count == 0)
                {
                    return Json(new { status = "error", reply = "Failed to generate test dataset." });
                }

                // 2. टेस्ट के सवालों को Gemini से हल करवाएं
                var evalResults = await RunEvalAsync(testDataset);

                var gradedResults = new List<GradedResult>();

                // 3. ग्रेडिंग मोड के अनुसार चेकिंग करें
                foreach (var result in evalResults)
                {
                    GradedResponse grade;
                    if (gradingMode == "model")
                    {
                        grade = await ModelBasedGradingAsync(result.Question, result.ExpectedAnswer, result.ActualResponse);
                    }
                    else
                    {
                        grade = CodeBasedGrading(result.ExpectedAnswer, result.ActualResponse);
                    }

                    gradedResults.Add(new GradedResult
                    {
                        Index = result.Index,
                        Question = result.Question,
                        ExpectedAnswer = result.ExpectedAnswer,
                        ActualResponse = result.ActualResponse,
                        Score = grade.Score,
                        Feedback = grade.Feedback,
                        Passed = grade.Passed,
                        GradingType = grade.GradingType
                    });
                }

                // 4. फाइनल स्कोर्स और सांख्यिकी (Statistics) निकालें
                int totalScore = gradedResults.Sum(r => r.Score);
                double averageScore = gradedResults.Count > 0 ? Math.Round((double)totalScore / gradedResults.Count, 2) : 0;
                int passedCount = gradedResults.Count(r => r.Score >= 70);

                return Json(new
                {
                    status = "success",
                    topic = request.Topic,
                    grading_mode = gradingMode,
                    total_tests = gradedResults.Count,
                    passed = passedCount,
                    failed = gradedResults.Count - passedCount,
                    average_score = averageScore,
                    results = gradedResults
                });
            }
            catch (Exception ex)
            {
                return Json(new { status = "error", reply = "Eval failed: " + ex.Message });
            }
        }

        // =========================================================
        // Helper 1: AI के द्वारा टेस्ट डेटासेट तैयार करना
        // =========================================================
        private async Task<List<TestItem>> GenerateTestDatasetAsync(string topic, int count)
        {
            string systemPrompt = "You are a test dataset generator. Always respond with valid JSON array only. No preamble, no markdown code fences.";

            string prompt = $@"Generate exactly {count} test questions with expected answers for the topic: ""{topic}"".
            Format:
            [
              {{
                ""question"": ""Question text here"",
                ""expected_answer"": ""The correct and complete expected answer here""
              }}
            ]";

            string rawJson = await _geminiService.GenerateJsonAsync(systemPrompt, prompt);

            try
            {
                // कड़े नियम के अनुसार क्लीनिंग (यदि गलती से \`\`\`json आ जाए)
                rawJson = Regex.Replace(rawJson, @"```json|```", "").Trim();
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                return JsonSerializer.Deserialize<List<TestItem>>(rawJson, options) ?? new List<TestItem>();
            }
            catch
            {
                return new List<TestItem>();
            }
        }

        // =========================================================
        // Helper 2: सवालों के वास्तविक जवाब (Actual Responses) पाना
        // =========================================================
        private async Task<List<EvalItem>> RunEvalAsync(List<TestItem> testDataset)
        {
            var results = new List<EvalItem>();
            string systemPrompt = "You are a helpful and knowledgeable assistant. Answer questions clearly and concisely.";

            for (int i = 0; i < testDataset.Count; i++)
            {
                string question = testDataset[i].Question ?? "";
                string expectedAnswer = testDataset[i].ExpectedAnswer ?? "";

                if (string.IsNullOrEmpty(question)) continue;

                // चैट हिस्ट्री के बिना सिंगल शॉट कॉल
                string actualResponse = await _geminiService.ChatAsync(systemPrompt, question, new List<object>(), 0.3);

                results.Add(new EvalItem
                {
                    Index = i + 1,
                    Question = question,
                    ExpectedAnswer = expectedAnswer,
                    ActualResponse = actualResponse
                });
            }

            return results;
        }

        // =========================================================
        // Helper 3: Model Based Grading (AI चेकिंग)
        // =========================================================
        private async Task<GradedResponse> ModelBasedGradingAsync(string question, string expectedAnswer, string actualResponse)
        {
            string systemPrompt = "You are a strict answer grader. Always respond with valid JSON only.";

            string gradingPrompt = $@"You are an answer grader. Grade the following answer strictly.

            Question: {question}
            Expected Answer: {expectedAnswer}
            Actual Answer Given: {actualResponse}

            Grade the actual answer on a scale of 0-100 based on:
            - Accuracy (is it factually correct?)
            - Completeness (does it cover the key points?)
            - Relevance (does it actually answer the question?)

            Return ONLY valid JSON format:
            {{
              ""score"": <number 0-100>,
              ""feedback"": ""<brief one-line feedback>"",
              ""passed"": <true if score >= 70, else false>
            }}";

            string rawJson = await _geminiService.GenerateJsonAsync(systemPrompt, gradingPrompt);

            try
            {
                rawJson = Regex.Replace(rawJson, @"```json|
```", "").Trim();
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var jsonDoc = JsonDocument.Parse(rawJson);
                var root = jsonDoc.RootElement;

                return new GradedResponse
                {
                    Score = root.GetProperty("score").GetInt32(),
                    Feedback = root.GetProperty("feedback").GetString() ?? "No feedback.",
                    Passed = root.GetProperty("passed").GetBoolean(),
                    GradingType = "model"
                };
            }
            catch
            {
                return new GradedResponse { Score = 0, Feedback = "Grading parse error.", Passed = false, GradingType = "model" };
            }
        }

        // =========================================================
        // Helper 4: Code Based Grading (C# प्योर स्ट्रिंग एल्गोरिथम)
        // =========================================================
        private GradedResponse CodeBasedGrading(string expectedAnswer, string actualResponse)
        {
            string expected = expectedAnswer.ToLower().Trim();
            string actual = actualResponse.ToLower().Trim();

            if (expected == actual)
            {
                return new GradedResponse { Score = 100, Feedback = "Exact match.", Passed = true, GradingType = "code" };
            }

            // PHP का स्टॉप-वर्ड्स एरे हूबहू यहाँ है
            var stopWords = new HashSet<string> {
                "the", "a", "an", "is", "are", "was", "were",
                "in", "on", "at", "to", "for", "of", "and",
                "or", "but", "it", "this", "that", "with",
                "by", "from", "as", "be", "has", "have"
            };

            // शब्दों को अलग करने का C# रेगुलर एक्सप्रेशन
            var wordsRegex = new Regex(@"\b\w+\b");

            var expectedWords = wordsRegex.Matches(expected)
                .Select(m => m.Value)
                .Where(w => !stopWords.Contains(w) && w.Length > 2)
                .ToList();

            if (expectedWords.Count == 0)
            {
                return new GradedResponse { Score = 50, Feedback = "Could not extract keywords from expected answer.", Passed = false, GradingType = "code" };
            }

            int matched = 0;
            foreach (var keyword in expectedWords)
            {
                if (actual.Contains(keyword)) matched++;
            }

            int score = (int)Math.Round(((double)matched / expectedWords.Count) * 100);

            // लेंथ पेनल्टी लॉजिक (यदि उत्तर बहुत छोटा है)
            if (actual.Length < (expected.Length * 0.2))
            {
                score = (int)(score * 0.6);
            }

            bool passed = score >= 70;
            string feedback = $"Keyword match: {matched}/{expectedWords.Count} keywords found. Score: {score}/100.";

            return new GradedResponse { Score = score, Feedback = feedback, Passed = passed, GradingType = "code" };
        }

        // =========================================================
        // Endpoints for Direct Calls (Dataset & Single Grade)
        // =========================================================
        [HttpPost("generate-dataset")]
        public async Task<IActionResult> GenerateDataset([FromBody] EvalRequest request)
        {
            if (request == null || string.IsNullOrEmpty(request.Topic)) return Json(new { status = "error", reply = "Topic is required." });
            int numTests = request.NumTests <= 0 ? 3 : request.NumTests;

            var dataset = await GenerateTestDatasetAsync(request.Topic, numTests);
            if (dataset == null || dataset.Count == 0) return Json(new { status = "error", reply = "Failed to generate dataset." });

            return Json(new { status = "success", topic = request.Topic, count = dataset.Count, dataset = dataset });
        }

        [HttpPost("grade")]
        public async Task<IActionResult> GradeAnswer([FromBody] DirectGradeRequest request)
        {
            if (request == null) return Json(new { status = "error", reply = "Invalid data." });
            string mode = string.IsNullOrEmpty(request.GradingMode) ? "model" : request.GradingMode.ToLower();

            GradedResponse grade;
            if (mode == "model")
            {
                grade = await ModelBasedGradingAsync(request.Question, request.ExpectedAnswer, request.ActualResponse);
            }
            else
            {
                grade = CodeBasedGrading(request.ExpectedAnswer, request.ActualResponse);
            }

            return Json(new { status = "success", grade = grade });
        }

        // =========================================================
        // SAVE TO DATABASE (Pure SQL Server Stored Procedure Pattern)
        // =========================================================
        [HttpPost("save")]
        public async Task<IActionResult> SaveEvalResult([FromBody] SaveEvalRequest request)
        {
            if (request == null) return Json(new { status = "error", reply = "No data to save." });

            try
            {
                // Entity Framework का उपयोग बिल्कुल नहीं - केवल Stored Procedure
                using (SqlConnection conn = new SqlConnection(_connectionString))
                {
                    using (SqlCommand cmd = new SqlCommand("sp_InsertEvalResult", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;

                        cmd.Parameters.Add("@Topic", SqlDbType.VarChar, 255).Value = request.Topic;
                        cmd.Parameters.Add("@AverageScore", SqlDbType.Decimal).Value = request.AverageScore;
                        cmd.Parameters.Add("@TotalTests", SqlDbType.Int).Value = request.TotalTests;
                        cmd.Parameters.Add("@Passed", SqlDbType.Int).Value = request.Passed;
                        cmd.Parameters.Add("@ResultsJson", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(request.Results);

                        await conn.OpenAsync();
                        await cmd.ExecuteNonQueryAsync();
                    }
                }

                return Json(new { status = "success", message = "Eval result saved successfully using Stored Procedure." });
            }
            catch (Exception ex)
            {
                return Json(new { status = "error", reply = "Save failed: " + ex.Message });
            }
        }
    }

    // =========================================================
    // DTO Models (Data Transfer Objects)
    // =========================================================
    public class EvalRequest { public string Topic { get; set; } public string GradingMode { get; set; } public int NumTests { get; set; } }
    public class TestItem { public string Question { get; set; } public string ExpectedAnswer { get; set; } }
    public class EvalItem { public int Index { get; set; } public string Question { get; set; } public string ExpectedAnswer { get; set; } public string ActualResponse { get; set; } }
    public class GradedResponse { public int Score { get; set; } public string Feedback { get; set; } public bool Passed { get; set; } public string GradingType { get; set; } }
    public class GradedResult : EvalItem { public int Score { get; set; } public string Feedback { get; set; } public bool Passed { get; set; } public string GradingType { get; set; } }
    public class DirectGradeRequest : TestItem { public string ActualResponse { get; set; } public string GradingMode { get; set; } }
    public class SaveEvalRequest { public string Topic { get; set; } public double AverageScore { get; set; } public int TotalTests { get; set; } public int Passed { get; set; } public List<GradedResult> Results { get; set; } }
}