using System.Collections.ObjectModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using WallArt.Models;
using WallArt.Services;
using WallArt.Services.Providers;

// Small self-contained test runner so the repo has no test-framework dependency.
// Run with: dotnet run --project tests/WallArt.Tests/WallArt.Tests.csproj -c Release
internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static async Task<int> Main()
    {
        await Run("Config.Validate clamps values and keeps midnight mode", TestConfigValidate);
        await Run("Orchestrator skips history and repeats", TestOrchestratorSkipsHistory);
        await Run("Orchestrator respects legacy and composite blacklist", TestOrchestratorBlacklist);
        await Run("Orchestrator skips excluded objects and portrait images", TestOrchestratorFilters);
        await Run("Orchestrator skips colourless, white-paper and extreme-ratio images", TestOrchestratorVisualFilters);
        await Run("Orchestrator promotes MET and AIC in weighted order", TestWeightedProviderOrder);
        await Run("Orchestrator skips visual duplicates using dHash", TestOrchestratorDuplicateHashes);
        await Run("Orchestrator honors vivid-color preference", TestOrchestratorVividPreference);
        await Run("AIC provider favours boosted, on-view, popular paintings", TestAicProviderWeights);
        await Run("AIC provider gently prefers dated artists", TestAicProviderPrefersDatedArtists);
        await Run("Cleveland provider uses highlights and falls back past history", TestClevelandHighlightsAndFallback);
        await Run("Orchestrator limits provider retries and cools down failures", TestOrchestratorRetryBudget);
        await Run("Scheduler restarts after Stop and schedules midnight", TestSchedulerLifecycle);
        await Run("ImageProcessing crops, pads, overlays text and matches target size", TestImageProcessing);
        await Run("UpdateService checks release, verifies checksum and downloads", TestUpdateService);

        Console.WriteLine($"\nTests: {_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task Run(string name, Func<Task> test)
    {
        try
        {
            await test();
            _passed++;
            Console.WriteLine($"PASS {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"FAIL {name}: {ex.Message}");
            Console.WriteLine(ex);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs, string failureMessage)
    {
        var start = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - start > timeoutMs)
                throw new TimeoutException(failureMessage);
            await Task.Delay(25);
        }
    }

    // ---------- Config ----------

    private static Task TestConfigValidate()
    {
        var config = new WallArtConfig
        {
            UpdateIntervalMinutes = 123,
            CacheBounds = 5000,
            BlacklistedArtworkIds = null!,
            ProviderToggles = null!,
            History = null!
        };
        config.Validate();
        Assert(config.UpdateIntervalMinutes == 60, "Unknown interval should fall back to 60 minutes.");
        Assert(config.CacheBounds == 1000, "CacheBounds should be clamped to 1000.");
        Assert(config.BlacklistedArtworkIds != null && config.ProviderToggles != null && config.History != null,
            "Null collections should be restored.");

        var dailyConfig = new WallArtConfig
        {
            UpdateIntervalMinutes = -1,
            History = Enumerable.Range(0, 150).Select(i => new ArtworkResult { Id = i.ToString() }).ToList()
        };
        dailyConfig.Validate();
        Assert(dailyConfig.UpdateIntervalMinutes == -1, "Midnight interval (-1) should be preserved.");
        Assert(dailyConfig.History.Count == WallArtConfig.MaxHistoryEntries, "History should be capped.");
        return Task.CompletedTask;
    }

    // ---------- Orchestrator ----------

    private static ArtworkResult MakeArt(string provider, string id, string title = "Test Painting", string medium = "Painting", string url = "https://example.test/image.png")
        => new()
        {
            ProviderName = provider,
            Id = id,
            Title = title,
            Artist = "Test Artist",
            Medium = medium,
            ImageUrl = url
        };

    private static byte[] MakePng(int width, int height)
        => MakeImageBytes(width, height, Color.CornflowerBlue, ImageFormat.Png);

    private static ArtProviderOrchestrator MakeOrchestrator(
        FakeConfig config,
        FakeLog log,
        IArtProvider[] providers,
        Func<HttpRequestMessage, HttpResponseMessage>? responder = null)
    {
        if (responder == null)
            responder = _ => ImageResponse(MakePng(1200, 800));

        var client = new HttpClient(new FakeHandler(responder));
        return new ArtProviderOrchestrator(providers, config, log, client);
    }

    private static HttpResponseMessage ImageResponse(byte[] bytes, string contentType = "image/png")
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static async Task TestOrchestratorSkipsHistory()
    {
        var config = new FakeConfig();
        config.Current.History = new List<ArtworkResult> { MakeArt("Museum A", "1") };
        var log = new FakeLog();
        var provider = new FakeProvider("Museum A", MakeArt("Museum A", "1"), MakeArt("Museum A", "2"));
        var orchestrator = MakeOrchestrator(config, log, new[] { provider });

        var result = await orchestrator.GetNextArtworkAsync();
        Assert(result.Metadata?.Id == "2", "Artwork already in history should be skipped.");
        Assert(provider.Calls == 2, $"Expected 2 provider calls, got {provider.Calls}.");
    }

    private static async Task TestOrchestratorBlacklist()
    {
        var config = new FakeConfig();
        config.Current.BlacklistedArtworkIds = new List<string> { "Museum A|42", "99" };
        var log = new FakeLog();

        var compositeProvider = new FakeProvider("Museum A",
            MakeArt("Museum A", "42"),
            MakeArt("Museum A", "43"));
        var compositeOrchestrator = MakeOrchestrator(config, log, new[] { compositeProvider });
        var compositeResult = await compositeOrchestrator.GetNextArtworkAsync();
        Assert(compositeResult.Metadata?.Id == "43", "Composite blacklist entry should block only that provider/id.");

        var legacyProvider = new FakeProvider("Museum B",
            MakeArt("Museum B", "99"),
            MakeArt("Museum B", "100"));
        var legacyOrchestrator = MakeOrchestrator(config, log, new[] { legacyProvider });
        var legacyResult = await legacyOrchestrator.GetNextArtworkAsync();
        Assert(legacyResult.Metadata?.Id == "100", "Legacy plain blacklist ID should still block by ID.");
    }

    private static async Task TestOrchestratorFilters()
    {
        var log = new FakeLog();
        var good = MakeArt("Museum A", "good", url: "https://example.test/landscape.png");

        // Excluded decorative object should be skipped for the next good painting.
        var vaseProvider = new FakeProvider("Museum A",
            MakeArt("Museum A", "vase", title: "Blue Vase"),
            good);
        var vaseResult = await MakeOrchestrator(new FakeConfig(), log, new[] { vaseProvider })
            .GetNextArtworkAsync();
        Assert(vaseResult.Metadata?.Id == "good", "Vase candidate should be skipped.");

        // Non-painting medium (e.g. a drawing returned by a museum) should have lower priority.
        var drawingProvider = new FakeProvider("Museum A",
            MakeArt("Museum A", "drawing", title: "Study", medium: "Charcoal drawing"),
            good);
        var drawingResult = await MakeOrchestrator(new FakeConfig(), log, new[] { drawingProvider })
            .GetNextArtworkAsync();
        Assert(drawingResult.Metadata?.Id == "good", "Drawing medium should be skipped.");

        // Portrait image bytes should be rejected when horizontal preference is enabled.
        var portraitProvider = new FakeProvider("Museum A",
            MakeArt("Museum A", "portrait", url: "https://example.test/portrait.png"),
            good);
        var portraitBytes = MakePng(800, 1200);
        var landscapeBytes = MakePng(1200, 800);
        var portraitResult = await MakeOrchestrator(new FakeConfig(), log, new[] { portraitProvider }, request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            return path.Contains("portrait") ? ImageResponse(portraitBytes) : ImageResponse(landscapeBytes);
        }).GetNextArtworkAsync();
        Assert(portraitResult.Metadata?.Id == "good", "Portrait image should be skipped.");

        // Low-resolution images should be skipped before they get stretched onto the desktop.
        var lowResProvider = new FakeProvider("Museum A",
            MakeArt("Museum A", "lowres", url: "https://example.test/lowres.png"),
            good);
        var lowResResult = await MakeOrchestrator(new FakeConfig(), log, new[] { lowResProvider }, request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            return path.Contains("lowres") ? ImageResponse(MakePng(400, 300)) : ImageResponse(landscapeBytes);
        }).GetNextArtworkAsync();
        Assert(lowResResult.Metadata?.Id == "good", "Low-resolution image should be skipped.");
    }

    private static byte[] MakePatternPng(int variant)
    {
        using var bmp = new Bitmap(1200, 800, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            if (variant == 1)
            {
                using var red = new SolidBrush(Color.FromArgb(220, 40, 40));
                using var blue = new SolidBrush(Color.FromArgb(30, 80, 220));
                using var yellow = new SolidBrush(Color.FromArgb(240, 210, 40));
                g.FillRectangle(red, 0, 0, 600, 800);
                g.FillRectangle(blue, 600, 0, 600, 800);
                g.FillRectangle(yellow, 200, 150, 300, 200);
            }
            else
            {
                using var green = new SolidBrush(Color.FromArgb(40, 180, 70));
                using var orange = new SolidBrush(Color.FromArgb(230, 120, 30));
                using var blue = new SolidBrush(Color.FromArgb(40, 60, 190));
                g.FillRectangle(green, 0, 0, 1200, 400);
                g.FillRectangle(orange, 0, 400, 1200, 400);
                g.FillRectangle(blue, 700, 200, 350, 450);
            }
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static byte[] MakeWhitePaperPng()
    {
        using var bmp = new Bitmap(1200, 800, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            using var brush = new SolidBrush(Color.CornflowerBlue);
            g.FillRectangle(brush, 500, 300, 200, 200);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static async Task TestOrchestratorVisualFilters()
    {
        var good = MakeArt("Museum A", "good", url: "https://example.test/landscape.png");
        var landscapeBytes = MakePng(1200, 800);
        var grayBytes = MakeImageBytes(1200, 800, Color.Gray, ImageFormat.Png);
        var paperBytes = MakeWhitePaperPng();
        var wideBytes = MakePng(4200, 900);

        var grayProvider = new FakeProvider("Museum A",
            MakeArt("Museum A", "gray", url: "https://example.test/gray.png"),
            good);
        var grayLog = new FakeLog();
        var grayResult = await MakeOrchestrator(new FakeConfig(), grayLog, new[] { grayProvider }, request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            return path.Contains("gray") ? ImageResponse(grayBytes) : ImageResponse(landscapeBytes);
        }).GetNextArtworkAsync();
        Assert(grayResult.Metadata?.Id == "good", "Colourless image should be skipped.");
        Assert(grayLog.Entries.Any(e => e.Message.Contains("colourless")), "Colourless rejection should be logged.");

        var paperProvider = new FakeProvider("Museum A",
            MakeArt("Museum A", "paper", url: "https://example.test/paper.png"),
            good);
        var paperLog = new FakeLog();
        var paperResult = await MakeOrchestrator(new FakeConfig(), paperLog, new[] { paperProvider }, request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            return path.Contains("paper") ? ImageResponse(paperBytes) : ImageResponse(landscapeBytes);
        }).GetNextArtworkAsync();
        Assert(paperResult.Metadata?.Id == "good", "White-paper image should be skipped.");
        Assert(paperLog.Entries.Any(e => e.Message.Contains("white paper")), "White-paper rejection should be logged.");

        var wideProvider = new FakeProvider("Museum A",
            MakeArt("Museum A", "wide", url: "https://example.test/wide.png"),
            good);
        var wideLog = new FakeLog();
        var wideResult = await MakeOrchestrator(new FakeConfig(), wideLog, new[] { wideProvider }, request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            return path.Contains("wide") ? ImageResponse(wideBytes) : ImageResponse(landscapeBytes);
        }).GetNextArtworkAsync();
        Assert(wideResult.Metadata?.Id == "good", "Extreme aspect-ratio image should be skipped.");
        Assert(wideLog.Entries.Any(e => e.Message.Contains("extreme aspect ratio")), "Aspect-ratio rejection should be logged.");
    }

    private static Task TestWeightedProviderOrder()
    {
        var providers = new IArtProvider[]
        {
            new WeightedFakeProvider("Metropolitan Museum of Art", 3),
            new WeightedFakeProvider("Art Institute of Chicago", 3),
            new WeightedFakeProvider("Cleveland Museum of Art", 1),
            new WeightedFakeProvider("Victoria and Albert Museum", 1)
        };

        const int iterations = 4000;
        var favoredFirst = 0;
        for (var i = 0; i < iterations; i++)
        {
            var order = ArtProviderOrchestrator.OrderProvidersForSelection(providers);
            Assert(order.Count == providers.Length, "Weighted ordering must keep every provider.");
            var first = order[0].ProviderName;
            if (first is "Metropolitan Museum of Art" or "Art Institute of Chicago")
                favoredFirst++;
        }

        // Weights 3/3/1/1 should give MET+AIC ~75% of first picks.
        var ratio = (double)favoredFirst / iterations;
        Assert(ratio > 0.65, $"MET+AIC were first only {ratio:P0} of the time; expected roughly 75%.");
        return Task.CompletedTask;
    }

    private static async Task TestOrchestratorDuplicateHashes()
    {
        var pattern1 = MakePatternPng(1);
        var pattern2 = MakePatternPng(2);
        var config = new FakeConfig();
        var first = await MakeOrchestrator(config, new FakeLog(), new[]
        {
            new FakeProvider("Museum A", MakeArt("Museum A", "first", url: "https://example.test/p1.png"))
        }, _ => ImageResponse(pattern1)).GetNextArtworkAsync();

        Assert(first.Metadata?.Id == "first", "First pattern image should be accepted.");
        Assert(first.Metadata != null && first.Metadata.ImageHash.Length == 16,
            "Visual hash should be computed and stored on the artwork.");

        config.Current.History = new List<ArtworkResult> { first.Metadata! };
        var duplicate = MakeArt("Museum B", "duplicate", url: "https://example.test/dup.png");
        var different = MakeArt("Museum B", "different", url: "https://example.test/diff.png");
        var log = new FakeLog();
        var result = await MakeOrchestrator(config, log, new[]
        {
            new FakeProvider("Museum B", duplicate, different)
        }, request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            return ImageResponse(path.Contains("dup") ? pattern1 : pattern2);
        }).GetNextArtworkAsync();

        Assert(result.Metadata?.Id == "different", "Visually duplicate artwork should be skipped.");
        Assert(log.Entries.Any(e => e.Message.Contains("visually similar")), "Duplicate rejection should be logged.");
    }

    private static async Task TestOrchestratorVividPreference()
    {
        var good = MakeArt("Museum A", "good", url: "https://example.test/good.png");
        var dark = MakeArt("Museum A", "dark", url: "https://example.test/dark.png");
        var darkBytes = MakeImageBytes(1200, 800, Color.FromArgb(45, 32, 20), ImageFormat.Png);
        var goodBytes = MakePatternPng(1);

        // Default config allows muted/dark paintings.
        var defaultResult = await MakeOrchestrator(new FakeConfig(), new FakeLog(), new[]
        {
            new FakeProvider("Museum A", dark, good)
        }, request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            return path.Contains("dark") ? ImageResponse(darkBytes) : ImageResponse(goodBytes);
        }).GetNextArtworkAsync();
        Assert(defaultResult.Metadata?.Id == "dark", "Muted artwork should be allowed by default.");

        // Opt-in vivid preference retries with the next candidate.
        var vividConfig = new FakeConfig();
        vividConfig.Current.PreferVividColors = true;
        var vividLog = new FakeLog();
        var vividResult = await MakeOrchestrator(vividConfig, vividLog, new[]
        {
            new FakeProvider("Museum A", dark, good)
        }, request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            return path.Contains("dark") ? ImageResponse(darkBytes) : ImageResponse(goodBytes);
        }).GetNextArtworkAsync();
        Assert(vividResult.Metadata?.Id == "good", "Low-vividness image should be skipped when enabled.");
        Assert(vividLog.Entries.Any(e => e.Message.Contains("low-vividness")), "Vividness rejection should be logged.");
    }

    private static async Task TestAicProviderWeights()
    {
        const string json = """
        {
          "data": [
            {
              "title": "Plain Painting", "image_id": "plain-id", "artist_title": "Unknown Artist",
              "is_public_domain": true, "artwork_type_title": "Painting",
              "is_on_view": false, "is_boosted": false, "pageviews": 0
            },
            {
              "title": "Famous Painting", "image_id": "famous-id", "artist_title": "Claude Monet",
              "is_public_domain": true, "artwork_type_title": "Painting",
              "is_on_view": true, "is_boosted": true, "pageviews": 1000000
            }
          ]
        }
        """;
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        using var client = new HttpClient(handler);
        var provider = new ArtInstituteOfChicagoProvider(new FakeLog(), client);

        int famous = 0, plain = 0;
        for (var i = 0; i < 60; i++)
        {
            var result = await provider.FetchHorizontalArtworkAsync();
            if (result.Id == "famous-id") famous++;
            else if (result.Id == "plain-id") plain++;
        }

        Assert(famous > plain * 3, $"Boosted/on-view painting should dominate; got famous={famous}, plain={plain}.");
    }

    private static async Task TestAicProviderPrefersDatedArtists()
    {
        const string json = """
        {
          "data": [
            {
              "title": "Undated", "image_id": "undated-id", "artist_title": "Artist A", "artist_display": "Artist A",
              "is_public_domain": true, "artwork_type_title": "Painting",
              "is_on_view": false, "is_boosted": false, "pageviews": 0, "colorfulness": 0
            },
            {
              "title": "Dated", "image_id": "dated-id", "artist_title": "Artist B",
              "artist_display": "Artist B (1800–1880)", "is_public_domain": true,
              "artwork_type_title": "Painting", "is_on_view": false, "is_boosted": false,
              "pageviews": 0, "colorfulness": 0
            }
          ]
        }
        """;
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        using var client = new HttpClient(handler);
        var provider = new ArtInstituteOfChicagoProvider(new FakeLog(), client);

        int dated = 0, undated = 0;
        for (var i = 0; i < 120; i++)
        {
            var result = await provider.FetchHorizontalArtworkAsync();
            if (result.Id == "dated-id") dated++;
            else if (result.Id == "undated-id") undated++;
        }

        Assert(dated > undated, $"Dated artist should be favoured; got dated={dated}, undated={undated}.");
    }

    private static async Task TestClevelandHighlightsAndFallback()
    {
        const string highlightData = """
        {"data":[{"id":1,"title":"Highlight","creators":[{"description":"Dated Artist","birth_year":"1800","death_year":"1880"}],"creation_date":"1850","technique":"Oil on canvas","images":{"print":{"url":"https://example.test/highlight.jpg"}}}]}
        """;
        const string generalData = """
        {"data":[{"id":2,"title":"General","creators":[{"description":"Other Artist","birth_year":"1820","death_year":"1890"}],"creation_date":"1870","technique":"Oil on canvas","images":{"print":{"url":"https://example.test/general.jpg"}}}]}
        """;

        // Every response carries both "info" (count request) and "data" (artwork request),
        // because a random skip of 0 can make the artwork URL look like the count URL.
        var highlightResponse = highlightData.Replace("{\"data\":", "{\"info\":{\"total\":1},\"data\":");
        var generalResponse = generalData.Replace("{\"data\":", "{\"info\":{\"total\":2},\"data\":");
        bool sawHighlight = false, sawGeneral = false;
        var handler = new FakeHandler(request =>
        {
            var url = request.RequestUri?.ToString() ?? "";
            var isHighlight = url.Contains("highlight=1");
            if (isHighlight) sawHighlight = true;
            else sawGeneral = true;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(isHighlight ? highlightResponse : generalResponse, Encoding.UTF8, "application/json")
            };
        });

        using var client = new HttpClient(handler);
        var config = new FakeConfig();
        config.Current.History = new List<ArtworkResult> { new() { Id = "1" } };
        var provider = new ClevelandMuseumOfArtProvider(client, new FakeLog(), config);

        for (var i = 0; i < 30; i++)
        {
            var result = await provider.FetchHorizontalArtworkAsync();
            Assert(result.Id == "2", "Cleveland should fall back to the general pool when highlights are already seen.");
        }

        Assert(sawHighlight && sawGeneral, "Cleveland should use both the highlight pool and the general fallback.");
    }

    private static async Task TestOrchestratorRetryBudget()
    {
        var config = new FakeConfig();
        var log = new FakeLog();
        var provider = new FakeProviderName("Broken") { AlwaysFail = true };
        var orchestrator = MakeOrchestrator(config, log, new[] { provider });

        var result = await orchestrator.GetNextArtworkAsync();
        Assert(result.Metadata == null && result.ImageBytes == null, "All failures should return nulls.");
        Assert(provider.Calls == 2, $"Provider should be called exactly 2 times, got {provider.Calls}.");

        // A failed provider enters a cooldown and must not be retried on the next update.
        var second = await orchestrator.GetNextArtworkAsync();
        Assert(second.Metadata == null, "Cooling-down provider should not return artwork.");
        Assert(provider.Calls == 2, $"Provider should not be called during cooldown, got {provider.Calls} calls.");
        Assert(log.Entries.Any(e => e.Message.Contains("cooling down", StringComparison.OrdinalIgnoreCase)),
            "Cooldown should be logged.");
    }

    // ---------- Scheduler ----------

    private static async Task TestSchedulerLifecycle()
    {
        var log = new FakeLog();
        int count = 0;

        using (var scheduler = new SmartScheduler(
                   async () => { Interlocked.Increment(ref count); await Task.CompletedTask; },
                   TimeSpan.FromMilliseconds(120),
                   log))
        {
            scheduler.Start();
            await WaitUntil(() => Volatile.Read(ref count) >= 1, 2000, "Scheduler did not fire after Start.");

            scheduler.Stop();
            await Task.Delay(200);
            var afterStop = Volatile.Read(ref count);
            await Task.Delay(350);
            Assert(Volatile.Read(ref count) == afterStop, "Scheduler should not fire while stopped.");

            scheduler.Start();
            await WaitUntil(() => Volatile.Read(ref count) > afterStop, 2000, "Scheduler did not restart after Stop.");
        }

        using (var midnight = new SmartScheduler(() => Task.CompletedTask, TimeSpan.FromTicks(-1), log))
        {
            midnight.Start();
            var next = midnight.NextRunTime;
            Assert(next > DateTime.Now, "Midnight schedule should be in the future.");
            Assert(next.Date == DateTime.Now.Date.AddDays(1), "Midnight schedule should point to tomorrow.");
            Assert(next.Hour == 0 && next.Minute == 0 && next.Second == 0, "Midnight next run should be 00:00:00.");
        }

        await Task.CompletedTask;
    }

    // ---------- Image processing ----------

    private static byte[] MakeImageBytes(int width, int height, Color color, ImageFormat format)
    {
        using var bmp = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(color);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, format);
        return ms.ToArray();
    }

    private static async Task TestImageProcessing()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WallArtTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var log = new FakeLog();
            var config = new FakeConfig();

            using var service = new ImageProcessingService(log, config, tempDir, 3840, 2160);

            var landscapeBytes = MakeImageBytes(800, 500, Color.CornflowerBlue, ImageFormat.Jpeg);
            var landscapeMeta = new ArtworkResult
            {
                Id = "landscape-test",
                Title = "A Long Painting Title That Should Wrap Over Multiple Lines Nicely",
                Artist = "Test Artist",
                ProviderName = "Test Museum"
            };
            var landscapePath = await service.ProcessAndSaveArtworkAsync(landscapeBytes, landscapeMeta, default, showText: true);
            Assert(File.Exists(landscapePath), "Landscape output file was not created.");
            using (var img = Image.FromFile(landscapePath))
            {
                Assert(img.Width == 3840 && img.Height == 2160, $"Expected 3840x2160, got {img.Width}x{img.Height}.");
            }
            Assert(log.Entries.All(e => !e.Message.Contains("Could not draw")),
                "Text overlay should not fail on the embedded font.");

            var portraitBytes = MakeImageBytes(400, 600, Color.IndianRed, ImageFormat.Jpeg);
            var portraitMeta = new ArtworkResult { Id = "portrait-test", Title = "Portrait", Artist = "Artist", ProviderName = "Museum" };
            var portraitPath = await service.ProcessAndSaveArtworkAsync(portraitBytes, portraitMeta, default, showText: false);
            using (var bmp = new Bitmap(portraitPath))
            {
                Assert(bmp.Width == 3840 && bmp.Height == 2160, "Portrait output should use target dimensions.");
                var corner = bmp.GetPixel(10, 10);
                Assert(corner.R < 20 && corner.G < 20 && corner.B < 20, "Portrait image should be letterboxed on black.");
            }

            // A smaller screen target should produce a smaller file instead of always 4K.
            using var service1080 = new ImageProcessingService(log, config, tempDir, 1920, 1080);
            var smallMeta = new ArtworkResult { Id = "small-target", Title = "Small", Artist = "Artist", ProviderName = "Museum" };
            var smallPath = await service1080.ProcessAndSaveArtworkAsync(landscapeBytes, smallMeta, default, showText: false);
            using (var img = Image.FromFile(smallPath))
            {
                Assert(img.Width == 1920 && img.Height == 1080, $"Expected 1920x1080, got {img.Width}x{img.Height}.");
            }

            // Multi-monitor renders can request a specific target resolution per call.
            var perMonitorPath = await service1080.ProcessAndSaveArtworkAsync(
                landscapeBytes, smallMeta, default, showText: false, targetWidth: 2560, targetHeight: 1440);
            using (var img = Image.FromFile(perMonitorPath))
            {
                Assert(img.Width == 2560 && img.Height == 1440,
                    $"Expected per-monitor 2560x1440, got {img.Width}x{img.Height}.");
            }
            Assert(perMonitorPath != smallPath, "Per-monitor output should use a distinct filename.");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ---------- Update service ----------

    private static async Task TestUpdateService()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WallArtUpdateTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var installerBytes = Encoding.UTF8.GetBytes("fake installer payload");
            var hash = Convert.ToHexString(SHA256.HashData(installerBytes)).ToLowerInvariant();
            var releaseJson = $$"""
            {
              "tag_name": "v2.0.0",
              "draft": false,
              "prerelease": false,
              "assets": [
                { "name": "WallArt.exe", "browser_download_url": "https://example.test/WallArt.exe" },
                { "name": "WallArt_v2.0.0_Setup.exe", "browser_download_url": "https://example.test/WallArt_v2.0.0_Setup.exe", "digest": "sha256:{{hash}}" }
              ]
            }
            """;

            var log = new FakeLog();
            var handler = new FakeHandler(request =>
            {
                var uri = request.RequestUri?.ToString() ?? "";
                if (uri.Contains("api.github.com"))
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(releaseJson, Encoding.UTF8, "application/json")
                    };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(installerBytes)
                };
            });

            using var client = new HttpClient(handler);
            var service = new UpdateService(client, log, tempDir);

            Assert(UpdateService.TryParseVersion("v1.6.1", out var parsed) && parsed == new Version(1, 6, 1, 0), "Version parser failed.");
            Assert(!UpdateService.TryParseVersion("not-a-version", out _), "Invalid version should not parse.");

            var noUpdate = await service.CheckForUpdateAsync(new Version(2, 0, 0));
            Assert(noUpdate == null, "Same version should not be reported as an update.");

            var update = await service.CheckForUpdateAsync(new Version(1, 6, 1));
            Assert(update != null, "Newer release should be found.");
            Assert(update!.TagName == "v2.0.0", "Wrong release tag.");
            Assert(update.AssetName == "WallArt_v2.0.0_Setup.exe", "Wrong installer asset selected.");
            Assert(!string.IsNullOrEmpty(update.Sha256), "Digest should be parsed.");

            var downloaded = await service.DownloadUpdateAsync(update);
            Assert(File.Exists(downloaded), "Installer was not saved.");
            Assert(File.ReadAllBytes(downloaded).SequenceEqual(installerBytes), "Downloaded bytes differ.");
            Assert(!File.Exists(downloaded + ".part"), "Partial file should be cleaned up.");
            File.Delete(downloaded);

            var badDigestUpdate = update with { Sha256 = new string('0', 64) };
            var threw = false;
            try
            {
                await service.DownloadUpdateAsync(badDigestUpdate);
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }
            Assert(threw, "Checksum mismatch should fail the update.");
            Assert(!File.Exists(downloaded) && !File.Exists(downloaded + ".part"), "Bad download should not leave files behind.");

            Assert(!service.WasRecentlyAttempted(new Version(2, 0, 0)), "Attempt marker should not exist yet.");
            service.MarkAttempt(new Version(2, 0, 0));
            Assert(service.WasRecentlyAttempted(new Version(2, 0, 0)), "Attempt marker should block repeated installs.");
            Assert(!service.WasRecentlyAttempted(new Version(2, 0, 1)), "Other versions should not be blocked.");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ---------- Test doubles ----------

    private sealed class FakeLog : ILogService
    {
        public ObservableCollection<string> Logs { get; } = new();
        public string LogFilePath => "test.log";
        public List<(string Level, string Message)> Entries { get; } = new();

        public void Log(string message) => LogInfo(message);
        public void LogInfo(string message) => Entries.Add(("INFO", message));
        public void LogWarning(string message, Exception? exception = null) => Entries.Add(("WARN", message));
        public void LogError(string message, Exception? exception = null) => Entries.Add(("ERROR", message));
    }

    private sealed class FakeConfig : IConfigurationService
    {
        public WallArtConfig Current { get; set; } = new();
        public string? ConfigLoadWarning => null;
        public void Update(Action<WallArtConfig> updateAction) => updateAction(Current);
    }

    private sealed class FakeProvider : IArtProvider
    {
        private readonly Queue<ArtworkResult> _queue;
        public string ProviderName { get; }
        public int Calls { get; private set; }

        public FakeProvider(string name, params ArtworkResult[] results)
        {
            ProviderName = name;
            _queue = new Queue<ArtworkResult>(results);
        }

        public Task<ArtworkResult> FetchHorizontalArtworkAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            if (_queue.Count == 0)
                throw new Exception("No more fake artworks.");
            return Task.FromResult(_queue.Dequeue());
        }
    }

    private sealed class WeightedFakeProvider : IArtProvider
    {
        public string ProviderName { get; }
        public int SelectionWeight { get; }

        public WeightedFakeProvider(string name, int weight)
        {
            ProviderName = name;
            SelectionWeight = weight;
        }

        public Task<ArtworkResult> FetchHorizontalArtworkAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(MakeArt(ProviderName, "1"));
    }

    private sealed class FakeProviderName : IArtProvider
    {
        public bool AlwaysFail { get; init; }
        public string ProviderName { get; }
        public int Calls { get; private set; }

        public FakeProviderName(string name) => ProviderName = name;

        public Task<ArtworkResult> FetchHorizontalArtworkAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            if (AlwaysFail) throw new Exception("Simulated provider failure.");
            return Task.FromResult(MakeArt(ProviderName, "1"));
        }
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }
}
