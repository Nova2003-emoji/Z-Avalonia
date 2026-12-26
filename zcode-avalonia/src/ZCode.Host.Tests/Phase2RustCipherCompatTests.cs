using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Host.Security;
using ZCode.Rpc;

namespace ZCode.Host.Tests;

/// <summary>
/// Cross-language <c>credsec</c> ciphertext mutual decryption &amp; <c>provider.*</c> compatibility test:
/// Rust <c>zcode-hostd</c> seals a key -> C# <c>CredentialStore</c> decrypts it;
/// C# <c>CredentialStore</c> seals a key -> Rust <c>zcode-hostd</c> decrypts it and uses it in <c>provider.listModels</c>.
/// Runs against an isolated temp HOME when <c>ZCODE_HOSTD_COMPAT_BIN</c> is set.
/// </summary>
public sealed class Phase2RustCipherCompatTests : IDisposable
{
    private readonly string _tempHome;
    private readonly string _ws;

    public Phase2RustCipherCompatTests()
    {
        _tempHome = Path.Combine(Path.GetTempPath(), $"zcode-p2-compat-{Guid.NewGuid():N}");
        _ws = Path.Combine(_tempHome, "ws");
        Directory.CreateDirectory(_ws);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempHome, recursive: true); } catch { }
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
    private static string J(string s) => JsonValue.Create(s)!.ToJsonString();

    private RpcClient StartRustHostd(string hostdBin)
    {
        var spec = new HostLaunchSpec
        {
            FileName = hostdBin,
            Arguments = [$"--home={_tempHome}", $"--workspace={_ws}", "--no-reaper", "--no-automation"],
            WorkingDirectory = _tempHome,
            Environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["HOME"] = _tempHome,
                ["USERPROFILE"] = _tempHome,
                ["ZCODE_HOME"] = Path.Combine(_tempHome, ".zcode"),
                ["ZCODE_LOG_STREAM"] = "stderr",
            },
        };
        return new RpcClient(new StdioHostTransport(spec, NullRpcLogger.Instance));
    }

    [SkippableFact]
    public async Task Bidirectional_RustSealDotnetDecrypt_And_DotnetSealRustDecrypt()
    {
        var hostdBin = Environment.GetEnvironmentVariable("ZCODE_HOSTD_COMPAT_BIN");
        Skip.If(
            string.IsNullOrWhiteSpace(hostdBin) || !File.Exists(hostdBin),
            "Set ZCODE_HOSTD_COMPAT_BIN to run legacy Rust hostd compatibility tests.");

        const string rustSecretValue = "compat-rust-sealed-token-2026";
        const string dotnetSecretValue = "compat-dotnet-sealed-token-2026";

        // Start a tiny local HTTP loopback server that echoes the Bearer token as a model id
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string? observedAuthByRust = null;
        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }

                using (client)
                using (var stream = client.GetStream())
                {
                    var buf = new byte[4096];
                    int n = await stream.ReadAsync(buf, serverCts.Token);
                    var reqText = Encoding.UTF8.GetString(buf, 0, n);
                    foreach (var line in reqText.Split("\r\n"))
                    {
                        if (line.StartsWith("authorization:", StringComparison.OrdinalIgnoreCase))
                            observedAuthByRust = line[(line.IndexOf(':') + 1)..].Trim();
                    }

                    var body = """{"data":[{"id":"compat-model-ok"}]}""";
                    var resp = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(resp), serverCts.Token);
                }
            }
        });

        try
        {
            // ── Phase A: Rust seals a provider API key into credentials.json ────────────────────
            string rustProvId;
            await using (var rustRpc = StartRustHostd(hostdBin))
            {
                await rustRpc.StartAsync();
                await rustRpc.RequestRawAsync(DomainProtocol.Methods.Hello, Parse("""{"protocol":"zcode.domain/1"}"""));

                var saved = (await rustRpc.RequestRawAsync(DomainProtocol.Methods.ProviderSave, Parse($$"""
                    {
                      "providerName": "RustProvider",
                      "baseUrl": "http://127.0.0.1:{{port}}/v1",
                      "apiType": "openai-chat-completions",
                      "apiKey": {{J(rustSecretValue)}},
                      "models": [{ "modelId": "rust-m1" }]
                    }
                    """)))!.Value;
                rustProvId = saved.GetProperty("provider").GetProperty("providerId").GetString()!;
                await rustRpc.RequestRawAsync(DomainProtocol.Methods.Shutdown);
            }

            // ── Phase B: C# decrypts Rust's enc:v2 ciphertext and seals a new provider key ──────
            var paths = new ZCodePaths(homeDir: _tempHome, zcodeHomeOverride: Path.Combine(_tempHome, ".zcode"));
            var runtime = InProcessHostFactory.CreateRuntime(paths: paths, launchWorkspace: _ws);
            var rawBefore = runtime.Credentials.LoadRaw();
            Assert.StartsWith("enc:v2:env:", rawBefore[$"provider:{rustProvId}:apiKey"], StringComparison.Ordinal);

            // C# decrypts Rust-sealed ciphertext identically!
            var decryptedByDotnet = runtime.Credentials.Get($"provider:{rustProvId}:apiKey");
            Assert.Equal(rustSecretValue, decryptedByDotnet);

            string dotnetProvId;
            await using (var dotnetRpc = new RpcClient(new InProcessHostTransport(runtime.Dispatcher, runtime.EventBus)))
            {
                await dotnetRpc.StartAsync();

                // C# reads Rust's provider_config.json
                var list = (await dotnetRpc.RequestRawAsync(DomainProtocol.Methods.ProviderList))!.Value;
                Assert.Contains(list.GetProperty("providers").EnumerateArray(),
                    p => p.GetProperty("providerId").GetString() == rustProvId && p.GetProperty("hasApiKey").GetBoolean());

                // C# saves a new provider (sealing dotnetSecretValue with enc:v2:env:)
                var savedDn = (await dotnetRpc.RequestRawAsync(DomainProtocol.Methods.ProviderSave, Parse($$"""
                    {
                      "providerName": "DotnetProvider",
                      "baseUrl": "http://127.0.0.1:{{port}}/v1",
                      "apiType": "openai-chat-completions",
                      "apiKey": {{J(dotnetSecretValue)}},
                      "models": [{ "modelId": "dotnet-m1" }]
                    }
                    """)))!.Value;
                dotnetProvId = savedDn.GetProperty("provider").GetProperty("providerId").GetString()!;
            }

            // ── Phase C: Rust decrypts C#'s enc:v2 ciphertext via provider.listModels ───────────
            await using (var rustRpc2 = StartRustHostd(hostdBin))
            {
                await rustRpc2.StartAsync();
                await rustRpc2.RequestRawAsync(DomainProtocol.Methods.Hello, Parse("""{"protocol":"zcode.domain/1"}"""));

                // provider.listModels in Rust decrypts provider:<dotnetProvId>:apiKey from credsec!
                var modelsRes = (await rustRpc2.RequestRawAsync(DomainProtocol.Methods.ProviderListModels, Parse($$"""
                    { "providerId": {{J(dotnetProvId)}} }
                    """)))!.Value;

                Assert.Equal("compat-model-ok", modelsRes.GetProperty("models")[0].GetString());
                Assert.Equal($"Bearer {dotnetSecretValue}", observedAuthByRust);

                await rustRpc2.RequestRawAsync(DomainProtocol.Methods.Shutdown);
            }
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }
}
