using System.Globalization;

namespace TitleProxy;

/// <summary>Settings loaded from title-proxy.txt (key=value, # or ; comments).</summary>
public sealed class TitleProxyConfig
{
    public string BaseDir { get; }
    public string ListenHost { get; set; } = "127.0.0.1";
    public int ListenPort { get; set; } = 8082;

    // Ordered fallback chain: Gemma, secondary titler, then local CPU.
    public List<string> RemoteUrls { get; } = new()
    {
        "http://192.168.18.128:8080",
        "http://192.168.18.125:8081",
    };

    public string RemoteSystemPrompt { get; set; } =
        "Give a short, succinct, human readable title that keeps the essence and key meaning of the request for (few words, output only the title, no quotes, no formatting):";

    public string CpuServerExe { get; set; } = @"E:\test\llama_cpu\c-llama-server.exe";
    public string CpuModelPath { get; set; } = @"S:\OLLAMA\BananaMind-Title-1.0.i1-Q6_K.gguf";
    public string CpuHost { get; set; } = "127.0.0.1";
    public int CpuPort { get; set; } = 8081;
    public int CpuThreads { get; set; } = 8;
    public int CpuBatchThreads { get; set; } = 8;
    public int CpuContext { get; set; } = 8192;
    public int CpuMaxTokens { get; set; } = 12;

    public int CpuIdleSeconds { get; set; } = 300;
    public int CpuStartupTimeoutSeconds { get; set; } = 120;
    public int RequestTimeoutSeconds { get; set; } = 300;
    public int HealthTimeoutMilliseconds { get; set; } = 1500;
    public long MaxRequestBytes { get; set; } = 1024 * 1024;
    public string LogFileName { get; set; } = "title-proxy.log";

    public string LocalBaseUrl => $"http://127.0.0.1:{CpuPort}";
    public string LogFile => Path.IsPathRooted(LogFileName) ? LogFileName : Path.Combine(BaseDir, LogFileName);
    public string ListenUrl
    {
        get
        {
            var host = ListenHost is "*" or "+" ? "0.0.0.0" : ListenHost;
            return $"http://{host}:{ListenPort}";
        }
    }

    public TitleProxyConfig(string baseDir)
    {
        BaseDir = Path.GetFullPath(baseDir);
    }

    public static TitleProxyConfig Load(string baseDir)
    {
        var cfg = new TitleProxyConfig(baseDir);
        var path = Path.Combine(cfg.BaseDir, "title-proxy.txt");
        if (!File.Exists(path))
        {
            cfg.Validate();
            return cfg;
        }

        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
            var equals = line.IndexOf('=');
            if (equals <= 0) continue;
            var key = line[..equals].Trim().ToLowerInvariant();
            var value = Expand(line[(equals + 1)..].Trim());
            switch (key)
            {
                case "listen_host": cfg.ListenHost = value; break;
                case "listen_port": cfg.ListenPort = Int(value, cfg.ListenPort, 1, 65535); break;
                case "remote_urls":
                    cfg.RemoteUrls.Clear();
                    cfg.RemoteUrls.AddRange(value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(Expand).Select(u => u.TrimEnd('/')));
                    break;
                // Also accept a single remote_url for small setups.
                case "remote_url":
                    cfg.RemoteUrls.Clear();
                    cfg.RemoteUrls.Add(Expand(value).TrimEnd('/'));
                    break;
                case "remote_system_prompt": cfg.RemoteSystemPrompt = value; break;
                case "cpu_server_exe": cfg.CpuServerExe = value; break;
                case "cpu_model": cfg.CpuModelPath = value; break;
                case "cpu_host": cfg.CpuHost = value; break;
                case "cpu_port": cfg.CpuPort = Int(value, cfg.CpuPort, 1, 65535); break;
                case "cpu_threads": cfg.CpuThreads = Int(value, cfg.CpuThreads, 1, 256); break;
                case "cpu_batch_threads": cfg.CpuBatchThreads = Int(value, cfg.CpuBatchThreads, 1, 256); break;
                case "cpu_context": cfg.CpuContext = Int(value, cfg.CpuContext, 128, 131072); break;
                case "cpu_max_tokens": cfg.CpuMaxTokens = Int(value, cfg.CpuMaxTokens, 1, 4096); break;
                case "cpu_idle_seconds": cfg.CpuIdleSeconds = Int(value, cfg.CpuIdleSeconds, 1, 86400); break;
                case "cpu_startup_timeout_seconds": cfg.CpuStartupTimeoutSeconds = Int(value, cfg.CpuStartupTimeoutSeconds, 1, 600); break;
                case "request_timeout_seconds": cfg.RequestTimeoutSeconds = Int(value, cfg.RequestTimeoutSeconds, 1, 3600); break;
                case "health_timeout_ms": cfg.HealthTimeoutMilliseconds = Int(value, cfg.HealthTimeoutMilliseconds, 100, 30000); break;
                case "max_request_bytes": cfg.MaxRequestBytes = Long(value, cfg.MaxRequestBytes, 1024, 16 * 1024 * 1024); break;
                case "log_file": cfg.LogFileName = value; break;
            }
        }

        cfg.Validate();
        return cfg;
    }

    public List<string> CpuArguments()
    {
        // Same CPU/load/thread settings as bananamind-title.ps1, but launched directly.
        return new List<string>
        {
            "-m", CpuModelPath,
            "--host", CpuHost,
            "--port", CpuPort.ToString(CultureInfo.InvariantCulture),
            "-dev", "none",
            "-ngl", "0",
            "-ctk", "q8_0",
            "-ctv", "q8_0",
            "-fit", "off",
            "-lm", "mmap",
            "-t", CpuThreads.ToString(CultureInfo.InvariantCulture),
            "-tb", CpuBatchThreads.ToString(CultureInfo.InvariantCulture),
            "-c", CpuContext.ToString(CultureInfo.InvariantCulture),
            "-np", "1",
            "-cram", "0",
            "-n", CpuMaxTokens.ToString(CultureInfo.InvariantCulture),
            "--temp", "0.0",
            "--repeat-penalty", "1.1",
        };
    }

    private void Validate()
    {
        // An empty remote_urls list is valid: it selects local CPU only.
        foreach (var url in RemoteUrls)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException($"Invalid remote URL: '{url}'.");
        }
        if (string.IsNullOrWhiteSpace(RemoteSystemPrompt))
            throw new InvalidOperationException("remote_system_prompt cannot be empty.");
        if (string.IsNullOrWhiteSpace(ListenHost)) throw new InvalidOperationException("listen_host cannot be empty.");
        if (string.IsNullOrWhiteSpace(CpuHost)) throw new InvalidOperationException("cpu_host cannot be empty.");
    }

    private static string Expand(string value) => Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));

    private static int Int(string value, int fallback, int min, int max) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? Math.Clamp(number, min, max) : fallback;

    private static long Long(string value, long fallback, long min, long max) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? Math.Clamp(number, min, max) : fallback;
}
