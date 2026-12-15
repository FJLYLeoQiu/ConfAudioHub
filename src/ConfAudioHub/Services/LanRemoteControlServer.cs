using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ConfAudioHub.Services;

/// <summary>
/// Lightweight local-LAN HTTP remote control companion on port 5188 (v0.6.1 hardened):
/// - 128-bit cryptographically random per-session token delivered via URL fragment (`#token=...`)
///   so the token is never transmitted in HTTP query strings, server logs, or Referer headers.
/// - API endpoints authenticate strictly via `X-Auth-Token` header with fixed-time comparison.
/// - POST control commands enforce strict `Origin` header validation (missing or mismatched Origin rejected).
/// - Per-IP sliding-window rate limiting and brute-force auth lockout (429 Too Many Requests).
/// - Mobile UI renders all dynamic device/channel fields via `document.createElement` + `textContent` (zero XSS).
/// </summary>
public sealed class LanRemoteControlServer : IDisposable
{
    private const int MaxRequestsPerWindow = 40;
    private const int RateWindowSeconds = 10;
    private const int MaxAuthFailuresBeforeLockout = 5;
    private const int AuthLockoutSeconds = 60;

    private sealed class ClientRateState
    {
        public readonly object Sync = new();
        public readonly Queue<DateTime> RequestTimestamps = new();
        public int FailedAuthCount;
        public DateTime LockoutUntilUtc = DateTime.MinValue;
    }

    private readonly Func<object> _getStatus;
    private readonly Action<string> _handleCommand;
    private readonly ConcurrentDictionary<string, ClientRateState> _clientRates = new();
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private string _sessionToken = string.Empty;

    public bool IsRunning { get; private set; }
    public bool IsLocalhostOnly { get; private set; }
    public string DisplayUrl { get; private set; } = string.Empty;
    public string SessionToken => _sessionToken;

    public LanRemoteControlServer(Func<object> getStatus, Action<string> handleCommand)
    {
        _getStatus = getStatus;
        _handleCommand = handleCommand;
    }

    public bool Start(int port = 5188)
    {
        if (IsRunning) return true;
        _cts = new CancellationTokenSource();
        _clientRates.Clear();
        // 128-bit cryptographically random session token (32 lowercase hex chars)
        _sessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        // Try wildcard LAN binding first; fallback to localhost if non-admin URLACL blocks '+'
        if (!TryStartListener($"http://+:{port}/"))
        {
            if (!TryStartListener($"http://localhost:{port}/"))
                return false;
            IsLocalhostOnly = true;
            DisplayUrl = $"http://localhost:{port}/#token={_sessionToken}";
        }
        else
        {
            string? lanIp = GetLocalLanIpv4();
            IsLocalhostOnly = string.IsNullOrWhiteSpace(lanIp);
            DisplayUrl = $"http://{(lanIp ?? "localhost")}:{port}/#token={_sessionToken}";
        }

        IsRunning = true;
        _ = Task.Run(() => AcceptLoop(_cts.Token));
        return true;
    }

