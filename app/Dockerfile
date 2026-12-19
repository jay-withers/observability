# syntax=docker/dockerfile:1@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183

# Builder and runtime must stay at the same version, and the runtime's major.minor equal to mise.toml's dotnet SDK.
FROM ghcr.io/jay-withers/dev-containers/dotnet-app-builder:v0.25.100@sha256:2421b0f78ac779a73ce35b29b2770fde56b144baf890a9e288c57793ae6ccbd5 AS builder

WORKDIR /src

# Packages stay in the restore layer, not a cache mount: a fresh CI runner's mount is empty and publish --no-restore fails.
COPY global.json Directory.Build.props Obsview.slnx ./
COPY src/Obsview/Obsview.csproj src/Obsview/packages.lock.json src/Obsview/
RUN dotnet restore src/Obsview/Obsview.csproj --locked-mode

COPY src ./src
RUN dotnet publish src/Obsview/Obsview.csproj --configuration Release --no-restore --output /out

# Too big to commit, and a CDN would need the CSP opened. The Makefile reads the URL and hash from here.
# ADD makes the file 0600, unreadable by uid 10001, so a RUN sets the modes.
ADD --checksum=sha256:bf4a223524e40b77c304bec67e1222cf551f14880cf42c69dc046558e11c07b1 \
    https://cdn.jsdelivr.net/npm/echarts@5.6.0/dist/echarts.min.js /vendor/echarts.min.js
RUN chmod 0755 /vendor && chmod 0644 /vendor/echarts.min.js


FROM ghcr.io/jay-withers/dev-containers/dotnet-app:v0.25.100@sha256:09594e87b80f30675e013356340c016631aecab6a626c71403fc34c21ab9c990

LABEL org.opencontainers.image.source="https://github.com/jay-withers/observability"

COPY --from=builder --chown=10001:10001 /out /app
COPY --from=builder /vendor /app/vendor
# The base's ASPNETCORE_HTTP_PORTS is cleared, so it and PORT never disagree.
ENV VENDOR_DIR=/app/vendor \
    PORT=8000 \
    ASPNETCORE_HTTP_PORTS=

USER 10001

EXPOSE 8000

# The runtime image has no curl; bash's /dev/tcp makes the request.
HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD ["bash", "-c", "exec 3<>/dev/tcp/127.0.0.1/8000 && printf 'GET /healthz HTTP/1.0\\r\\n\\r\\n' >&3 && head -n 1 <&3 | grep -q ' 200 '"]

ENTRYPOINT ["dotnet", "/app/obsview.dll"]
