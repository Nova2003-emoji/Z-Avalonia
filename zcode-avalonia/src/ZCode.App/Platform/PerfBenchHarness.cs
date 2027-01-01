using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia.Controls;
using ZCode.App.Composition;
using ZCode.Controls.Preview;
using ZCode.Domain.Preview;
using ZCode.Host.Host;
using ZCode.ViewModels.Shell;

#if ZCODE_DEV_HARNESS

namespace ZCode.App.Platform;

/// <summary>
/// Reproducible in-app performance baseline harness driven by <c>ZCODE_PERF_BENCH=1</c>
/// and <c>ZCODE_PERF_SCENARIO</c> (<c>cold_idle</c>, <c>history_stream</c>,
/// <c>session_switch</c>, <c>multi_workspace</c>). Writes a plain <c>key=value</c> report
/// (zero JSON reflection, 100% NativeAOT clean). Inactive unless <c>ZCODE_PERF_BENCH=1</c>.
/// </summary>
public static class PerfBenchHarness
{
    public static bool Enabled =>
        string.Equals(Environment.GetEnvironmentVariable("ZCODE_PERF_BENCH"), "1", StringComparison.Ordinal);

    public static async Task RunAsync(MainViewModel viewModel, AppComposition? composition, Window window)
    {
        var scenario = (Environment.GetEnvironmentVariable("ZCODE_PERF_SCENARIO") ?? "cold_idle").Trim().ToLowerInvariant();
        var report = new StringBuilder();

        void Record(string key, object? value)
        {
            var text = value switch
            {
                null => "null",
                bool b => b ? "true" : "false",
                double d => d.ToString("F3", CultureInfo.InvariantCulture),
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString() ?? string.Empty,
            };
            report.AppendLine($"{key}={text}");
            Console.Error.WriteLine($"[bench] {key}={text}");
        }

        try
        {
            if (viewModel.IsBusy)
                await WaitAsync(() => !viewModel.IsBusy, TimeSpan.FromSeconds(60));

            Record("scenario", scenario);
            Record("connected", viewModel.IsConnected);
            Record("is_mock", viewModel.IsMock);
            Record("transport", viewModel.TransportLabel);
            Record("interactive_ms", StartupProbe.ElapsedMs);

            switch (scenario)
            {
                case "cold_idle":
                    await RunColdIdleAsync(viewModel, composition, Record);
                    break;
                case "history_stream":
                    await RunHistoryAndStreamingAsync(viewModel, composition, Record);
                    break;
                case "session_switch":
                    await RunSessionSwitchAsync(viewModel, composition, Record);
                    break;
                case "multi_workspace":
                    await RunMultiWorkspaceReapAsync(viewModel, composition, Record);
                    break;
                case "html_preview":
                    await RunHtmlPreviewBenchAsync(viewModel, composition, Record);
                    break;
                default:
                    Record("error", $"unknown_scenario:{scenario}");
                    break;
            }

            if (composition?.Transport is InProcessHostTransport inproc)
            {
                Record("inproc.peak_incoming_queue", inproc.PeakIncomingQueueDepth);
                Record("inproc.peak_inflight", inproc.PeakInFlightCount);
            }

            if (composition is not null)
            {
                var cache = composition.Sessions.GetCacheStats();
                Record("cache.subscribed", cache.SubscribedCount);
                Record("cache.row_parts", cache.RowPartMapCount);
                Record("cache.log_epochs", cache.LogEpochCount);
            }

            Record("ok", true);
        }
        catch (Exception ex)
        {
            Record("ok", false);
            Record("fatal", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            var reportPath = Environment.GetEnvironmentVariable("ZCODE_PERF_REPORT");
            if (!string.IsNullOrWhiteSpace(reportPath))
            {
                var dir = Path.GetDirectoryName(reportPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(reportPath, report.ToString(), Encoding.UTF8);
            }

            window.Close();
        }
    }

    private static async Task RunHtmlPreviewBenchAsync(
        MainViewModel viewModel,
        AppComposition? composition,
        Action<string, object?> record)
    {
        var manager = HtmlPreviewRuntime.Manager;
        var server = composition?.HtmlPreviewServer;
        if (manager is null || server is null)
        {
            record("error", "html_preview_runtime_missing");
            return;
        }

        // Phase 0: idle state before any HTML preview
        record("html.idle_has_backend", manager.HasActiveBackend);
        record("html.idle_server_running", server.IsRunning);
        Console.Error.WriteLine("[bench-phase] idle");
        await Task.Delay(1200);

        var tempDir = Path.Combine(Path.GetTempPath(), "zcode-html-bench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            const string css = "body{font-family:system-ui;margin:24px;background:#111;color:#eee}.card{padding:16px;border-radius:10px;border:1px solid #333}";
            const string html1 = "<!doctype html><html><head><meta charset='utf-8'><link rel='stylesheet' href='style.css'></head><body><div class='card'><h1 id='t'>Page 1</h1><script>document.getElementById('t').textContent='Page 1 JS OK';</script></div></body></html>";
            const string html2 = "<!doctype html><html><head><meta charset='utf-8'><link rel='stylesheet' href='style.css'></head><body><div class='card'><h1>Page 2</h1><svg width='240' height='60'><rect width='240' height='60' rx='8' fill='#3b82f6'/></svg><canvas id='c' width='240' height='40'></canvas><script>const ctx=document.getElementById('c').getContext('2d');ctx.fillStyle='#22c55e';ctx.fillRect(0,0,240,40);</script></div></body></html>";
            await File.WriteAllTextAsync(Path.Combine(tempDir, "style.css"), css);
            await File.WriteAllTextAsync(Path.Combine(tempDir, "page1.html"), html1);
            await File.WriteAllTextAsync(Path.Combine(tempDir, "page2.html"), html2);

            // Micro-benchmark: loopback static server publish + 50 warm HTTP GETs
            var swPub = Stopwatch.StartNew();
            var benchUri = server.Publish(new HtmlPreviewDocument(tempDir, "page1.html", null, true, true, 1));
            swPub.Stop();
            record("html.server_cold_publish_ms", swPub.Elapsed.TotalMilliseconds);

            using (var http = new System.Net.Http.HttpClient())
            {
                var reqTimes = new List<double>(50);
                for (var i = 0; i < 50; i++)
                {
                    var swReq = Stopwatch.StartNew();
                    using var resp = await http.GetAsync(benchUri);
                    _ = await resp.Content.ReadAsByteArrayAsync();
                    swReq.Stop();
                    reqTimes.Add(swReq.Elapsed.TotalMilliseconds);
                }
                reqTimes.Sort();
                record("html.server_get_p50_ms", reqTimes[reqTimes.Count / 2]);
                record("html.server_get_p95_ms", reqTimes[(int)Math.Ceiling(reqTimes.Count * 0.95) - 1]);
            }

            await server.StopAsync();

            // Open right drawer + real HTML preview tab inside MainWindow
            viewModel.Layout.RightDrawerOpen = true;
            var tcsCold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tcsWarm = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Uri? coldTarget = null;
            Uri? warmTarget = null;

            void OnNavCompleted(Uri? uri, bool ok)
            {
                if (uri is null || string.Equals(uri.AbsoluteUri, "about:blank", StringComparison.OrdinalIgnoreCase)) return;
                if (uri.AbsolutePath.EndsWith("page1.html", StringComparison.OrdinalIgnoreCase))
                {
                    coldTarget = uri;
                    tcsCold.TrySetResult(ok);
                }
                else if (uri.AbsolutePath.EndsWith("page2.html", StringComparison.OrdinalIgnoreCase))
                {
                    warmTarget = uri;
                    tcsWarm.TrySetResult(ok);
                }
            }

            manager.NavigationCompleted += OnNavCompleted;
            try
            {
                // Phase 1: Cold open page1.html via real RightDrawerView -> HtmlPreviewHost -> NativeWebView
                var swCold = Stopwatch.StartNew();
                var tab1 = new OpenFileTabViewModel(viewModel.Files, "page1.html");
                tab1.ApplyRead(new ZCode.Domain.Rpc.FsReadResult { RelativePath = "page1.html", Content = html1, TotalBytes = html1.Length });
                viewModel.Files.OpenFileTabs.Add(tab1);
                viewModel.SelectRightDrawerTabCommand.Execute(tab1.TabKey);

                var coldDone = await Task.WhenAny(tcsCold.Task, Task.Delay(15000)) == tcsCold.Task;
                swCold.Stop();
                record("html.cold_nav_completed", coldDone && tcsCold.Task.Result);
                record("html.cold_open_ms", swCold.Elapsed.TotalMilliseconds);
                record("html.engine_id", manager.ActiveEngineId ?? "none");
                record("html.cold_uri_ok", coldTarget is not null);
                Console.Error.WriteLine("[bench-phase] active_cold");
                await Task.Delay(1500);

                // Phase 2: Warm switch to page2.html (reusing pooled WebView2)
                var swWarm = Stopwatch.StartNew();
                var tab2 = new OpenFileTabViewModel(viewModel.Files, "page2.html");
                tab2.ApplyRead(new ZCode.Domain.Rpc.FsReadResult { RelativePath = "page2.html", Content = html2, TotalBytes = html2.Length });
                viewModel.Files.OpenFileTabs.Add(tab2);
                viewModel.SelectRightDrawerTabCommand.Execute(tab2.TabKey);

                var warmDone = await Task.WhenAny(tcsWarm.Task, Task.Delay(10000)) == tcsWarm.Task;
                swWarm.Stop();
                record("html.warm_nav_completed", warmDone && tcsWarm.Task.Result);
                record("html.warm_switch_ms", swWarm.Elapsed.TotalMilliseconds);
                record("html.warm_uri_ok", warmTarget is not null);
                Console.Error.WriteLine("[bench-phase] active_warm");
                await Task.Delay(1500);

                // Phase 3: Switch to Source mode -> unload & wait for real 20s idle TTL recycle
                var swRecycle = Stopwatch.StartNew();
                tab2.SwitchToSource();
                var recycled = await WaitAsync(() => !manager.HasActiveBackend && !server.IsRunning, TimeSpan.FromSeconds(28));
                swRecycle.Stop();
                record("html.recycled", recycled);
                record("html.recycle_elapsed_ms", swRecycle.Elapsed.TotalMilliseconds);
                record("html.post_recycle_has_backend", manager.HasActiveBackend);
                record("html.post_recycle_server_running", server.IsRunning);
                // Give OS 2s for WebView2 subprocess teardown to settle before sampling memory
                await Task.Delay(2000);
                Console.Error.WriteLine("[bench-phase] recycled");
                await Task.Delay(1200);
            }
            finally
            {
                manager.NavigationCompleted -= OnNavCompleted;
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task RunColdIdleAsync(
        MainViewModel viewModel,
        AppComposition? composition,
        Action<string, object?> record)
    {
        var holdMs = ReadIntEnv("ZCODE_PERF_IDLE_HOLD_MS", 2000, 100, 30000);
        await Task.Delay(holdMs);

        record("idle.hold_ms", holdMs);
        record("idle.resident_rows", viewModel.Session.ResidentCount);
        record("idle.total_rows", viewModel.Session.TotalRows);
        record("idle.managed_heap_mb", GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0));
        record("idle.gc_gen0", GC.CollectionCount(0));
        record("idle.gc_gen1", GC.CollectionCount(1));
        record("idle.gc_gen2", GC.CollectionCount(2));
        record("idle.agent_status", viewModel.AgentStatusText);
    }

    private static async Task RunHistoryAndStreamingAsync(
        MainViewModel viewModel,
        AppComposition? composition,
        Action<string, object?> record)
    {
        if (!viewModel.Session.HasSession)
            await viewModel.NewSessionCommand.ExecuteAsync(null);

        // Wait for initial seeded history (1,000 rows trimmed to <= 300 resident)
        await WaitAsync(() => viewModel.Session.TotalRows >= 1000 || viewModel.Session.ResidentCount > 0, TimeSpan.FromSeconds(15));
        record("history.total_rows", viewModel.Session.TotalRows);
        record("history.resident_rows_before", viewModel.Session.ResidentCount);

        // Exercise LoadOlder once to verify window stability under 1,000-row history
        if (viewModel.Session.HasMoreBefore)
            await viewModel.LoadOlderCommand.ExecuteAsync(null);
        record("history.resident_rows_after_page", viewModel.Session.ResidentCount);

        var turns = ReadIntEnv("ZCODE_PERF_TURNS", 3, 1, 20);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        viewModel.Session.ResetPerfCounters(collectSamples: true);
        var allocBefore = GC.GetTotalAllocatedBytes(precise: false);
        var gc0Before = GC.CollectionCount(0);
        var gc1Before = GC.CollectionCount(1);
        var gc2Before = GC.CollectionCount(2);
        var heapBeforeMb = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < turns; i++)
        {
            await viewModel.Session.SendAsync($"性能基线流式回合 #{i + 1}");
            var idle = await WaitAsync(() => !viewModel.Session.IsStreaming, TimeSpan.FromSeconds(60));
            if (!idle)
                throw new TimeoutException($"turn {i + 1} did not complete within 60s");
        }
        sw.Stop();

        var allocAfter = GC.GetTotalAllocatedBytes(precise: false);
        var allocMb = (allocAfter - allocBefore) / (1024.0 * 1024.0);
        var elapsedSec = Math.Max(0.001, sw.Elapsed.TotalSeconds);
        var perf = viewModel.Session.GetPerfSnapshot();

        record("stream.turns", turns);
        record("stream.total_ms", sw.Elapsed.TotalMilliseconds);
        record("stream.alloc_mb", allocMb);
        record("stream.alloc_mb_per_sec", allocMb / elapsedSec);
        record("stream.heap_before_mb", heapBeforeMb);
        record("stream.heap_after_mb", GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0));
        record("stream.gc_gen0", GC.CollectionCount(0) - gc0Before);
        record("stream.gc_gen1", GC.CollectionCount(1) - gc1Before);
        record("stream.gc_gen2", GC.CollectionCount(2) - gc2Before);
        record("stream.flush_count", perf.FlushCount);
        record("stream.peak_flush_batch_parts", perf.PeakBatchParts);
        record("stream.peak_flush_batch_chars", perf.PeakBatchChars);
        record("stream.flush_p50_ms", Percentile(perf.FlushDurationsMs, 0.50));
        record("stream.flush_p95_ms", Percentile(perf.FlushDurationsMs, 0.95));
        record("stream.flush_max_ms", perf.FlushDurationsMs.Count > 0 ? perf.FlushDurationsMs.Max() : 0.0);
        record("stream.resident_rows_after", viewModel.Session.ResidentCount);
        record("stream.total_rows_after", viewModel.Session.TotalRows);
    }

    private static async Task RunSessionSwitchAsync(
        MainViewModel viewModel,
        AppComposition? composition,
        Action<string, object?> record)
    {
        var switchCount = ReadIntEnv("ZCODE_PERF_SWITCHES", 50, 4, 200);
        var sessionIds = new List<string>();
        var workspaceRoot = viewModel.Projects.SelectedProject?.PrimaryRoot;

        if (!string.IsNullOrWhiteSpace(viewModel.Session.SessionId))
            sessionIds.Add(viewModel.Session.SessionId);

        while (sessionIds.Count < 4)
        {
            await viewModel.NewSessionCommand.ExecuteAsync(null);
            if (!string.IsNullOrWhiteSpace(viewModel.Session.SessionId) &&
                !sessionIds.Contains(viewModel.Session.SessionId, StringComparer.Ordinal))
            {
                sessionIds.Add(viewModel.Session.SessionId);
            }
            else
            {
                break;
            }
        }

        if (sessionIds.Count < 2)
            throw new InvalidOperationException($"Expected at least 2 sessions for switch benchmark; got {sessionIds.Count}");

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var heapBeforeMb = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);
        var cacheBefore = composition?.Sessions.GetCacheStats() ?? (0, 0, 0);
        var durations = new List<double>(switchCount);

        var totalSw = Stopwatch.StartNew();
        for (int i = 0; i < switchCount; i++)
        {
            var targetId = sessionIds[i % sessionIds.Count];
            var stepSw = Stopwatch.StartNew();
            await viewModel.ActivateSessionAsync(targetId, workspaceRoot);
            stepSw.Stop();
            durations.Add(stepSw.Elapsed.TotalMilliseconds);
        }
        totalSw.Stop();

        var heapAfterRawMb = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var heapAfterGcMb = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);
        var cacheAfter = composition?.Sessions.GetCacheStats() ?? (0, 0, 0);

        record("switch.sessions", sessionIds.Count);
        record("switch.count", switchCount);
        record("switch.total_ms", totalSw.Elapsed.TotalMilliseconds);
        record("switch.p50_ms", Percentile(durations, 0.50));
        record("switch.p95_ms", Percentile(durations, 0.95));
        record("switch.max_ms", durations.Count > 0 ? durations.Max() : 0.0);
        record("switch.heap_before_mb", heapBeforeMb);
        record("switch.heap_after_raw_mb", heapAfterRawMb);
        record("switch.heap_after_gc_mb", heapAfterGcMb);
        record("switch.heap_delta_after_gc_mb", heapAfterGcMb - heapBeforeMb);
        record("switch.resident_rows_after", viewModel.Session.ResidentCount);
        record("switch.subscribed_before", cacheBefore.SubscribedCount);
        record("switch.subscribed_after", cacheAfter.SubscribedCount);
        record("switch.row_parts_before", cacheBefore.RowPartMapCount);
        record("switch.row_parts_after", cacheAfter.RowPartMapCount);
    }

    private static async Task RunMultiWorkspaceReapAsync(
        MainViewModel viewModel,
        AppComposition? composition,
        Action<string, object?> record)
    {
        if (composition is null)
            throw new InvalidOperationException("AppComposition is required for multi_workspace benchmark");

        var wsA = Environment.GetEnvironmentVariable("ZCODE_PERF_WS_A");
        var wsB = Environment.GetEnvironmentVariable("ZCODE_PERF_WS_B");
        if (string.IsNullOrWhiteSpace(wsA) || string.IsNullOrWhiteSpace(wsB))
            throw new InvalidOperationException("ZCODE_PERF_WS_A and ZCODE_PERF_WS_B must be set");

        var swA = Stopwatch.StartNew();
        var sessA = await composition.Sessions.CreateAsync(projectId: null, workspacePath: wsA, title: "Perf WS A");
        await composition.Sessions.SubscribeAsync(sessA.SessionId);
        swA.Stop();

        var swB = Stopwatch.StartNew();
        var sessB = await composition.Sessions.CreateAsync(projectId: null, workspacePath: wsB, title: "Perf WS B");
        await composition.Sessions.SubscribeAsync(sessB.SessionId);
        swB.Stop();

        // Hold briefly so external process-tree sampler observes both agents alive simultaneously
        var holdBothMs = ReadIntEnv("ZCODE_PERF_HOLD_BOTH_MS", 1500, 200, 15000);
        await Task.Delay(holdBothMs);

        // Wait for AgentSupervisor idle reaper to reap idle workspaces
        var reapTimeoutSec = ReadIntEnv("ZCODE_PERF_REAP_TIMEOUT_SECS", 30, 5, 120);
        var reapSw = Stopwatch.StartNew();
        var reaped = await WaitAsync(
            () => viewModel.AgentStatusText.Contains("cold", StringComparison.OrdinalIgnoreCase) ||
                  viewModel.AgentStatusText.Contains("exited", StringComparison.OrdinalIgnoreCase),
            TimeSpan.FromSeconds(reapTimeoutSec));
        reapSw.Stop();

        record("multi.ws_a_session", sessA.SessionId);
        record("multi.ws_b_session", sessB.SessionId);
        record("multi.spawn_a_ms", swA.Elapsed.TotalMilliseconds);
        record("multi.spawn_b_ms", swB.Elapsed.TotalMilliseconds);
        record("multi.reap_observed", reaped);
        record("multi.reap_ms", reapSw.Elapsed.TotalMilliseconds);
        record("multi.agent_status_after", viewModel.AgentStatusText);
    }

    private static int ReadIntEnv(string name, int fallback, int min, int max)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return int.TryParse(raw, out var value) ? Math.Clamp(value, min, max) : fallback;
    }

    private static double Percentile(IReadOnlyList<double> values, double q)
    {
        if (values.Count == 0) return 0.0;
        var sorted = values.OrderBy(static v => v).ToArray();
        var idx = (int)Math.Ceiling(q * sorted.Length) - 1;
        idx = Math.Clamp(idx, 0, sorted.Length - 1);
        return sorted[idx];
    }

    private static async Task<bool> WaitAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return true;
            await Task.Delay(25);
        }
        return predicate();
    }
}

#endif
