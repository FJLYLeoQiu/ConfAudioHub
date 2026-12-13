using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ConfAudioHub.Services;

/// <summary>
/// Lightweight local-LAN HTTP remote control companion on port 5188 (v0.6.0 token-authenticated).
/// Generates a per-session random 8-hex-char access token embedded in DisplayUrl (`?token=...`)
/// and validates every API request via X-Auth-Token header or query parameter to prevent
/// unauthorized LAN interference or cross-site POST (CSRF) commands.
/// </summary>
public sealed class LanRemoteControlServer : IDisposable
{
    private readonly Func<object> _getStatus;
    private readonly Action<string> _handleCommand;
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
        _sessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

        // Try wildcard LAN binding first; fallback to localhost if non-admin URLACL blocks '+'
        if (!TryStartListener($"http://+:{port}/"))
        {
            if (!TryStartListener($"http://localhost:{port}/"))
                return false;
            IsLocalhostOnly = true;
            DisplayUrl = $"http://localhost:{port}/?token={_sessionToken}";
        }
        else
        {
            string? lanIp = GetLocalLanIpv4();
            IsLocalhostOnly = string.IsNullOrWhiteSpace(lanIp);
            DisplayUrl = $"http://{(lanIp ?? "localhost")}:{port}/?token={_sessionToken}";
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

    private bool IsAuthorized(HttpListenerRequest req)
    {
        if (string.IsNullOrEmpty(_sessionToken)) return false;
        string? provided = req.Headers["X-Auth-Token"];
        if (string.IsNullOrEmpty(provided))
            provided = req.QueryString["token"];
        if (string.IsNullOrEmpty(provided)) return false;

        byte[] a = Encoding.UTF8.GetBytes(provided.Trim());
        byte[] b = Encoding.UTF8.GetBytes(_sessionToken);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static bool IsSameOriginOrAbsent(HttpListenerRequest req)
    {
        string? origin = req.Headers["Origin"];
        if (string.IsNullOrWhiteSpace(origin)) return true;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri)) return false;
        string? hostHeader = req.UserHostName;
        if (string.IsNullOrWhiteSpace(hostHeader)) return true;
        string expectedHost = hostHeader.Split(':')[0];
        return string.Equals(originUri.Host, expectedHost, StringComparison.OrdinalIgnoreCase);
    }

    private void ProcessRequest(HttpListenerContext ctx)
    {
        try
        {
            string path = ctx.Request.Url?.AbsolutePath?.ToLowerInvariant() ?? "/";

            if (path == "/api/status")
            {
                if (!IsAuthorized(ctx.Request))
                {
                    WriteResponse(ctx.Response, "{\"error\":\"unauthorized\"}", "application/json; charset=utf-8", 401);
                    return;
                }
                string json = JsonSerializer.Serialize(_getStatus(), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                WriteResponse(ctx.Response, json, "application/json; charset=utf-8");
                return;
            }

            if (path.StartsWith("/api/cmd/") && ctx.Request.HttpMethod == "POST")
            {
                if (!IsAuthorized(ctx.Request) || !IsSameOriginOrAbsent(ctx.Request))
                {
                    WriteResponse(ctx.Response, "{\"error\":\"unauthorized\"}", "application/json; charset=utf-8", 401);
                    return;
                }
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

    private static string BuildMobileHtml() => """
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
let token = new URLSearchParams(window.location.search).get('token') || '';
if (!token) { token = prompt('请输入电脑端 ConfAudioHub 显示的访问口令（token）：') || ''; }
function authHeaders(){ return { 'X-Auth-Token': token }; }
async function send(c){
  const r = await fetch('/api/cmd/'+c, { method:'POST', headers: authHeaders() });
  if (r.status === 401) { document.getElementById('hdr').textContent = '🔒 鉴权失败：请使用电脑端带 token 的完整链接'; return; }
  refresh();
}
async function refresh(){
  try{
    const r = await fetch('/api/status', { headers: authHeaders() });
    if (r.status === 401) { document.getElementById('hdr').textContent = '🔒 未授权：请使用电脑端带 token 的完整链接'; return; }
    const d = await r.json();
    document.getElementById('hdr').textContent = (d.isRunning?'🟢 混音运行中':'⚪ 已停止') + ' · 接入 ' + d.channels.length + ' 路' + (d.isPrivateDiscussion?' · 🔒 私聊中':'') + (d.isRecording?' · ⏺ 录制中':'');
    document.getElementById('list').innerHTML = d.channels.map(c =>
      `<div class="ch"><span>${c.isPrimarySpeaker?'🗣️ ':''}${c.label}</span><span class="pill ${c.voiceActive?'live':''}">${c.muted?'已静音':(c.voiceActive?'发言中':c.connectionState)}</span></div>`
    ).join('') || '<div class="sub">暂无接入通道</div>';
  }catch(e){ document.getElementById('hdr').textContent='连接断开'; }
}
refresh(); setInterval(refresh, 800);
</script>
</body>
</html>
""";

    public void Dispose() => Stop();
}
