using System.Collections.Concurrent;
using System.Net.Http.Headers;

namespace DoHProxy;

/// <summary>
/// DoH provider configuration for load balancing and failover.
/// </summary>
public record DoHProvider(string Name, string Url, int Weight);

public class Program
{
    private const int CacheTtlSeconds = 300;
    private const string UserAgent = "DoH-Proxy/1.0";

    private static readonly DoHProvider[] DoHProviders =
    [
        new DoHProvider("Cloudflare", "https://cloudflare-dns.com/dns-query", 20),
        new DoHProvider("Google", "https://dns.google/dns-query", 15),
        new DoHProvider("Quad9", "https://dns.quad9.net/dns-query", 15),
        new DoHProvider("OpenDNS", "https://doh.opendns.com/dns-query", 10),
        new DoHProvider("AdGuard", "https://dns.adguard.com/dns-query", 10),
        new DoHProvider("ControlD", "https://freedns.controld.com/p2", 10),
        new DoHProvider("Mullvad", "https://adblock.dns.mullvad.net/dns-query", 10),
        new DoHProvider("NextDNS", "https://dns.nextdns.io/dns-query", 10),
    ];

    /// <summary>Optional in-memory cache for GET responses (key: query string, value: (bytes, contentType)).</summary>
    private static readonly ConcurrentDictionary<string, (byte[] Body, string ContentType, DateTime Expires)> ResponseCache = new();

    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddHttpClient("DoH")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = System.Net.DecompressionMethods.All
            });
        var app = builder.Build();

        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Method == "OPTIONS" && ctx.Request.Path.StartsWithSegments("/dns-query"))
            {
                ctx.Response.Headers.Append("Access-Control-Allow-Origin", "*");
                ctx.Response.Headers.Append("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
                ctx.Response.Headers.Append("Access-Control-Allow-Headers", "Content-Type, Accept");
                ctx.Response.Headers.Append("Access-Control-Max-Age", "86400");
                ctx.Response.StatusCode = 204;
                return;
            }
            await next();
        });

        app.MapGet("/", ServeLandingPage);
        app.MapGet("/dns-encoding", ServeDnsEncodingPage);
        app.MapGet("/dns-query", HandleDnsQueryGet);
        app.MapPost("/dns-query", HandleDnsQueryPost);

        app.Run();
    }

    private static Task HandleDnsQueryGet(HttpContext context) =>
        HandleDnsQuery(context, isGet: true, postBody: null);

    private static async Task HandleDnsQueryPost(HttpContext context)
    {
        byte[] body;
        try
        {
            using var ms = new MemoryStream();
            await context.Request.Body.CopyToAsync(ms, context.RequestAborted);
            body = ms.ToArray();
        }
        catch
        {
            context.Response.StatusCode = 400;
            await context.Response.WriteAsync("Invalid request body", context.RequestAborted);
            return;
        }
        await HandleDnsQuery(context, isGet: false, postBody: body);
    }

    private static async Task HandleDnsQuery(HttpContext context, bool isGet, byte[]? postBody)
    {
        var request = context.Request;
        var queryString = request.QueryString.ToString();

        if (isGet && !request.Query.ContainsKey("dns"))
        {
            context.Response.StatusCode = 400;
            await context.Response.WriteAsync("Missing DNS query parameter", context.RequestAborted);
            return;
        }

        var provider = SelectProvider(DoHProviders);
        var cacheKey = provider.Name + ":" + queryString;

        if (isGet && ResponseCache.TryGetValue(cacheKey, out var cached) && cached.Expires > DateTime.UtcNow)
        {
            SetDnsResponseHeaders(context);
            context.Response.ContentType = cached.ContentType;
            context.Response.StatusCode = 200;
            await context.Response.Body.WriteAsync(cached.Body, context.RequestAborted);
            return;
        }

        try
        {
            var result = await ForwardToProvider(context, provider, isGet, queryString, postBody);
            if (result is not null)
            {
                if (isGet && result.Value.Body.Length > 0)
                {
                    var contentType = result.Value.ContentType ?? "application/dns-message";
                    ResponseCache[cacheKey] = (result.Value.Body, contentType, DateTime.UtcNow.AddSeconds(CacheTtlSeconds));
                }
                SetDnsResponseHeaders(context);
                context.Response.ContentType = result.Value.ContentType ?? "application/dns-message";
                context.Response.StatusCode = result.Value.StatusCode;
                await context.Response.Body.WriteAsync(result.Value.Body, context.RequestAborted);
                return;
            }
        }
        catch
        {
            // Fall through to fallback
        }

        var fallback = await TryFallbackProviders(context, provider, isGet, queryString, postBody);
        if (fallback is not null)
        {
            SetDnsResponseHeaders(context);
            context.Response.ContentType = fallback.Value.ContentType ?? "application/dns-message";
            context.Response.StatusCode = fallback.Value.StatusCode;
            await context.Response.Body.WriteAsync(fallback.Value.Body, context.RequestAborted);
            return;
        }

        context.Response.StatusCode = 503;
        await context.Response.WriteAsync("All DNS providers are unavailable", context.RequestAborted);
    }

    private static void SetDnsResponseHeaders(HttpContext context)
    {
        context.Response.Headers.Append("Access-Control-Allow-Origin", "*");
        context.Response.Headers.Append("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
        context.Response.Headers.Append("Access-Control-Allow-Headers", "Content-Type, Accept");
        context.Response.Headers.Append("Cache-Control", $"public, max-age={CacheTtlSeconds}");
        context.Response.Headers.Append("Expires", DateTime.UtcNow.AddSeconds(CacheTtlSeconds).ToString("R"));
    }

    private static async Task<(byte[] Body, string? ContentType, int StatusCode)?> ForwardToProvider(
        HttpContext context,
        DoHProvider provider,
        bool isGet,
        string queryString,
        byte[]? postBody)
    {
        var client = context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient("DoH");
        var targetUrl = provider.Url + queryString;

        using var req = new HttpRequestMessage(isGet ? HttpMethod.Get : HttpMethod.Post, targetUrl);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Accept", "application/dns-message");
        if (!isGet && postBody is { Length: > 0 })
        {
            req.Content = new ByteArrayContent(postBody);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
        }

        var response = await client.SendAsync(req, context.RequestAborted);
        var body = await response.Content.ReadAsByteArrayAsync(context.RequestAborted);
        var contentType = response.Content.Headers.ContentType?.ToString();
        return (body, contentType, (int)response.StatusCode);
    }

    private static async Task<(byte[] Body, string? ContentType, int StatusCode)?> TryFallbackProviders(
        HttpContext context,
        DoHProvider failedProvider,
        bool isGet,
        string queryString,
        byte[]? postBody)
    {
        foreach (var provider in DoHProviders.Where(p => p.Name != failedProvider.Name))
        {
            try
            {
                var result = await ForwardToProvider(context, provider, isGet, queryString, postBody);
                if (result is not null && result.Value.StatusCode is >= 200 and < 300)
                    return result;
            }
            catch
            {
                // continue to next provider
            }
        }
        return null;
    }

    private static DoHProvider SelectProvider(DoHProvider[] providers)
    {
        var totalWeight = providers.Sum(p => p.Weight);
        var random = Random.Shared.NextSingle() * totalWeight;
        foreach (var p in providers)
        {
            if (random < p.Weight) return p;
            random -= p.Weight;
        }
        return providers[0];
    }

    private static IResult ServeLandingPage(HttpContext context)
    {
        var request = context.Request;
        var baseUrl = $"{request.Scheme}://{request.Host}";
        var dnsEndpoint = baseUrl + "/dns-query";
        var hostname = request.Host.Host ?? "localhost";
        var html = GetLandingHtml(dnsEndpoint, hostname);
        context.Response.Headers.Append("Cache-Control", "public, max-age=3600");
        return Results.Content(html, "text/html; charset=utf-8");
    }

    private static IResult ServeDnsEncodingPage(HttpContext context)
    {
        context.Response.Headers.Append("Cache-Control", "public, max-age=3600");
        return Results.Content(GetDnsEncodingHtml(), "text/html; charset=utf-8");
    }

    private static string GetLandingHtml(string dnsEndpoint, string hostname)
    {
        return $$"""
<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="UTF-8">
  <meta name="viewport" content="width=device-width, initial-scale=1.0">
  <title>High-Performance DoH Proxy</title>
  <style>
    :root { --primary: #3b82f6; --primary-dark: #2563eb; --secondary: #10b981; --dark: #1e293b; --light: #f8fafc; --gray: #94a3b8; --border: #e2e8f0; }
    * { margin: 0; padding: 0; box-sizing: border-box; }
    body { font-family: 'Segoe UI', system-ui, -apple-system, sans-serif; line-height: 1.6; color: var(--dark); background: linear-gradient(135deg, #f0f9ff 0%, #e0f2fe 100%); min-height: 100vh; padding: 20px; }
    .container { max-width: 1200px; margin: 0 auto; }
    header { text-align: center; padding: 40px 20px; margin-bottom: 30px; }
    h1 { font-size: 2.8rem; margin-bottom: 15px; color: var(--dark); background: linear-gradient(90deg, var(--primary), var(--secondary)); -webkit-background-clip: text; -webkit-text-fill-color: transparent; background-clip: text; }
    .subtitle { font-size: 1.3rem; color: var(--gray); max-width: 700px; margin: 0 auto 25px; }
    .endpoint-card { background: linear-gradient(135deg, var(--primary), var(--primary-dark)); color: white; border-radius: 16px; padding: 30px; margin-bottom: 40px; text-align: center; box-shadow: 0 10px 25px rgba(59, 130, 246, 0.3); }
    .endpoint-card h2 { font-size: 2rem; margin-bottom: 15px; }
    .endpoint-card p { font-size: 1.2rem; margin-bottom: 25px; opacity: 0.9; }
    .endpoint-url { background: rgba(255, 255, 255, 0.15); border-radius: 12px; padding: 20px; font-family: 'Consolas', 'Monaco', monospace; font-size: 1.1rem; margin: 25px 0; word-break: break-all; border: 1px solid rgba(255, 255, 255, 0.2); }
    .copy-btn { background: white; color: var(--primary); border: none; padding: 12px 25px; border-radius: 8px; font-weight: 600; font-size: 1.1rem; cursor: pointer; transition: all 0.3s ease; margin-top: 10px; box-shadow: 0 4px 6px rgba(0, 0, 0, 0.1); }
    .copy-btn:hover { background: var(--light); transform: translateY(-2px); }
    .card { background: white; border-radius: 16px; box-shadow: 0 10px 25px rgba(0, 0, 0, 0.05); padding: 30px; margin-bottom: 30px; }
    .card:hover { transform: translateY(-5px); box-shadow: 0 15px 35px rgba(0, 0, 0, 0.1); }
    h2 { font-size: 1.8rem; margin-bottom: 20px; color: var(--dark); }
    .features { display: grid; grid-template-columns: repeat(auto-fit, minmax(300px, 1fr)); gap: 25px; margin-bottom: 40px; }
    .feature { display: flex; gap: 15px; }
    .feature-icon { background: linear-gradient(135deg, var(--primary), var(--primary-dark)); color: white; width: 50px; height: 50px; border-radius: 12px; display: flex; align-items: center; justify-content: center; flex-shrink: 0; font-size: 1.4rem; }
    .feature-content h3 { margin-bottom: 8px; font-size: 1.3rem; }
    .providers { display: grid; grid-template-columns: repeat(auto-fit, minmax(250px, 1fr)); gap: 20px; margin-top: 20px; }
    .provider { background: var(--light); border-radius: 12px; padding: 20px; border: 1px solid var(--border); }
    .provider-header { display: flex; justify-content: space-between; align-items: center; margin-bottom: 15px; }
    .provider-name { font-weight: 600; font-size: 1.1rem; }
    .provider-weight { background: var(--primary); color: white; padding: 4px 10px; border-radius: 20px; font-size: 0.9rem; }
    .provider-url { color: var(--gray); font-size: 0.9rem; word-break: break-all; }
    .provider-description { color: var(--gray); font-size: 0.8rem; margin-top: 8px; font-style: italic; }
    .usage-examples { background: var(--dark); color: white; border-radius: 16px; padding: 30px; }
    .usage-examples h2 { color: white; }
    .code-block { background: #0f172a; color: #fff; border-radius: 10px; padding: 20px; margin: 15px 0; font-family: 'Consolas', 'Monaco', monospace; font-size: 0.95rem; overflow-x: auto; }
    .btn { display: inline-block; background: var(--primary); color: white; padding: 10px 20px; border-radius: 8px; text-decoration: none; font-weight: 500; margin-top: 15px; }
    .copy-notification { position: fixed; top: 20px; right: 20px; background: var(--dark); color: white; padding: 15px 25px; border-radius: 8px; box-shadow: 0 5px 15px rgba(0,0,0,0.2); transform: translateX(200%); transition: transform 0.3s ease; z-index: 1000; }
    .copy-notification.show { transform: translateX(0); }
    footer { text-align: center; padding: 30px 0; color: var(--gray); font-size: 0.9rem; }
  </style>
</head>
<body>
  <div class="container">
    <header>
      <h1>High-Performance DoH Proxy</h1>
      <p class="subtitle">A proxy that forwards DNS-over-HTTPS requests with load balancing, failover, and caching</p>
    </header>
    <div class="endpoint-card">
      <h2>Your DoH Endpoint</h2>
      <p>Use this URL as your DNS-over-HTTPS resolver</p>
      <div class="endpoint-url" id="endpointUrl">{{dnsEndpoint}}</div>
      <button class="copy-btn" onclick="copyToClipboard()">Copy Endpoint URL</button>
    </div>
    <div class="features">
      <div class="card">
        <div class="feature">
          <div class="feature-icon">&#9889;</div>
          <div class="feature-content">
            <h3>Lightning Fast</h3>
            <p>Proxies to multiple DoH providers with optional response caching.</p>
          </div>
        </div>
      </div>
      <div class="card">
        <div class="feature">
          <div class="feature-icon">&#128260;</div>
          <div class="feature-content">
            <h3>Load Balancing</h3>
            <p>Weighted distribution across Cloudflare, Google, Quad9, OpenDNS, AdGuard, ControlD, Mullvad, NextDNS.</p>
          </div>
        </div>
      </div>
      <div class="card">
        <div class="feature">
          <div class="feature-icon">&#128737;</div>
          <div class="feature-content">
            <h3>Automatic Failover</h3>
            <p>If the selected provider fails, other providers are tried automatically.</p>
          </div>
        </div>
      </div>
    </div>
    <div class="card">
      <h2>Supported DNS Providers</h2>
      <p>General and ad-blocking providers with configurable weights.</p>
      <div class="providers">
        <div class="provider"><div class="provider-header"><span class="provider-name">Cloudflare</span><span class="provider-weight">20%</span></div><div class="provider-url">https://cloudflare-dns.com/dns-query</div></div>
        <div class="provider"><div class="provider-header"><span class="provider-name">Google</span><span class="provider-weight">15%</span></div><div class="provider-url">https://dns.google/dns-query</div></div>
        <div class="provider"><div class="provider-header"><span class="provider-name">Quad9</span><span class="provider-weight">15%</span></div><div class="provider-url">https://dns.quad9.net/dns-query</div></div>
        <div class="provider"><div class="provider-header"><span class="provider-name">OpenDNS</span><span class="provider-weight">10%</span></div><div class="provider-url">https://doh.opendns.com/dns-query</div></div>
        <div class="provider"><div class="provider-header"><span class="provider-name">AdGuard</span><span class="provider-weight">10%</span></div><div class="provider-url">https://dns.adguard.com/dns-query</div><div class="provider-description">Blocks ads, trackers, malicious domains</div></div>
        <div class="provider"><div class="provider-header"><span class="provider-name">ControlD</span><span class="provider-weight">10%</span></div><div class="provider-url">https://freedns.controld.com/p2</div><div class="provider-description">Blocks ads and tracking</div></div>
        <div class="provider"><div class="provider-header"><span class="provider-name">Mullvad</span><span class="provider-weight">10%</span></div><div class="provider-url">https://adblock.dns.mullvad.net/dns-query</div><div class="provider-description">Blocks ads and trackers</div></div>
        <div class="provider"><div class="provider-header"><span class="provider-name">NextDNS</span><span class="provider-weight">10%</span></div><div class="provider-url">https://dns.nextdns.io/dns-query</div><div class="provider-description">Blocks ads, trackers, malicious domains</div></div>
      </div>
    </div>
    <div class="card usage-examples">
      <h2>Usage Examples</h2>
      <p><strong>GET</strong> (base64url-encoded query):</p>
      <div class="code-block">GET /dns-query?dns=&lt;base64url-encoded-dns-query&gt;</div>
      <p>Example:</p>
      <div class="code-block">curl "{{dnsEndpoint}}?dns=q80BAAABAAAAAAAAA3d3dwdleGFtcGxlA2NvbQAAAQAB"</div>
      <p><strong>POST</strong> (binary body):</p>
      <div class="code-block">curl -H "Content-Type: application/dns-message" --data-binary @query.dns {{dnsEndpoint}}</div>
      <p><a href="/dns-encoding" class="btn">DNS encoding explanation</a></p>
    </div>
    <div class="card">
      <h2>Configuration</h2>
      <p>Responses use Cache-Control: public, max-age=300. CORS: Access-Control-Allow-Origin: *</p>
    </div>
    <footer>High-Performance DoH Proxy | C# ASP.NET Core</footer>
  </div>
  <div class="copy-notification" id="copyNotification">Endpoint URL copied to clipboard!</div>
  <script>
    function copyToClipboard() {
      var u = document.getElementById('endpointUrl').textContent;
      navigator.clipboard.writeText(u).then(function() {
        document.getElementById('copyNotification').classList.add('show');
        setTimeout(function() { document.getElementById('copyNotification').classList.remove('show'); }, 3000);
      }).catch(function() { alert('Copy failed: ' + u); });
    }
  </script>
</body>
</html>
""";
    }

    private static string GetDnsEncodingHtml()
    {
        return """
<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="UTF-8">
  <meta name="viewport" content="width=device-width, initial-scale=1.0">
  <title>DNS Query Encoding in DoH</title>
  <style>
    :root { --primary: #3b82f6; --primary-dark: #2563eb; --dark: #1e293b; --gray: #94a3b8; --border: #e2e8f0; }
    * { margin: 0; padding: 0; box-sizing: border-box; }
    body { font-family: 'Segoe UI', system-ui, sans-serif; line-height: 1.6; color: var(--dark); background: linear-gradient(135deg, #f0f9ff 0%, #e0f2fe 100%); min-height: 100vh; padding: 20px; }
    .container { max-width: 1000px; margin: 0 auto; }
    header { text-align: center; padding: 40px 20px; margin-bottom: 30px; }
    h1 { font-size: 2.5rem; margin-bottom: 15px; background: linear-gradient(90deg, var(--primary), #10b981); -webkit-background-clip: text; -webkit-text-fill-color: transparent; }
    .subtitle { font-size: 1.2rem; color: var(--gray); }
    .card { background: white; border-radius: 16px; box-shadow: 0 10px 25px rgba(0,0,0,0.05); padding: 30px; margin-bottom: 30px; }
    h2 { font-size: 1.8rem; margin-bottom: 20px; padding-bottom: 10px; border-bottom: 2px solid var(--border); }
    h3 { font-size: 1.4rem; margin: 25px 0 15px; }
    ul, ol { margin-left: 30px; margin-bottom: 20px; }
    li { margin-bottom: 10px; }
    .code-block { background: #0f172a; color: white; border-radius: 10px; padding: 20px; margin: 15px 0; font-family: Consolas, monospace; font-size: 0.95rem; }
    .back-link { display: inline-block; background: var(--primary); color: white; padding: 10px 20px; border-radius: 8px; text-decoration: none; font-weight: 500; margin-top: 15px; }
    footer { text-align: center; padding: 30px 0; color: var(--gray); font-size: 0.9rem; }
  </style>
</head>
<body>
  <div class="container">
    <header>
      <h1>DNS Query Encoding in DNS-over-HTTPS</h1>
      <p class="subtitle">Why DNS queries are base64url-encoded in DoH GET requests</p>
    </header>
    <div class="card">
      <h2>Why DNS Queries Must Be Encoded</h2>
      <p>DNS queries are binary. In GET requests they are sent in the <code>dns</code> query parameter, so they must be base64url-encoded (RFC 8484). Base64url uses &#39;-&#39; and &#39;_&#39; instead of &#39;+&#39; and &#39;/&#39; for URL safety.</p>
      <h3>When Encoding is Required</h3>
      <ul>
        <li><strong>GET</strong>: DNS query MUST be base64url-encoded in the <code>dns</code> parameter.</li>
        <li><strong>POST</strong>: Send raw binary in the body with Content-Type: application/dns-message (no encoding).</li>
      </ul>
      <h2>Ad-Blocking Support</h2>
      <p>This proxy can forward to ad-blocking providers (AdGuard, ControlD, Mullvad, NextDNS) that block ads, trackers, and malicious domains at the DNS level.</p>
      <a href="/" class="back-link">Back to Main Page</a>
    </div>
    <footer>High-Performance DoH Proxy | C# ASP.NET Core</footer>
  </div>
</body>
</html>
""";
    }
}
