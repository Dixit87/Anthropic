using Anthropic.Services; // हमारी GeminiService का नेमस्पेस

namespace Anthropic
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            // Add services to the container.
            builder.Services.AddControllersWithViews();
            builder.Services.AddHttpClient();
            builder.Services.AddMemoryCache();
            // 1. आपकी लाइव Gemini API Key यहाँ सुरक्षित रूप से सेट कर दी गई है
            string myGeminiApiKey = "AIzaSyBWk60N7WCnplU20qMfhDvihC6LDjn_tLg";

            // 2. GeminiService को .NET Dependency Injection (DI) में सिंगलटन रजिस्टर करें
            builder.Services.AddSingleton(new GeminiService(myGeminiApiKey));

            // 3. चैट हिस्ट्री (Multi-turn chat) को याद रखने के लिए Session सपोर्ट जोड़ें
            // 3. चैट हिस्ट्री (Multi-turn chat) को याद रखने के लिए Session सपोर्ट जोड़ें
            builder.Services.AddDistributedMemoryCache();
            builder.Services.AddSession(options =>
            {
                options.IdleTimeout = TimeSpan.FromMinutes(30); // यूजर की चैट 30 मिनट तक सेव रहेगी

                // ध्यान दें: ये दोनों प्रॉपर्टीज Cookie के अंदर होती हैं
                options.Cookie.HttpOnly = true;
                options.Cookie.IsEssential = true;
            });
            // ----------------------------------------------------------------------

            var app = builder.Build();

            // Configure the HTTP request pipeline.
            if (!app.Environment.IsDevelopment())
            {
                app.UseExceptionHandler("/Home/Error");
                app.UseHsts();
            }

            app.UseHttpsRedirection();
            app.UseRouting();

            // ----------------------------------------------------------------------
            // 4. सेशन मिडलवेयर चालू करें (यह UseRouting के बाद होना अनिवार्य है)
            app.UseSession();
            // ----------------------------------------------------------------------

            app.UseAuthorization();

            app.MapStaticAssets();
            app.MapControllerRoute(
                name: "default",
                pattern: "{controller=Home}/{action=Index}/{id?}")
                .WithStaticAssets();

            app.Run();
        }
    }
}