# The transcoder image: .NET runtime + FFmpeg. Build from the repo root:
#   docker build -f src/StreamForge.Transcoder/Dockerfile -t streamforge-transcoder .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/StreamForge.Transcoder -c Release -o /app

FROM mcr.microsoft.com/dotnet/runtime:10.0
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet", "StreamForge.Transcoder.dll"]