    private bool TryStartListener(string prefix)
    {
        try
        {
            var listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            listener.Start();
            _listener = listener;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Stop()
    {
        IsRunning = false;
        IsLocalhostOnly = false;
        _sessionToken = string.Empty;
        _clientRates.Clear();
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); _listener?.Close(); } catch { }
        _listener = null;
        _cts?.Dispose();
        _cts = null;
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is { IsListening: true })
        {
            try
            {
                var ctx = await _listener.GetContextAsync();
                _ = Task.Run(() => ProcessRequest(ctx), ct);
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
            }
        }
    }

    private bool CheckRateLimit(string clientIp)
    {
        var now = DateTime.UtcNow;
        var state = _clientRates.GetOrAdd(clientIp, _ => new ClientRateState());
        lock (state.Sync)
        {
            if (now < state.LockoutUntilUtc)
                return false;

            while (state.RequestTimestamps.Count > 0 &&
                   (now - state.RequestTimestamps.Peek()).TotalSeconds > RateWindowSeconds)
            {
                state.RequestTimestamps.Dequeue();
            }

            if (state.RequestTimestamps.Count >= MaxRequestsPerWindow)
                return false;

            state.RequestTimestamps.Enqueue(now);
            return true;
        }
    }

    private void RecordAuthFailure(string clientIp)
    {
        var state = _clientRates.GetOrAdd(clientIp, _ => new ClientRateState());
        lock (state.Sync)
        {
            state.FailedAuthCount++;
            if (state.FailedAuthCount >= MaxAuthFailuresBeforeLockout)
            {
                state.LockoutUntilUtc = DateTime.UtcNow.AddSeconds(AuthLockoutSeconds);
                state.FailedAuthCount = 0;
            }
        }
    }

    private void ResetAuthFailures(string clientIp)
    {
        if (_clientRates.TryGetValue(clientIp, out var state))
        {
            lock (state.Sync)
                state.FailedAuthCount = 0;
        }
    }

    private bool IsAuthorized(HttpListenerRequest req)
    {
        if (string.IsNullOrEmpty(_sessionToken)) return false;
        // Strictly require X-Auth-Token header (never accept token in URL query string)
        string? provided = req.Headers["X-Auth-Token"];
        if (string.IsNullOrEmpty(provided)) return false;

        byte[] a = Encoding.UTF8.GetBytes(provided.Trim());
        byte[] b = Encoding.UTF8.GetBytes(_sessionToken);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>
    /// Strict CSRF protection for state-changing POST requests: requires a present Origin header
    /// whose scheme (http/https), host, and port match the request's Host header.
    /// </summary>
    public static bool IsStrictSameOrigin(string? originHeader, string? hostHeader, int localPort)
    {
        if (string.IsNullOrWhiteSpace(originHeader) || string.IsNullOrWhiteSpace(hostHeader))
            return false;

        if (!Uri.TryCreate(originHeader.Trim(), UriKind.Absolute, out var originUri))
            return false;

        if (originUri.Scheme != Uri.UriSchemeHttp && originUri.Scheme != Uri.UriSchemeHttps)
            return false;

        string expectedHost = hostHeader;
        int expectedPort = localPort;
        int colonIdx = hostHeader.LastIndexOf(':');
        if (colonIdx > 0 && int.TryParse(hostHeader[(colonIdx + 1)..], out int parsedPort))
        {
            expectedHost = hostHeader[..colonIdx];
            expectedPort = parsedPort;
        }

        return string.Equals(originUri.Host, expectedHost, StringComparison.OrdinalIgnoreCase) &&
               originUri.Port == expectedPort;
    }

    private void ProcessRequest(HttpListenerContext ctx)
    {
        try
        {
            string clientIp = ctx.Request.RemoteEndPoint?.Address?.ToString() ?? "unknown";
            if (!CheckRateLimit(clientIp))
            {
                WriteResponse(ctx.Response, "{\"error\":\"rate_limited\"}", "application/json; charset=utf-8", 429);
                return;
            }

            string path = ctx.Request.Url?.AbsolutePath?.ToLowerInvariant() ?? "/";

            if (path == "/api/status")
            {
                if (!IsAuthorized(ctx.Request))
                {
                    RecordAuthFailure(clientIp);
                    WriteResponse(ctx.Response, "{\"error\":\"unauthorized\"}", "application/json; charset=utf-8", 401);
                    return;
                }
                ResetAuthFailures(clientIp);
                string json = JsonSerializer.Serialize(_getStatus(), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                WriteResponse(ctx.Response, json, "application/json; charset=utf-8");
                return;
            }

            if (path.StartsWith("/api/cmd/") && ctx.Request.HttpMethod == "POST")
            {
                int localPort = ctx.Request.Url?.Port ?? 5188;
                if (!IsStrictSameOrigin(ctx.Request.Headers["Origin"], ctx.Request.UserHostName, localPort))
                {
                    WriteResponse(ctx.Response, "{\"error\":\"forbidden_origin\"}", "application/json; charset=utf-8", 403);
                    return;
                }
                if (!IsAuthorized(ctx.Request))
                {
                    RecordAuthFailure(clientIp);
                    WriteResponse(ctx.Response, "{\"error\":\"unauthorized\"}", "application/json; charset=utf-8", 401);
                    return;
                }
                ResetAuthFailures(clientIp);
                string cmd = path["/api/cmd/".Length..];
                _handleCommand(cmd);
                WriteResponse(ctx.Response, "{\"ok\":true}", "application/json; charset=utf-8");
                return;
            }

            WriteResponse(ctx.Response, BuildMobileHtml(), "text/html; charset=utf-8");
        }
        catch
        {
            try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
        }
    }

    private static void WriteResponse(HttpListenerResponse resp, string body, string contentType, int statusCode = 200)
    {
        byte[] data = Encoding.UTF8.GetBytes(body);
        resp.StatusCode = statusCode;
        resp.ContentType = contentType;
        resp.Headers["X-Content-Type-Options"] = "nosniff";
        resp.Headers["Referrer-Policy"] = "no-referrer";
        resp.Headers["Cache-Control"] = "no-store";
        resp.ContentLength64 = data.Length;
        resp.OutputStream.Write(data, 0, data.Length);
        resp.Close();
    }

    private static string? GetLocalLanIpv4()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                        return ua.Address.ToString();
                }
            }
        }
        catch { }
        return null;
    }

    private static string BuildMobileHtml() => LocalizationService.IsEnglish ? BuildMobileHtmlEn() : BuildMobileHtmlZh();

    private static string BuildMobileHtmlEn() => """
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1" />
<title>ConfAudioHub Mobile Remote</title>
<style>
  body { margin:0; padding:16px; background:#0C111C; color:#F8FAFC; font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",sans-serif; }
  .card { background:#121826; border:1px solid #26334A; border-radius:12px; padding:14px; margin-bottom:12px; }
  h1 { font-size:18px; margin:0 0 6px; }
  .sub { font-size:12px; color:#94A3B8; }
  .grid { display:grid; grid-template-columns:1fr 1fr; gap:10px; margin-top:10px; }
  button { padding:14px 10px; border-radius:10px; border:1px solid #2C3B54; background:#1E273B; color:#fff; font-size:14px; font-weight:600; cursor:pointer; }
  .btn-red { background:#7F1D1D; border-color:#EF4444; }
  .btn-amber { background:#78350F; border-color:#F59E0B; }
  .btn-blue { background:#1E3A5F; border-color:#3B82F6; }
  .ch { display:flex; justify-content:space-between; align-items:center; padding:8px 0; border-bottom:1px solid #1E293B; font-size:13px; }
  .ch:last-child { border-bottom:none; }
  .pill { padding:2px 8px; border-radius:999px; font-size:11px; background:#1E293B; color:#94A3B8; }
  .live { background:#14532D; color:#86EFAC; }
</style>
</head>
<body>
  <div class="card">
    <h1>ConfAudioHub Remote</h1>
    <div id="hdr" class="sub">Connecting...</div>
    <div class="grid">
      <button class="btn-red" onclick="send('mute-all')">Mute All</button>
      <button class="btn-blue" onclick="send('unmute-all')">Unmute All</button>
      <button class="btn-amber" onclick="send('toggle-private')">Private Talk</button>
      <button onclick="send('toggle-record')">Toggle Record</button>
    </div>
  </div>
  <div class="card">
    <div class="sub" style="margin-bottom:6px">Live Channel Status</div>
    <div id="list"></div>
  </div>
<script>
let token = '';
if (window.location.hash && window.location.hash.startsWith('#token=')) {
  token = decodeURIComponent(window.location.hash.slice('#token='.length));
  try { history.replaceState(null, '', '/'); } catch (e) {}
}
if (!token) { token = prompt('Enter the access token shown in ConfAudioHub on your PC:') || ''; }
function authHeaders(){ return { 'X-Auth-Token': token }; }
async function send(c){
  const r = await fetch('/api/cmd/' + encodeURIComponent(c), { method:'POST', headers: authHeaders() });
  if (r.status === 401 || r.status === 403) { document.getElementById('hdr').textContent = '🔒 Auth failed: please use the latest full link from PC'; return; }
  if (r.status === 429) { document.getElementById('hdr').textContent = '⏳ Too many requests, please wait'; return; }
  refresh();
}
function renderChannels(channels){
  const listEl = document.getElementById('list');
  const nodes = [];
  if (!Array.isArray(channels) || channels.length === 0) {
    const empty = document.createElement('div');
    empty.className = 'sub';
    empty.textContent = 'No active channels';
    nodes.push(empty);
  } else {
    for (const c of channels) {
      const row = document.createElement('div');
      row.className = 'ch';
      const nameSpan = document.createElement('span');
      nameSpan.textContent = (c.isPrimarySpeaker ? '🗣️ ' : '') + String(c.label ?? '');
      const statusSpan = document.createElement('span');
      statusSpan.className = c.voiceActive ? 'pill live' : 'pill';
      statusSpan.textContent = c.muted ? 'Muted' : (c.voiceActive ? 'Speaking' : String(c.connectionState ?? ''));
      row.appendChild(nameSpan);
      row.appendChild(statusSpan);
      nodes.push(row);
    }
  }
  listEl.replaceChildren(...nodes);
}
async function refresh(){
  try{
    const r = await fetch('/api/status', { headers: authHeaders() });
    if (r.status === 401) { document.getElementById('hdr').textContent = '🔒 Unauthorized: please use the tokenized link from PC'; return; }
    if (r.status === 429) { document.getElementById('hdr').textContent = '⏳ Rate limit reached, try again shortly'; return; }
    const d = await r.json();
    const chCount = Array.isArray(d.channels) ? d.channels.length : 0;
    document.getElementById('hdr').textContent = (d.isRunning ? '🟢 Mixing Live' : '⚪ Stopped') + ' · ' + chCount + ' ch' + (d.isPrivateDiscussion ? ' · 🔒 Private' : '') + (d.isRecording ? ' · ⏺ Recording' : '');
    renderChannels(d.channels);
  }catch(e){ document.getElementById('hdr').textContent = 'Disconnected'; }
}
refresh(); setInterval(refresh, 800);
</script>
</body>
</html>
""";

    private static string BuildMobileHtmlZh() => """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1" />
<title>ConfAudioHub 手机遥控台</title>
<style>
  body { margin:0; padding:16px; background:#0C111C; color:#F8FAFC; font-family:-apple-system,BlinkMacSystemFont,"Microsoft YaHei UI",sans-serif; }
  .card { background:#121826; border:1px solid #26334A; border-radius:12px; padding:14px; margin-bottom:12px; }
  h1 { font-size:18px; margin:0 0 6px; }
  .sub { font-size:12px; color:#94A3B8; }
  .grid { display:grid; grid-template-columns:1fr 1fr; gap:10px; margin-top:10px; }
  button { padding:14px 10px; border-radius:10px; border:1px solid #2C3B54; background:#1E273B; color:#fff; font-size:14px; font-weight:600; cursor:pointer; }
  .btn-red { background:#7F1D1D; border-color:#EF4444; }
  .btn-amber { background:#78350F; border-color:#F59E0B; }
  .btn-blue { background:#1E3A5F; border-color:#3B82F6; }
  .ch { display:flex; justify-content:space-between; align-items:center; padding:8px 0; border-bottom:1px solid #1E293B; font-size:13px; }
  .ch:last-child { border-bottom:none; }
  .pill { padding:2px 8px; border-radius:999px; font-size:11px; background:#1E293B; color:#94A3B8; }
  .live { background:#14532D; color:#86EFAC; }
</style>
</head>
<body>
  <div class="card">
    <h1>ConfAudioHub 遥控台</h1>
    <div id="hdr" class="sub">连接中...</div>
    <div class="grid">
      <button class="btn-red" onclick="send('mute-all')">全体静音</button>
      <button class="btn-blue" onclick="send('unmute-all')">取消静音</button>
      <button class="btn-amber" onclick="send('toggle-private')">私下讨论切换</button>
      <button onclick="send('toggle-record')">分轨录音切换</button>
    </div>
  </div>
  <div class="card">
    <div class="sub" style="margin-bottom:6px">实时通道状态</div>
    <div id="list"></div>
  </div>
<script>
let token = '';
if (window.location.hash && window.location.hash.startsWith('#token=')) {
  token = decodeURIComponent(window.location.hash.slice('#token='.length));
  try { history.replaceState(null, '', '/'); } catch (e) {}
}
if (!token) { token = prompt('请输入电脑端 ConfAudioHub 显示的访问口令（token）：') || ''; }
function authHeaders(){ return { 'X-Auth-Token': token }; }
async function send(c){
  const r = await fetch('/api/cmd/' + encodeURIComponent(c), { method:'POST', headers: authHeaders() });
  if (r.status === 401 || r.status === 403) { document.getElementById('hdr').textContent = '🔒 鉴权失败：请使用电脑端最新完整链接'; return; }
  if (r.status === 429) { document.getElementById('hdr').textContent = '⏳ 请求过于频繁，请稍后再试'; return; }
  refresh();
}
function renderChannels(channels){
  const listEl = document.getElementById('list');
  const nodes = [];
  if (!Array.isArray(channels) || channels.length === 0) {
    const empty = document.createElement('div');
    empty.className = 'sub';
    empty.textContent = '暂无接入通道';
    nodes.push(empty);
  } else {
    for (const c of channels) {
      const row = document.createElement('div');
      row.className = 'ch';
      const nameSpan = document.createElement('span');
      nameSpan.textContent = (c.isPrimarySpeaker ? '🗣️ ' : '') + String(c.label ?? '');
      const statusSpan = document.createElement('span');
      statusSpan.className = c.voiceActive ? 'pill live' : 'pill';
      statusSpan.textContent = c.muted ? '已静音' : (c.voiceActive ? '发言中' : String(c.connectionState ?? ''));
      row.appendChild(nameSpan);
      row.appendChild(statusSpan);
      nodes.push(row);
    }
  }
  listEl.replaceChildren(...nodes);
}
async function refresh(){
  try{
    const r = await fetch('/api/status', { headers: authHeaders() });
    if (r.status === 401) { document.getElementById('hdr').textContent = '🔒 未授权：请使用电脑端带口令的完整链接'; return; }
    if (r.status === 429) { document.getElementById('hdr').textContent = '⏳ 触发速率限制，请稍后刷新'; return; }
    const d = await r.json();
    const chCount = Array.isArray(d.channels) ? d.channels.length : 0;
    document.getElementById('hdr').textContent = (d.isRunning ? '🟢 混音运行中' : '⚪ 已停止') + ' · 接入 ' + chCount + ' 路' + (d.isPrivateDiscussion ? ' · 🔒 私聊中' : '') + (d.isRecording ? ' · ⏺ 录制中' : '');
    renderChannels(d.channels);
  }catch(e){ document.getElementById('hdr').textContent = '连接断开'; }
}
refresh(); setInterval(refresh, 800);
</script>
</body>
</html>
""";

    public void Dispose() => Stop();
}
