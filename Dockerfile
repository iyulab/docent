# docent as a server, for linux/amd64 and linux/arm64. Build it with: docker build -t docent .
ARG BASE=mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra

FROM ${BASE} AS base

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG TARGETARCH
WORKDIR /source
RUN case "$TARGETARCH" in amd64) echo linux-x64 ;; arm64) echo linux-arm64 ;; *) echo "This image is not made for linux/$TARGETARCH. Build with --platform linux/amd64 or linux/arm64." >&2; exit 1 ;; esac > /rid
COPY global.json Directory.Build.props Directory.Packages.props README.md ./
COPY src src
RUN dotnet publish src/Docent.Server -c Release -r "$(cat /rid)" --self-contained false -p:UseAppHost=false -p:DebugType=none -p:PublishDocumentationFiles=false -p:PublishReferencesDocumentationFiles=false -o /out/app
RUN mkdir -p /out/data

FROM base AS runtime
COPY --from=build /out/app /app
ENV LMSUPPLY_CACHE_DIR=/runtime
USER 0
RUN ["dotnet", "/app/Docent.Server.dll", "prepare-runtime"]

# What the image has to say about the parts it is made of, read from those parts.
FROM build AS notices
ARG BASE
COPY docker docker
COPY LICENSE /out/licenses/LICENSE
COPY --from=base /var/lib/dpkg/status /base/status
COPY --from=base /usr/share/doc /base/doc
COPY --from=runtime /runtime/runtimes /runtimes
RUN dotnet run docker/licenses.cs /out/app/Docent.Server.deps.json /out/licenses "$BASE" /base /runtimes && cp -r docker/licenses /out/licenses/named && cp docker/models.md /out/licenses/MODELS.md

FROM base
# The commit it is built from: --build-arg REVISION=$(git rev-parse HEAD)
ARG REVISION=unknown
ARG VERSION=unknown
ARG BASE
LABEL org.opencontainers.image.title="docent" \
      org.opencontainers.image.description="A document knowledge layer: put files in, find passages with their place in the source" \
      org.opencontainers.image.source="https://github.com/iyulab/docent" \
      org.opencontainers.image.revision="${REVISION}" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.base.name="${BASE}" \
      org.opencontainers.image.licenses="AGPL-3.0-only"
COPY --from=notices /out/licenses /licenses
COPY --from=runtime /runtime /runtime
COPY --from=build --chown=1654:1654 /out/data /data
COPY --from=build /out/app /app
# Nothing in the container downloads anything: the runtime is in the image, and the models come in a volume.
ENV LMSUPPLY_CACHE_DIR=/runtime \
    HF_HUB_OFFLINE=1 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    ORT_DISABLE_TELEMETRY=1 \
    PGGSSENCMODE=disable \
    DOCENT_CONNECTION="Data Source=/data; Embedding=local; Model=/models/multilingual-e5-small; Page Reading=local; Page Reading Model=/models/ocr-ko"
USER 1654
WORKDIR /data
VOLUME /data
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=20s --start-period=60s CMD ["dotnet", "/app/Docent.Server.dll", "health"]
ENTRYPOINT ["dotnet", "/app/Docent.Server.dll"]
