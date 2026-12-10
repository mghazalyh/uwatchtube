FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
RUN apt-get update && apt-get install -y --no-install-recommends python3 ffmpeg curl \
    && curl -L https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp -o /usr/local/bin/yt-dlp \
    && chmod +x /usr/local/bin/yt-dlp \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
EXPOSE 8080

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
# Build frontend
RUN apt-get update && apt-get install -y --no-install-recommends nodejs npm \
    && rm -rf /var/lib/apt/lists/* \
    && (cd src/UWatchTube.Web && npm ci --no-audit --no-fund && npm run build) \
    && mkdir -p src/UWatchTube.Api/wwwroot \
    && cp -r src/UWatchTube.Web/dist/* src/UWatchTube.Api/wwwroot/
RUN dotnet publish src/UWatchTube.Api/UWatchTube.Api.csproj -c Release -o /app/publish --no-self-contained

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .
VOLUME ["/app/data/media", "/app/data/temp", "/app/data/logs"]
ENV ASPNETCORE_URLS=http://0.0.0.0:8080
ENTRYPOINT ["dotnet", "UWatchTube.Api.dll"]
