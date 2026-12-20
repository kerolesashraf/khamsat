using Microsoft.Extensions.Configuration;
using Microsoft.Playwright;
using System.Globalization;
using System.Net.Http;
using System.Text;

class RequestInfo
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public double MinutesAgo { get; set; }
    public DateTimeOffset PublishedAt { get; set; }
}

class SentRequest
{
    public string Url { get; set; } = "";
    public DateTimeOffset PublishedAt { get; set; }
}

class Settings
{
    public List<string> Keywords { get; set; } = new List<string>();
    public int MaxMinutes { get; set; }
    public string WhapiToken { get; set; } = "";
    public string WhatsappTo { get; set; } = "";
    public int ScanIntervalSeconds { get; set; }
}

class Program
{
    static readonly HttpClient httpClient = new HttpClient();

    static readonly string sentRequestsFilePath = Path.Combine(
        Directory.Exists("/data") ? "/data" : AppContext.BaseDirectory,
        "sent_requests.json"
    );

    // ==========================================
    // Entry point - just calls the steps in order
    // ==========================================

    static async Task Main()
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        IConfiguration configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
            .AddJsonFile("appsettings.Secrets.json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();

        Settings settings = configuration.Get<Settings>() ?? new Settings();

        var page = await SetupBrowser();

        await GoToRequestsPage(page);

        List<SentRequest> sentRequests = LoadSentRequests(sentRequestsFilePath);

        while (true)
        {
            List<RequestInfo> requests = await GetRequests(
                page,
                settings.Keywords,
                settings.MaxMinutes
            );

            Console.WriteLine($"Found {requests.Count} matching requests.");
            Console.WriteLine("================================");

            if (requests.Count > 0)
            {
                await ProcessRequests(requests, settings.WhapiToken, settings.WhatsappTo, sentRequests);
            }

            int countBeforeCleanup = sentRequests.Count;

            // Remove entries older than MaxMinutes and save
            sentRequests = sentRequests
                .Where(sent => (DateTimeOffset.UtcNow - sent.PublishedAt).TotalMinutes < settings.MaxMinutes)
                .ToList();

            int removedCount = countBeforeCleanup - sentRequests.Count;

            if (removedCount > 0)
            {
                Console.WriteLine($"Removed {removedCount} expired entries from sent-requests list.");
            }

            SaveSentRequests(sentRequestsFilePath, sentRequests);

            Console.WriteLine($"Sent-requests file now has {sentRequests.Count} entries.");

            Console.WriteLine($"Waiting {settings.ScanIntervalSeconds} seconds before the next scan...");
            Console.WriteLine();

            await Task.Delay(TimeSpan.FromSeconds(settings.ScanIntervalSeconds));

            await GoToRequestsPage(page);
        }
    }

    // ==========================================
    // Navigate to the khamsat requests page
    // ==========================================

    static async Task GoToRequestsPage(IPage page)
    {
        await page.GotoAsync("https://khamsat.com/community/requests");
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
    }

    // ==========================================
    // Launch a plain (non-persistent) browser
    // using Playwright's internal Chromium, and
    // return the page we'll work on
    // ==========================================

