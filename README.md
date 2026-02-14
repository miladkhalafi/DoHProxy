# DoH Proxy (C#)

A C# ASP.NET Core implementation of a high-performance DNS-over-HTTPS (DoH) proxy with multi-provider support, weighted load balancing, in-memory caching, and automatic failover. Behavior matches the Cloudflare Worker version.

## Features

- **Multi-provider support**: Cloudflare, Google, Quad9, OpenDNS, AdGuard, ControlD, Mullvad, NextDNS
- **Weighted load balancing**: Requests distributed by configurable weights
- **Automatic failover**: If the selected provider fails, other providers are tried in order
- **Caching**: GET responses cached in memory for 5 minutes (configurable)
- **CORS**: All responses include CORS headers for browser use
- **Landing page**: `/` shows your DoH endpoint URL and usage examples
- **DNS encoding guide**: `/dns-encoding` explains base64url encoding for DoH GET requests

## Requirements

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

## Run

**Local (dotnet):**

```bash
cd DoHProxy
dotnet run
```

By default the app listens on `http://localhost:5000` (or the port in `Properties/launchSettings.json`). Open `http://localhost:5000` in a browser for the landing page.

**Docker:**

```bash
docker build -t doh-proxy .
docker run -p 8080:8080 doh-proxy
```

The app listens on port 8080 inside the container. DoH endpoint: `http://localhost:8080/dns-query`.

**Pre-built image (after CI runs):**

Images are published to GitHub Container Registry. Replace `OWNER/REPO` with your GitHub repo (e.g. `milad/doh-proxy`):

```bash
docker run -p 8080:8080 ghcr.io/OWNER/REPO:latest
```

## Endpoints

| Path            | Method  | Description |
|-----------------|---------|-------------|
| `/`             | GET     | Landing page with endpoint URL and usage |
| `/dns-encoding` | GET     | DNS encoding explanation |
| `/dns-query`    | GET     | DoH query with `?dns=<base64url-encoded-query>` |
| `/dns-query`    | POST    | DoH query with binary body (`Content-Type: application/dns-message`) |
| `/dns-query`    | OPTIONS | CORS preflight |

## Usage examples

**GET** (base64url-encoded DNS query):

```bash
curl "http://localhost:5000/dns-query?dns=q80BAAABAAAAAAAAA3d3dwdleGFtcGxlA2NvbQAAAQAB"
```

**POST** (binary DNS message):

```bash
curl -H "Content-Type: application/dns-message" --data-binary @query.dns http://localhost:5000/dns-query
```

## Configuration

- **DoH providers and weights**: Edit the `DoHProviders` array in `Program.cs`.
- **Cache TTL**: Change `CacheTtlSeconds` (default 300).
- **URLs and ports**: Use `dotnet run --urls "http://0.0.0.0:8080"` or set `ASPNETCORE_URLS` in the environment.

## CI / Docker image

- **`.github/workflows/docker-build-push.yml`** builds the Docker image on push to `main`/`master` and pushes to GitHub Container Registry (`ghcr.io/<owner>/<repo>`).
- **`Dockerfile`** uses a multi-stage build (SDK for build, ASP.NET runtime for run), runs as non-root, and exposes port 8080.
