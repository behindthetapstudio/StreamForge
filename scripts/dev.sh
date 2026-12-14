#!/bin/bash
# Run StreamForge locally. Needs: Docker, .NET 10 SDK, FFmpeg, Azure Functions Core Tools v4.
#   ./scripts/dev.sh        starts the emulators and every service; Ctrl+C stops the services.
set -euo pipefail
cd "$(dirname "$0")/.."
docker compose up -d
[ -f src/StreamForge.Processing/local.settings.json ] || cp src/StreamForge.Processing/local.settings.example.json src/StreamForge.Processing/local.settings.json
trap 'kill 0' EXIT
mkdir -p .data
export ConnectionStrings__Videos="Data Source=$PWD/.data/streamforge.db"   # the API and the pipeline share it
if [ "${CODESPACES:-}" = "true" ]; then
  # In GitHub Codespaces the browser reaches only the web app's port, so the web app relays storage, live HLS and chat.
  export Dev__Proxy=true Storage__BrowserBaseUrl=/blob Media__PublicBaseUrl=/blob/media Live__PlaybackBase=/live-hls/live Chat__LocalUrl=/chat/ws
  echo "Codespaces mode: storage, live video and chat are relayed through the web app"
fi
dotnet run --project src/StreamForge.Api &
sleep 8
dotnet run --project src/StreamForge.Web &
TRANSCODER_MODE=loop dotnet run --project src/StreamForge.Transcoder &
(cd src/StreamForge.Processing && func start --port 7301) &
echo "StreamForge: http://localhost:5300   (live: rtmp://localhost:1935/live)"
wait