    static async Task<IPage> SetupBrowser()
    {
        var playwright = await Playwright.CreateAsync();

        var browser = await playwright.Chromium.LaunchAsync(
            new BrowserTypeLaunchOptions
            {
                Headless = false,
                Args = new[]
                {
                    "--disable-blink-features=AutomationControlled"
                },
                IgnoreDefaultArgs = new[] { "--enable-automation" }
            });

        var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 1920, Height = 1080 }
        });

        await page.AddInitScriptAsync(@"
            Object.defineProperty(navigator, 'webdriver', { get: () => undefined });
            Object.defineProperty(navigator, 'languages', { get: () => ['ar', 'en-US'] });
            Object.defineProperty(navigator, 'plugins', { get: () => [1, 2, 3] });
        ");

        return page;
    }

    // ==========================================
    // Load the list of previously-sent requests
    // from disk. Returns an empty list if the file
    // doesn't exist yet (first run).
    // ==========================================

    static List<SentRequest> LoadSentRequests(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return new List<SentRequest>();
        }

        string json = File.ReadAllText(filePath);

        var loaded = System.Text.Json.JsonSerializer.Deserialize<List<SentRequest>>(json);

        return loaded ?? new List<SentRequest>();
    }

    // ==========================================
    // Save the list of sent requests to disk,
    // overwriting the file with the full list.
    // ==========================================

    static void SaveSentRequests(string filePath, List<SentRequest> sentRequests)
    {
        string json = System.Text.Json.JsonSerializer.Serialize(
            sentRequests,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true }
        );

        File.WriteAllText(filePath, json);
    }

    // ==========================================
    // Reverse a string for display only (used to
    // work around cmd.exe not rendering Arabic
    // right-to-left correctly). Never use the
    // result for anything other than printing -
    // the actual data stays as-is everywhere else.
    // ==========================================

    static string ReverseForConsole(string text)
    {
        char[] chars = text.ToCharArray();
        Array.Reverse(chars);
        return new string(chars);
    }

    // ==========================================
    // Go through each matching request and send a
    // WhatsApp message with its link, moving on to
    // the next one immediately (no waiting, no
    // opening the request page).
    // ==========================================

    static async Task ProcessRequests(
        List<RequestInfo> requests,
        string whapiToken,
        string whatsappTo,
        List<SentRequest> sentRequests)
    {
        foreach (var request in requests)
        {
            bool alreadySent = sentRequests.Any(
                sent => sent.Url == request.Url
            );

            if (alreadySent)
            {
                continue;
            }

            Console.WriteLine();
            Console.WriteLine($"Request: {ReverseForConsole(request.Name)}");
            Console.WriteLine($"Age: {request.MinutesAgo:F1} minutes");

            string messageText = $"{request.Name}\n\n{request.Url}";

            await SendWhatsAppMessage(whapiToken, whatsappTo, messageText);

            sentRequests.Add(new SentRequest
            {
                Url = request.Url,
                PublishedAt = request.PublishedAt
            });

            Console.WriteLine("Done: WhatsApp message sent. Moving to the next request.");
            Console.WriteLine("================================");
        }
    }

    // ==========================================
    // Send a WhatsApp text message via the
    // Whapi.Cloud API
    // ==========================================

    static async Task SendWhatsAppMessage(
        string token,
        string to,
        string messageText)
    {
        var payload = new
        {
            to = to,
            body = messageText,
            no_link_preview = true
        };

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "https://gate.whapi.cloud/messages/text");

        request.Headers.Add("Authorization", $"Bearer {token}");

        request.Content = new StringContent(
            System.Text.Json.JsonSerializer.Serialize(payload),
            Encoding.UTF8,
            "application/json");

        try
        {
            var response = await httpClient.SendAsync(request);

            if (!response.IsSuccessStatusCode)
            {
                string responseBody = await response.Content.ReadAsStringAsync();
                Console.WriteLine($"WhatsApp send failed ({(int)response.StatusCode}): {responseBody}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"WhatsApp send error: {ex.Message}");
        }
    }

    // ==========================================
    // Get matching requests
    // ==========================================

    static async Task<List<RequestInfo>> GetRequests(
    IPage page,
    List<string> keywords,
    int maxMinutes)
    {
        var result = new List<RequestInfo>();

        // Each request is now an <li class="row-item"> inside <ol id="topics">
        var rows = page.Locator("ol#topics > li.row-item");

        try
        {
            await rows.First.WaitForAsync(new() { Timeout = 30000 });
            Console.WriteLine($"Rows before scroll: {await rows.CountAsync()}");
        }
        catch (PlaywrightException)
        {
            return result; // list did not load
        }
        await LoadMoreOnce(page);   // <-- add this line
        Console.WriteLine($"Rows after scroll: {await rows.CountAsync()}");
        int count = await rows.CountAsync();

        for (int i = 0; i < count; i++)
        {
            try
            {
                var row = rows.Nth(i);

                // Request title link
                var request = row.Locator("h3.topic-title a").First;

                // Publish time (NOT ".when-narrow", that one is the last activity)
                var time = row.Locator(".when-wide time").First;

                string timeText =
                    await time.GetAttributeAsync("datetime") ?? "";

                if (string.IsNullOrEmpty(timeText))
                    continue;

                // Example: 2026-12-20T17:32:51Z
                if (!DateTimeOffset.TryParse(
                        timeText,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal,
                        out DateTimeOffset requestTime))
                {
                    continue;
                }

                // Calculate request age
                double minutesAgo =
                    (DateTimeOffset.UtcNow - requestTime).TotalMinutes;

                // Time condition
                if (minutesAgo < 0 || minutesAgo >= maxMinutes)
                    continue;

                // Request name
                string name =
                    (await request.InnerTextAsync()).Trim();

                // Check keywords - an empty list means "match everything"
                bool hasKeyword = keywords.Count == 0 || keywords.Any(
                    keyword => name.Contains(
                        keyword,
                        StringComparison.OrdinalIgnoreCase
                    )
                );

                if (!hasKeyword)
                    continue;

                // Get request URL
                string href =
                    await request.GetAttributeAsync("href") ?? "";

                if (string.IsNullOrEmpty(href))
                    continue;

                // Convert relative URL to full URL
                string fullUrl = new Uri(
                    new Uri("https://khamsat.com"),
                    href
                ).ToString();

                result.Add(
                    new RequestInfo
                    {
                        Name = name,
                        Url = fullUrl,
                        MinutesAgo = minutesAgo,
                        PublishedAt = requestTime
                    }
                );
            }
            catch (PlaywrightException)
            {
                // Skip a row that fails instead of killing the whole scan
                continue;
            }
        }

        return result;
    }

    static async Task LoadMoreOnce(IPage page)
    {
        var rows = page.Locator("ol#topics > li.row-item");
        int before = await rows.CountAsync();
        if (before == 0) return;

        // One scroll to the bottom to trigger the next batch
        await page.EvaluateAsync("window.scrollTo(0, document.body.scrollHeight)");

        // Wait until new rows appear (max 5 seconds)
        try
        {
            await page.WaitForFunctionAsync(
                "n => document.querySelectorAll('ol#topics > li.row-item').length > n",
                before,
                new() { Timeout = 5000 });
        }
        catch (PlaywrightException)
        {
            // nothing new loaded, continue with what we have
        }
    }

}