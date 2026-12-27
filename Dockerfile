# docent as a server. Build it with: docker build --platform linux/amd64 -t docent .
# The image is made and tested for x64 only.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG TARGETARCH
WORKDIR /source
RUN if [ "$TARGETARCH" != amd64 ]; then echo "This image is not made for linux/$TARGETARCH. Build with --platform linux/amd64." >&2; exit 1; fi
COPY global.json Directory.Build.props Directory.Packages.props README.md ./
COPY src src
RUN dotnet publish src/Docent.Server -c Release -r linux-x64 --self-contained false -p:UseAppHost=false -p:DebugType=none -p:PublishDocumentationFiles=false -p:PublishReferencesDocumentationFiles=false -o /out/app
COPY docker docker
COPY LICENSE /out/licenses/LICENSE
RUN dotnet run docker/licenses.cs /out/app/Docent.Server.deps.json /out/licenses && cp -r docker/licenses /out/licenses/named && cp docker/models.md /out/licenses/MODELS.md && mkdir -p /out/data /out/models /out/folders

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra AS runtime
COPY --from=build /out/app /app
ENV LMSUPPLY_CACHE_DIR=/runtime
USER 0
RUN ["dotnet", "/app/Docent.Server.dll", "prepare-runtime"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra
# The commit it is built from: --build-arg REVISION=$(git rev-parse HEAD)
ARG REVISION=unknown
LABEL org.opencontainers.image.title="docent" \
      org.opencontainers.image.description="A document knowledge layer: put files in, find passages with their place in the source" \
      org.opencontainers.image.source="https://github.com/iyulab/docent" \
      org.opencontainers.image.revision="${REVISION}" \
      org.opencontainers.image.licenses="AGPL-3.0-only"
COPY --from=build /out/licenses /licenses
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
