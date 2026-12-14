# StreamForge

A video platform you build yourself: creators **upload** or **go live**, viewers **watch, search and chat**.
.NET 10 + Blazor on Azure, using free tiers and pay-per-use plans throughout.

Project 3 of the free **.NET on Azure** course on the *Behind the Tap* YouTube channel
(after CloudStart and ShopSwift).

```
 Browser ──PUT (SAS)──▶ Blob "uploads" ──Event Grid──┐
    │                                                 ▼
    │ Blazor  ┌─────────┐  Service Bus   ┌──────────────────────────┐  "transcode"  ┌────────────────────┐
    └───────▶ │   Web   │──▶  API  ─────▶│ Durable Functions        │──────────────▶│ Transcoder (FFmpeg)│
              └─────────┘   (internal)   │ transcode → captions →   │◀──────────────│ Container Apps Job │
                   ▲            │        │ safety → publish → index │ "transcode-   └────────────────────┘
       hls.js ◀────┼── Blob "media" (HLS, thumbnails, captions)     │   done"
                   │            │        └──────────────────────────┘
   OBS ──RTMP──▶ MediaMTX (live, HLS out)      Cosmos DB · AI Speech · AI Content Safety · AI Search
                   │                           Web PubSub (chat) · Key Vault · Application Insights
```

## Episodes

| # | Episode | What you build | Azure |
|---|---|---|---|
| 1 | What we're building | The solution, running locally on emulators | — |
| 2 | Uploads straight to storage | SAS URLs, browser PUT with progress, no keys | Blob Storage |
| 3 | One video → adaptive streams | FFmpeg ladder (360p/720p), HLS, thumbnails | — |
| 4 | The transcoder in the cloud | Event-driven job: one message, one run, scale to zero | Container Apps Jobs |
| 5 | The pipeline as code | Orchestration, retries, waiting for the transcoder | Durable Functions, Service Bus |
| 6 | Watching | hls.js player, public media container, CORS | Blob Storage |
| 7 | Videos, views and comments | EF Core on Cosmos DB, partition keys | Cosmos DB (free tier) |
| 8 | Automatic captions | Fast transcription → WebVTT track | AI Speech (F0) |
| 9 | Keeping it safe | Thumbnail + text checks, blocking | AI Content Safety (F0) |
| 10 | Creators and viewers | Sign-in, creator-only pages | Entra External ID |
| 11 | Search what was said | Index title, description and transcript; fuzzy search | AI Search (free) |
| 12 | Going live | RTMP in, HLS out, stream keys checked by the API | Container Apps (TCP) |
| 13 | Live chat | WebSockets without holding a single one | Web PubSub (free) |
| 14 | Reacting to events | BlobCreated starts the pipeline | Event Grid |
| 15 | Secrets, identity, deploys | One managed identity, RBAC everywhere, GitHub Actions → GHCR | Key Vault, Managed Identity |
| 16 | Monitoring | One trace from upload to publish | Application Insights |
| 17 | The real run | Build it in Azure, use it, delete it | everything |

Every Azure service is **optional**: when it isn't configured, StreamForge falls back to a local stand-in
(SQLite instead of Cosmos DB, no captions, no moderation, database search, an in-process chat relay).
So the code on `main` runs at every stage of the course.

## Run it locally

Needs Docker, the .NET 10 SDK, FFmpeg and Azure Functions Core Tools v4.

```bash
./scripts/dev.sh
```

* Web: http://localhost:5300 — **Sign in** uses a demo creator locally.
* Upload a short MP4, open **Studio**, and watch the status go *Queued → Transcoding → Ready*.
* Go live: create a channel on **Go live**, then in OBS use `rtmp://localhost:1935/live` and the stream key.

## Run it on Azure (and delete it)

In Azure Cloud Shell:

```bash
git clone https://github.com/behindthetapstudio/StreamForge && cd StreamForge
./scripts/azure-live.sh deploy      # infra/main.bicep
./scripts/azure-live.sh functions   # the pipeline
./scripts/azure-live.sh events      # Event Grid
./scripts/azure-live.sh status      # URLs
./scripts/azure-live.sh delete      # everything gone, nothing billed
```

Container images come from GitHub Container Registry, built by `.github/workflows/build.yml` on every push.

## Projects

| Folder | What it is |
|---|---|
| `src/StreamForge.Contracts` | Shared DTOs and Service Bus messages |
| `src/StreamForge.Data` | EF Core: SQLite locally, Cosmos DB in Azure |
| `src/StreamForge.Api` | Internal API: videos, uploads (SAS), comments, search, live channels, chat tickets |
| `src/StreamForge.Web` | Blazor front end: home, watch, upload, studio, go live, live + chat, search |
| `src/StreamForge.Transcoder` | FFmpeg worker (Container Apps Job) |
| `src/StreamForge.Processing` | Durable Functions pipeline |
| `live/` | MediaMTX live server config |
| `infra/main.bicep` | All of Azure, in one readable file |
