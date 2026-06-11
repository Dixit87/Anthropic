using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Anthropic.Services
{
    public class GeminiService
    {
        private readonly HttpClient _httpClient;
        private readonly string _apiKey;
        private readonly string _modelName = "gemini-1.5-flash"; // टेक्स्ट और विज़न दोनों के लिए बेस्ट

        public GeminiService(string apiKey)
        {
            _apiKey = apiKey;
            _httpClient = new HttpClient();
        }

        // 1. सामान्य चैट (Multi-turn + System Instruction)
        public async Task<string> ChatAsync(string systemInstruction, string prompt, List<object> history, double temperature)
        {
            try
            {
                var contentsList = new List<object>();

                // चैट हिस्ट्री को Gemini फॉर्मेट में बदलें
                foreach (dynamic h in history)
                {
                    contentsList.Add(new { role = h.role, parts = new[] { new { text = h.content } } });
                }

                // यूजर का नया मैसेज जोड़ें
                contentsList.Add(new { role = "user", parts = new[] { new { text = prompt } } });

                var requestBody = new
                {
                    contents = contentsList,
                    systemInstruction = new { parts = new[] { new { text = systemInstruction } } },
                    generationConfig = new { temperature = temperature, maxOutputTokens = 1548 }
                };

                string url = $"https://generativelanguage.googleapis.com/v1beta/models/{_modelName}:generateContent?key={_apiKey}";
                string jsonPayload = JsonSerializer.Serialize(requestBody);

                var response = await _httpClient.PostAsync(url, new StringContent(jsonPayload, Encoding.UTF8, "application/json"));
                string jsonResponse = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode) return $"Error: {response.StatusCode}";

                using JsonDocument doc = JsonDocument.Parse(jsonResponse);
                return doc.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString();
            }
            catch (Exception ex)
            {
                return $"Exception: {ex.Message}";
            }
        }

        // 2. इमेज एनालिसिस (Vision)
        public async Task<string> AnalyzeImageAsync(string systemInstruction, string prompt, string base64Image, string mimeType)
        {
            try
            {
                var requestBody = new
                {
                    contents = new[]
                    {
                        new
                        {
                            parts = new object[]
                            {
                                new { text = prompt },
                                new { inlineData = new { mimeType = mimeType, data = base64Image } }
                            }
                        }
                    },
                    systemInstruction = new { parts = new[] { new { text = systemInstruction } } }
                };

                string url = $"https://generativelanguage.googleapis.com/v1beta/models/{_modelName}:generateContent?key={_apiKey}";
                var response = await _httpClient.PostAsync(url, new StringContent(JsonSerializer.Serialize(requestBody), Encoding.UTF8, "application/json"));
                string jsonResponse = await response.Content.ReadAsStringAsync();

                using JsonDocument doc = JsonDocument.Parse(jsonResponse);
                return doc.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString();
            }
            catch (Exception ex)
            {
                return $"Error analyzing image: {ex.Message}";
            }
        }


        // 3. शुद्ध JSON रिस्पांस पाने के लिए (Evaluation & Grading के लिए बेस्ट)
        public async Task<string> GenerateJsonAsync(string systemInstruction, string prompt)
        {
            try
            {
                var requestBody = new
                {
                    contents = new[]
                    {
                new { role = "user", parts = new[] { new { text = prompt } } }
            },
                    systemInstruction = new { parts = new[] { new { text = systemInstruction } } },
                    generationConfig = new
                    {
                        temperature = 0.2, // कम टेम्परेचर ताकि डेटा सटीक आए
                        responseMimeType = "application/json" // Gemini को कड़ा निर्देश कि सिर्फ JSON दे
                    }
                };

                string url = $"https://generativelanguage.googleapis.com/v1beta/models/gemini-1.5-flash:generateContent?key={_apiKey}";
                string jsonPayload = JsonSerializer.Serialize(requestBody);

                var response = await _httpClient.PostAsync(url, new StringContent(jsonPayload, Encoding.UTF8, "application/json"));
                string jsonResponse = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode) return "[]";

                using JsonDocument doc = JsonDocument.Parse(jsonResponse);
                return doc.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString();
            }
            catch
            {
                return "[]";
            }
        }
    }
}