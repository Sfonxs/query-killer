# syntax=docker/dockerfile:1.5
# The build stage runs on the builder's own platform and cross-compiles: .NET doesn't support running under QEMU.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
ARG TARGETARCH
WORKDIR /source

COPY global.json ./
COPY QueryKiller.AspNetCore/QueryKiller.AspNetCore.csproj ./QueryKiller.AspNetCore/

RUN dotnet restore ./QueryKiller.AspNetCore/QueryKiller.AspNetCore.csproj -a "$TARGETARCH"

COPY QueryKiller.AspNetCore/ ./QueryKiller.AspNetCore/

RUN dotnet publish \
    ./QueryKiller.AspNetCore/QueryKiller.AspNetCore.csproj \
    -c Release \
    -a "$TARGETARCH" \
    --no-restore \
    -o /app

# The full image, not a chiseled one: deployments use its shell and grep for their entrypoint and health check.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet", "QueryKiller.AspNetCore.dll"]
