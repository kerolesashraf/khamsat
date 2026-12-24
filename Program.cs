
using Microsoft.Extensions.Configuration;
using Microsoft.Playwright;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;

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

// Holds sent requests and the consecutive page-loading failure count.
class AppState
{
    public List<SentRequest> SentRequests { get; set; } = new();
    public int ConsecutiveFailures { get; set; }
}

class Settings
{
    public List<string> Keywords { get; set; } = new();
    public int MaxMinutes { get; set; }
    public int MaxConsecutiveFailures { get; set; }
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
    // Main - runs the scanning cycle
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

        // Load sent requests and failure counter from the same JSON file.
        AppState state = LoadAppState(sentRequestsFilePath);

        while (true)
        {
            // Navigate to the requests page.
            bool navigationSucceeded = await GoToRequestsPage(page);

            if (!navigationSucceeded)
            {
                await RegisterScanFailure(state, settings);
            }
            else
            {
                // Read requests and check whether the requests list loaded.
                var scanResult = await GetRequests(
                    page,
                    settings.Keywords,
                    settings.MaxMinutes
                );

                if (!scanResult.PageLoaded)
                {
                    await RegisterScanFailure(state, settings);
                }
                else
                {
                    // A successful page load resets the consecutive failure count.
                    if (state.ConsecutiveFailures > 0)
                    {
                        state.ConsecutiveFailures = 0;
                        SaveAppState(sentRequestsFilePath, state);

                        Console.WriteLine("Page loaded successfully. Failure counter reset.");
                    }

                    List<RequestInfo> requests = scanResult.Requests;

                    Console.WriteLine($"Found {requests.Count} matching requests.");
                    Console.WriteLine("================================");

                    if (requests.Count > 0)
                    {
                        await ProcessRequests(requests, settings, state);
                    }

                    // Remove sent requests older than MaxMinutes.
                    int countBeforeCleanup = state.SentRequests.Count;

                    state.SentRequests = state.SentRequests
                        .Where(sent =>
                            (DateTimeOffset.UtcNow - sent.PublishedAt).TotalMinutes
                            < settings.MaxMinutes)
                        .ToList();

                    int removedCount = countBeforeCleanup - state.SentRequests.Count;

                    if (removedCount > 0)
                    {
                        Console.WriteLine(
                            $"Removed {removedCount} expired entries from sent-requests list."
                        );
                    }

                    SaveAppState(sentRequestsFilePath, state);

                    Console.WriteLine(
                        $"Sent-requests file now has {state.SentRequests.Count} entries."
                    );
                }
            }

            // Wait before starting the next scan.
            Console.WriteLine(
                $"Waiting {settings.ScanIntervalSeconds} seconds before the next scan..."
            );
            Console.WriteLine();

            await Task.Delay(TimeSpan.FromSeconds(settings.ScanIntervalSeconds));
        }
    }

    // ==========================================
    // Navigate to the Khamsat requests page
    // ==========================================

    static async Task<bool> GoToRequestsPage(IPage page)
    {
        try
        {
            await page.GotoAsync(
                "https://khamsat.com/community/requests",
                new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = 30000
                }
            );

            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Page navigation failed: {ex.Message}");
            return false;
        }
    }

    // ==========================================
    // Launch Chromium and return the page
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
    // Load application state from JSON.
    // Supports the old JSON array format too.
    // ==========================================

    static AppState LoadAppState(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return new AppState();
        }

        string json = File.ReadAllText(filePath);

        using JsonDocument document = JsonDocument.Parse(json);

        // Old file format: a JSON array containing sent requests only.
        if (document.RootElement.ValueKind == JsonValueKind.Array)
        {
            var oldRequests =
                JsonSerializer.Deserialize<List<SentRequest>>(json);

            return new AppState
            {
                SentRequests = oldRequests ?? new List<SentRequest>(),
                ConsecutiveFailures = 0
            };
        }

        // New file format: an object containing requests and failure counter.
        var state = JsonSerializer.Deserialize<AppState>(json);

        return state ?? new AppState();
    }

    // ==========================================
    // Save sent requests and failure counter
    // into the same JSON file.
    // ==========================================

    static void SaveAppState(string filePath, AppState state)
    {
        string json = JsonSerializer.Serialize(
            state,
            new JsonSerializerOptions { WriteIndented = true }
        );

        File.WriteAllText(filePath, json);
    }

    // ==========================================
    // Register a page-loading failure.
    // Send a WhatsApp alert when the configured
    // maximum number of consecutive failures is reached.
    // ==========================================

    static async Task RegisterScanFailure(AppState state, Settings settings)
    {
        state.ConsecutiveFailures++;

        Console.WriteLine(
            "Internet connection is weak. Retrying on next scan..."
        );

        Console.WriteLine(
            $"Consecutive loading failures: {state.ConsecutiveFailures}"
        );

        // Save the counter immediately after every failure.
        SaveAppState(sentRequestsFilePath, state);

        if (state.ConsecutiveFailures >= settings.MaxConsecutiveFailures)
        {
            string alertMessage =
                $"تنبيه: فشل تحميل صفحة طلبات خمسات {state.ConsecutiveFailures} مرات متتالية.\n\n" +
                "من فضلك اتأكد من اتصال الإنترنت.";

            Console.WriteLine("Maximum failures reached. Sending WhatsApp alert...");

            // Attempt to send the alert.
            await SendWhatsAppMessage(
                settings.WhapiToken,
                settings.WhatsappTo,
                alertMessage
            );

            // Start a new failure-count cycle after the alert attempt.
            state.ConsecutiveFailures = 0;
            SaveAppState(sentRequestsFilePath, state);
        }
    }

    // ==========================================
    // Reverse a string for display only.
    // Used to help CMD display Arabic correctly.
    // ==========================================

    static string ReverseForConsole(string text)
    {
        char[] chars = text.ToCharArray();
        Array.Reverse(chars);
        return new string(chars);
    }

    // ==========================================
    // Process matching requests.
    // A request is saved only after WhatsApp
    // confirms that the message was sent successfully.
    // ==========================================

    static async Task ProcessRequests(
        List<RequestInfo> requests,
        Settings settings,
        AppState state)
    {
        foreach (var request in requests)
        {
            bool alreadySent = state.SentRequests.Any(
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

            bool messageSent = await SendWhatsAppMessage(
                settings.WhapiToken,
                settings.WhatsappTo,
                messageText
            );

            // Do not save the request if WhatsApp sending failed.
            // It will be available for another attempt in the next scan.
            if (!messageSent)
            {
                Console.WriteLine(
                    "WhatsApp message was not sent. Request will be retried."
                );

                continue;
            }

            // Save the request only after successful sending.
            state.SentRequests.Add(new SentRequest
            {
                Url = request.Url,
                PublishedAt = request.PublishedAt
            });

            SaveAppState(sentRequestsFilePath, state);

            Console.WriteLine("Done: WhatsApp message sent.");
            Console.WriteLine("================================");
        }
    }

    // ==========================================
    // Send a WhatsApp text message via Whapi.Cloud.
    // Returns true only when the API responds
    // with a successful HTTP status code.
    // ==========================================

    static async Task<bool> SendWhatsAppMessage(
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
            "https://gate.whapi.cloud/messages/text"
        );

        request.Headers.Add("Authorization", $"Bearer {token}");

        request.Content = new StringContent(
            JsonSerializer.Serialize(payload),
            Encoding.UTF8,
            "application/json"
        );

        try
        {
            using var response = await httpClient.SendAsync(request);

            if (!response.IsSuccessStatusCode)
            {
                string responseBody =
                    await response.Content.ReadAsStringAsync();

                Console.WriteLine(
                    $"WhatsApp send failed ({(int)response.StatusCode}): {responseBody}"
                );

                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"WhatsApp send error: {ex.Message}");
            return false;
        }
    }

    // ==========================================
    // Get matching requests.
    // PageLoaded indicates whether the requests
    // list itself appeared successfully.
    // ==========================================

    static async Task<(List<RequestInfo> Requests, bool PageLoaded)> GetRequests(
        IPage page,
        List<string> keywords,
        int maxMinutes)
    {
        var result = new List<RequestInfo>();

        var requestsList = page.Locator("ol#requests");
        var rows = page.Locator("ol#requests > li.row-item");

        try
        {
            // Wait for the requests list, even if it contains zero rows.
            await requestsList.WaitForAsync(new()
            {
                State = WaitForSelectorState.Attached,
                Timeout = 30000
            });

            Console.WriteLine($"Rows before scroll: {await rows.CountAsync()}");
        }
        catch (PlaywrightException)
        {
            return (result, false);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error while loading requests list: {ex.Message}");
            return (result, false);
        }

        // Try loading one more batch of requests.
        await LoadMoreOnce(page);

        try
        {
            Console.WriteLine($"Rows after scroll: {await rows.CountAsync()}");

            int count = await rows.CountAsync();

            for (int i = 0; i < count; i++)
            {
                try
                {
                    var row = rows.Nth(i);

                    // Request title link.
                    var request = row.Locator("h3.row-name.topic-title a").First;

                    // Original publish time.
                    var time = row.Locator("p.meta time").First;

                    string timeText =
                        await time.GetAttributeAsync("datetime") ?? "";

                    if (string.IsNullOrEmpty(timeText))
                        continue;

                    if (!DateTimeOffset.TryParse(
                            timeText,
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal,
                            out DateTimeOffset requestTime))
                    {
                        continue;
                    }

                    double minutesAgo =
                        (DateTimeOffset.UtcNow - requestTime).TotalMinutes;

                    if (minutesAgo < 0 || minutesAgo >= maxMinutes)
                        continue;

                    string name =
                        (await request.InnerTextAsync()).Trim();

                    bool hasKeyword = keywords.Count == 0 || keywords.Any(
                        keyword => name.Contains(
                            keyword,
                            StringComparison.OrdinalIgnoreCase
                        )
                    );

                    if (!hasKeyword)
                        continue;

                    string href =
                        await request.GetAttributeAsync("href") ?? "";

                    if (string.IsNullOrEmpty(href))
                        continue;

                    string fullUrl = new Uri(
                        new Uri("https://khamsat.com"),
                        href
                    ).ToString();

                    result.Add(new RequestInfo
                    {
                        Name = name,
                        Url = fullUrl,
                        MinutesAgo = minutesAgo,
                        PublishedAt = requestTime
                    });
                }
                catch (PlaywrightException)
                {
                    continue;
                }
            }

            return (result, true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error while reading requests: {ex.Message}");
            return (result, false);
        }
    }

    // ==========================================
    // Scroll once to load more requests.
    // Failure to load an additional batch does not
    // mean the main requests page failed to load.
    // ==========================================

    static async Task LoadMoreOnce(IPage page)
    {
        try
        {
            var rows = page.Locator("ol#requests > li.row-item");

            int before = await rows.CountAsync();

            if (before == 0)
                return;

            await page.EvaluateAsync(
                "window.scrollTo(0, document.body.scrollHeight)"
            );

            try
            {
                await page.WaitForFunctionAsync(
                    "n => document.querySelectorAll('ol#requests > li.row-item').length > n",
                    before,
                    new() { Timeout = 5000 }
                );
            }
            catch (PlaywrightException)
            {
                // No additional requests were loaded.
            }
        }
        catch (PlaywrightException)
        {
            // Ignore scroll errors and continue with available rows.
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Load more error: {ex.Message}");
        }
    }
}
