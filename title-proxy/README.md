# title-proxy

A small C#/.NET 8 HTTP proxy for short chat-title generation.

## Backend order

1. `http://192.168.18.128:8080` (Gemma 4 E4B)
2. `http://192.168.18.125:8081` (secondary titler)
3. A local CPU-only BananaMind Title server on `127.0.0.1:8081`

Edit the ordered `remote_urls` list in [title-proxy.txt](title-proxy.txt) to change the remote hosts. Each remote request gets the same `remote_system_prompt` and explicit no-thinking fields. The default prompt is the one previously used by OpenCode:

> Give a short, succinct, human readable title that keeps the essence and key meaning of the request for (few words, output only the title, no quotes, no formatting):

If every remote is unavailable or returns a retryable error, the proxy directly launches the configured CPU `llama-server` executable. It does not need `bananamind-title.ps1`. The local request contains one user message with BananaMind's raw prompt format and **no system message**:

```text
Generate a short chat title.
Message: <first user message>
Title:
```

The [BananaMind model card](https://huggingface.co/BananaMind/BananaMind-Title-1.0) describes that prompt format.

## Run

```powershell
dotnet run --project C:\Users\tmxn\source\repos\title-proxy
dotnet run --project C:\Users\tmxn\source\repos\title-proxy -- --selftest
```

The default proxy endpoint is `http://127.0.0.1:8082`. The published Windows executable uses the `WinExe` subsystem, so it does not open a console window. File logging is opt-in: launch with `--log` to write runtime output to `title-proxy.log`; without `--log`, no log file is written.

### Title request

```http
POST /v1/chat/completions
Content-Type: application/json

{
  "model": "any",
  "messages": [
    { "role": "user", "content": "write a C# method to balance a budget" }
  ],
  "stream": true
}
```

The proxy uses the first user message as the title input, accepting either plain text or DSH-style text content blocks. It buffers the upstream response and returns a normal non-streaming llama.cpp chat-completions JSON response. If the client requests `stream:true`, it returns OpenAI-compatible Server-Sent Events (SSE) instead. It adds `X-Title-Backend` with the selected remote URL or `local`.

`GET /health` reports the proxy and configured backend URLs without starting the local model. It also includes `logging_enabled`, `log_file` when logging is enabled, and `recent_requests` with the last 10 chat requests (newest first). `GET /v1/models` lists the accepted model IDs. `GET /openapi.json` returns an OpenAPI 3.1 description of the endpoints. Model requests use the `/v1` prefix; `/health` and `/openapi.json` stay at the root.

## Local process ownership and idle shutdown

- The proxy starts and owns the CPU process only when it had to launch it.
- If port 8081 already has a healthy server, the proxy uses it but does not kill it.
- A launched process is stopped after `cpu_idle_seconds` (default `300`) with no active local requests.
- Stopping the proxy also stops its owned child process.
- CPU launch arguments are built from `title-proxy.txt`; GPU visibility variables are set to `-1` for the child only.

## Automatic Task Scheduler startup

From **elevated PowerShell**, run [install.ps1](install.ps1). It registers `TitleProxy` as an `ONSTART`, highest-privilege task running as `SYSTEM`, directly from `C:\Users\tmxn\source\repos\title-proxy\publish\title-proxy.exe`; no files are installed elsewhere. The executable is `WinExe`, so no console window is shown. Start it immediately with `Start-ScheduledTask -TaskName 'TitleProxy'` if desired.

## Configuration

All settings are in [title-proxy.txt](title-proxy.txt). Paths are absolute because the local model and executable live on different drives. Set `listen_host=0.0.0.0` if the proxy must be reachable from the LAN, and configure the Windows firewall accordingly.

Build with:

```powershell
dotnet build C:\Users\tmxn\source\repos\title-proxy\title-proxy.csproj
```
