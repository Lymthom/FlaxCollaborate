# Build context must be the repository root (../../ relative to this file):
#   docker build -f Server/FlaxCollaborate.Server/Dockerfile -t flaxcollaborate-server .

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Source/FlaxCollaborateEditor/Protocol/ Source/FlaxCollaborateEditor/Protocol/
COPY Source/FlaxCollaborateEditor/Networking/ Source/FlaxCollaborateEditor/Networking/
COPY Server/FlaxCollaborate.Server/ Server/FlaxCollaborate.Server/

RUN dotnet publish Server/FlaxCollaborate.Server/FlaxCollaborate.Server.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS runtime
WORKDIR /app

COPY --from=build /app/publish /app/publish

RUN groupadd --system flaxcollab \
    && useradd --system --gid flaxcollab --no-create-home flaxcollab \
    && mkdir -p /data \
    && chown -R flaxcollab:flaxcollab /app /data

USER flaxcollab
VOLUME ["/data"]
EXPOSE 25874/tcp

ENTRYPOINT ["dotnet", "/app/publish/FlaxCollaborate.Server.dll", "--data-dir", "/data"]
