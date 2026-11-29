# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/ArtFind.Core/ArtFind.Core.csproj src/ArtFind.Core/
COPY src/ArtFind.Sync/ArtFind.Sync.csproj src/ArtFind.Sync/
RUN dotnet restore src/ArtFind.Sync/ArtFind.Sync.csproj

COPY src/ArtFind.Core/ src/ArtFind.Core/
COPY src/ArtFind.Sync/ src/ArtFind.Sync/
RUN dotnet publish src/ArtFind.Sync/ArtFind.Sync.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS final
WORKDIR /app

COPY --from=build /app/publish ./

ENV OUTPUT_PATH=/data/artists.json \
    MAX_ARTISTS_PER_SOURCE=120 \
    SYNC_INTERVAL_MINUTES=360

VOLUME ["/data"]
USER $APP_UID
ENTRYPOINT ["dotnet", "ArtFind.Sync.dll"]
